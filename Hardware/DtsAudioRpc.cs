using System.Buffers.Binary;
using System.ServiceProcess;

namespace HonorMagicBookHelper;

internal enum SpeakerWriteStatus
{
    Applied,
    NeedsElevation,
    Unsupported,
    Failed
}

/// <summary>
/// Switches speaker presets through DTS:X Ultra's local RPC service (<c>DtsApo4Service</c>,
/// <c>ncalrpc</c> endpoint <c>DtsApoControllerRpcEndpoint</c>, interface
/// <c>ebfbd919-9b6f-4f03-a7a7-b6357f2f2d7c</c> v1.10).
///
/// Uses <see cref="LocalRpcClient"/> with only the verified core session/mode procedures
/// (<c>Proc 0</c> Connect, <c>Proc 1</c> Disconnect, <c>Proc 3</c> SetOperatingMode,
/// <c>Proc 4</c> GetOperatingMode) decoded from <c>DTSApo4xWinRTComponent.dll</c>.
/// Runs strictly in user mode first (falling back to elevation only on <c>RPC_E_ACCESSDENIED</c>)
/// and never starts or restarts <c>DtsApo4Service</c>.
/// </summary>
internal static class DtsAudioRpc
{
    private const string ServiceName = "DtsApo4Service";
    private const string Endpoint = "DtsApoControllerRpcEndpoint";
    private static readonly Guid InterfaceUuid = new("ebfbd919-9b6f-4f03-a7a7-b6357f2f2d7c");
    private const ushort InterfaceMajorVersion = 1;
    private const ushort InterfaceMinorVersion = 10;

    private const uint ProcConnect = 0;
    private const uint ProcDisconnect = 1;
    private const uint ProcSetOperatingMode = 3;
    private const uint ProcGetOperatingMode = 4;

    private const int ContextHandleLength = 20;
    private const int CallTimeoutMilliseconds = 2_000;
    private const int MaxResponseBytes = 256;

    private const ushort ModeMusic = 0;
    private const ushort ModeMovie = 1;
    private const ushort ModeVoice = 2;
    private const ushort ModeGame1 = 3;
    private const ushort ModeGame2 = 4;
    private const ushort ModeGame3 = 5;
    private const ushort ModeAutomatic = 8;

    private const long FalseProbeCooldownMilliseconds = 60_000;
    private const long StuckProbeThresholdMilliseconds = 15_000;
    internal const int MaxStuckBackgroundProbes = 2;

    private static readonly Lock CacheGate = new();
    private static bool _hasCachedProbe;
    private static bool _serviceAbsent;
    private static bool _cachedSupported;
    private static AudioProfile? _cachedProfile;
    private static string _cachedSummary = "unprobed";
    private static long _lastFalseProbeTick;
    private static bool _probeInFlight;
    private static long _probeStartedTick;
    private static int _activeProbeId;
    private static int _stuckProbeCount;

    internal static event Action? BackendResolved;

    internal static bool ShouldAllowBackgroundProbeRetry(long startedTick, long nowTick, int stuckCount)
        => startedTick != 0
           && nowTick - startedTick >= StuckProbeThresholdMilliseconds
           && stuckCount < MaxStuckBackgroundProbes;

    internal static bool ShouldRetryProbeAfterFailure(bool serviceAbsent, long lastFalseTick, long nowTick)
        => !serviceAbsent
           && (lastFalseTick == 0 || nowTick - lastFalseTick >= FalseProbeCooldownMilliseconds);

    /// <summary>Maps the shared five presets to DTS <c>OperatingModeEnum</c> values.</summary>
    internal static ushort ModeFor(AudioProfile profile) => profile switch
    {
        AudioProfile.Music => ModeMusic,
        AudioProfile.Movie => ModeMovie,
        AudioProfile.Call => ModeVoice,
        AudioProfile.Game => ModeGame3,
        _ => ModeAutomatic
    };

    /// <summary>Maps a DTS <c>OperatingModeEnum</c> value back to the shared preset, or null for Off/Custom/Unlicensed.</summary>
    internal static AudioProfile? ProfileFromMode(int mode) => mode switch
    {
        ModeMusic => AudioProfile.Music,
        ModeMovie => AudioProfile.Movie,
        ModeVoice => AudioProfile.Call,
        ModeGame1 or ModeGame2 or ModeGame3 => AudioProfile.Game,
        ModeAutomatic => AudioProfile.Smart,
        _ => null
    };

    /// <summary>Encodes Proc 3 (<c>SetOperatingMode</c>): 20-byte context handle + uint16 LE <c>FC_ENUM16</c>.</summary>
    internal static byte[] EncodeSetModeRequest(ReadOnlySpan<byte> contextHandle, ushort mode)
    {
        if (contextHandle.Length != ContextHandleLength)
            throw new ArgumentException($"Context handle must be {ContextHandleLength} bytes.", nameof(contextHandle));

        var buffer = new byte[ContextHandleLength + 2];
        contextHandle.CopyTo(buffer.AsSpan(0, ContextHandleLength));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(ContextHandleLength, 2), mode);
        return buffer;
    }

    /// <summary>Decodes Proc 3 response (<c>FC_SMALL</c> boolean return value).</summary>
    internal static bool TryDecodeSetModeResponse(ReadOnlySpan<byte> payload, out bool succeeded)
    {
        succeeded = false;
        if (payload.Length < 1)
            return false;

        succeeded = payload[0] != 0;
        return true;
    }

    /// <summary>Decodes Proc 4 response (<c>FC_ENUM16 mode</c> + <c>FC_SMALL</c> boolean return value).</summary>
    internal static bool TryDecodeGetModeResponse(ReadOnlySpan<byte> payload, out ushort mode, out bool succeeded)
    {
        mode = 0;
        succeeded = false;
        if (payload.Length < 3)
            return false;

        mode = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(0, 2));
        succeeded = payload[2] != 0;
        return true;
    }

    internal static bool IsValidContextHandle(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < ContextHandleLength)
            return false;

        for (var i = 0; i < ContextHandleLength; i++)
        {
            if (payload[i] != 0)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Fast cached availability check safe for UI/menu construction. Never performs SCM or RPC
    /// calls on the UI thread; schedules a single-flight background probe when unprobed or after
    /// the transient-failure cooldown.
    /// </summary>
    internal static bool IsAvailableCached
    {
        get
        {
            lock (CacheGate)
            {
                if (_serviceAbsent)
                    return false;
                if (_cachedSupported)
                    return true;
            }

            StartBackgroundProbeIfNeeded();
            return false;
        }
    }

    internal static bool IsConfirmedAvailable
    {
        get
        {
            lock (CacheGate)
                return _cachedSupported;
        }
    }

    internal static AudioProfile? CachedProfile
    {
        get
        {
            lock (CacheGate)
                return _cachedProfile;
        }
    }

    internal static void StartBackgroundProbeIfNeeded()
    {
        var now = Environment.TickCount64;
        int probeId;
        int? retryAttempt = null;
        lock (CacheGate)
        {
            if (_serviceAbsent || _cachedSupported)
                return;

            if (!ShouldRetryProbeAfterFailure(_serviceAbsent, _lastFalseProbeTick, now))
                return;

            if (_probeInFlight)
            {
                if (!ShouldAllowBackgroundProbeRetry(_probeStartedTick, now, _stuckProbeCount))
                    return;

                _stuckProbeCount++;
                retryAttempt = _stuckProbeCount;
            }

            _probeInFlight = true;
            _probeStartedTick = now;
            probeId = ++_activeProbeId;
        }

        if (retryAttempt is { } attempt)
            AppLog.Info($"Previous DTS:X Ultra probe appears stalled; starting bounded retry {attempt}/{MaxStuckBackgroundProbes}");

        _ = Task.Run(() =>
        {
            try
            {
                _ = ProbeDiagnostics();
            }
            catch (Exception exception)
            {
                AppLog.Error("Background DTS:X Ultra probe failed", exception);
            }
            finally
            {
                lock (CacheGate)
                {
                    if (probeId == _activeProbeId)
                    {
                        _probeInFlight = false;
                        _probeStartedTick = 0;
                        _stuckProbeCount = 0;
                    }
                }
            }
        });
    }

    internal static string ProbeSummaryCached()
    {
        lock (CacheGate)
        {
            if (_hasCachedProbe)
                return _cachedSummary;
        }

        return ProbeDiagnostics().Summary;
    }

    internal static (bool Supported, string Summary) ProbeDiagnostics()
    {
        try
        {
            if (!IsServiceRunning(out var serviceState))
            {
                var summary = $"service={serviceState}";
                StoreProbe(false, summary, serviceAbsent: serviceState == "absent", profile: null);
                return (false, summary);
            }

            if (!TryOpenSession(out var binding, out var context, out var status))
            {
                var summary = $"connect failed (status {status})";
                StoreProbe(false, summary, serviceAbsent: false, profile: null);
                return (false, summary);
            }

            try
            {
                if (!TryGetMode(binding, context, out var rawMode, out var ok, out var getStatus))
                {
                    var querySummary = $"query failed (status {getStatus})";
                    StoreProbe(false, querySummary, serviceAbsent: false, profile: null);
                    return (false, querySummary);
                }

                if (!ok)
                {
                    StoreProbe(false, $"query rejected (raw={rawMode})", serviceAbsent: false, profile: null);
                    return (false, $"query rejected (raw={rawMode})");
                }

                var profile = ProfileFromMode(rawMode);
                var summary = $"ready (raw={rawMode}, profile={profile?.ToString() ?? "other"})";
                StoreProbe(true, summary, serviceAbsent: false, profile: profile);
                return (true, summary);
            }
            finally
            {
                CloseSession(ref binding, context);
            }
        }
        catch (Exception exception)
        {
            var summary = $"probe error ({exception.Message})";
            StoreProbe(false, summary, serviceAbsent: false, profile: null);
            return (false, summary);
        }
    }

    internal static AudioProfile? Read()
    {
        try
        {
            if (!IsServiceRunning(out var state))
            {
                if (state == "absent")
                    StoreProbe(false, "service=absent", serviceAbsent: true, profile: null);
                return null;
            }

            if (!TryOpenSession(out var binding, out var context, out _))
                return null;

            try
            {
                if (!TryGetMode(binding, context, out var rawMode, out var ok, out _) || !ok)
                    return null;

                var profile = ProfileFromMode(rawMode);
                lock (CacheGate)
                    _cachedProfile = profile;
                return profile;
            }
            finally
            {
                CloseSession(ref binding, context);
            }
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not read DTS:X Ultra operating mode", exception);
            return null;
        }
    }

    internal static SpeakerWriteStatus Write(AudioProfile profile)
    {
        var targetMode = ModeFor(profile);
        try
        {
            if (!IsServiceRunning(out var state))
            {
                if (state == "absent")
                {
                    StoreProbe(false, "service=absent", serviceAbsent: true, profile: null);
                    return SpeakerWriteStatus.Unsupported;
                }
                return SpeakerWriteStatus.Failed;
            }

            if (!TryOpenSession(out var binding, out var context, out var openStatus))
            {
                AppLog.Error($"DTS:X Ultra RPC connect failed (status {openStatus})");
                return openStatus == LocalRpcClient.RpcAccessDenied
                    ? SpeakerWriteStatus.NeedsElevation
                    : SpeakerWriteStatus.Failed;
            }

            try
            {
                var req = EncodeSetModeRequest(context, targetMode);
                if (!LocalRpcClient.TryCall(
                        binding, InterfaceUuid, InterfaceMajorVersion, InterfaceMinorVersion,
                        ProcSetOperatingMode, req, MaxResponseBytes, out var resp, out var rpcStatus))
                {
                    AppLog.Error($"DTS:X Ultra SetOperatingMode({targetMode}) failed (rpcStatus {rpcStatus})");
                    return rpcStatus == LocalRpcClient.RpcAccessDenied
                        ? SpeakerWriteStatus.NeedsElevation
                        : SpeakerWriteStatus.Failed;
                }

                if (!TryDecodeSetModeResponse(resp, out var ok) || !ok)
                {
                    AppLog.Error($"DTS:X Ultra SetOperatingMode({targetMode}) rejected by service");
                    return SpeakerWriteStatus.Failed;
                }

                if (!TryGetMode(binding, context, out var readMode, out var readOk, out var readStatus) || !readOk)
                {
                    AppLog.Error($"DTS:X Ultra readback failed (rpcStatus {readStatus})");
                    return SpeakerWriteStatus.Failed;
                }

                if (ProfileFromMode(readMode) != profile)
                {
                    AppLog.Error($"DTS:X Ultra readback mismatch: expected {profile} ({targetMode}), got raw={readMode}");
                    return SpeakerWriteStatus.Failed;
                }

                lock (CacheGate)
                    _cachedProfile = profile;
                return SpeakerWriteStatus.Applied;
            }
            finally
            {
                CloseSession(ref binding, context);
            }
        }
        catch (Exception exception)
        {
            AppLog.Error($"Could not set DTS:X Ultra operating mode to {profile}", exception);
            return SpeakerWriteStatus.Failed;
        }
    }

    private static void StoreProbe(bool supported, string summary, bool serviceAbsent, AudioProfile? profile)
    {
        bool becameAvailable;
        lock (CacheGate)
        {
            becameAvailable = !_cachedSupported && supported;
            _hasCachedProbe = true;
            _serviceAbsent = serviceAbsent;
            _cachedSupported = supported;
            _cachedSummary = summary;
            if (supported)
            {
                _cachedProfile = profile;
                _lastFalseProbeTick = 0;
            }
            else if (serviceAbsent)
            {
                _cachedProfile = null;
                _lastFalseProbeTick = 0;
            }
            else
            {
                _lastFalseProbeTick = Environment.TickCount64;
            }
        }

        if (becameAvailable)
            BackendResolved?.Invoke();
    }

    private static bool TryGetMode(
        IntPtr binding,
        ReadOnlySpan<byte> context,
        out ushort mode,
        out bool ok,
        out int status)
    {
        mode = 0;
        ok = false;
        if (!LocalRpcClient.TryCall(
                binding, InterfaceUuid, InterfaceMajorVersion, InterfaceMinorVersion,
                ProcGetOperatingMode, context, MaxResponseBytes, out var resp, out status))
            return false;

        return TryDecodeGetModeResponse(resp, out mode, out ok);
    }

    private static bool TryOpenSession(out IntPtr binding, out byte[] contextHandle, out int status)
    {
        contextHandle = [];
        if (!LocalRpcClient.TryOpenBinding(
                Endpoint,
                InterfaceUuid,
                InterfaceMajorVersion,
                InterfaceMinorVersion,
                CallTimeoutMilliseconds,
                out binding,
                out status))
            return false;

        var listenStatus = LocalRpcClient.CheckServerListening(binding);
        if (listenStatus != LocalRpcClient.RpcSuccess && listenStatus != LocalRpcClient.RpcAccessDenied)
        {
            status = listenStatus;
            LocalRpcClient.FreeBinding(ref binding);
            return false;
        }

        if (!LocalRpcClient.TryCall(
                binding, InterfaceUuid, InterfaceMajorVersion, InterfaceMinorVersion,
                ProcConnect, ReadOnlySpan<byte>.Empty, MaxResponseBytes, out var connectResp, out status)
            || !IsValidContextHandle(connectResp))
        {
            LocalRpcClient.FreeBinding(ref binding);
            return false;
        }

        contextHandle = connectResp[..ContextHandleLength];
        return true;
    }

    private static void CloseSession(ref IntPtr binding, byte[] contextHandle)
    {
        try
        {
            if (binding != IntPtr.Zero && contextHandle.Length == ContextHandleLength)
            {
                _ = LocalRpcClient.TryCall(
                    binding, InterfaceUuid, InterfaceMajorVersion, InterfaceMinorVersion,
                    ProcDisconnect, contextHandle, MaxResponseBytes, out _, out _);
            }
        }
        catch (Exception exception)
        {
            AppLog.Info($"DTS:X Ultra Disconnect skipped: {exception.Message}");
        }
        finally
        {
            LocalRpcClient.FreeBinding(ref binding);
        }
    }

    private static bool IsServiceRunning(out string state)
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            var status = service.Status;
            state = status.ToString();
            return status == ServiceControllerStatus.Running;
        }
        catch (InvalidOperationException)
        {
            state = "absent";
            return false;
        }
        catch (Exception exception)
        {
            state = exception.Message;
            return false;
        }
    }
}
