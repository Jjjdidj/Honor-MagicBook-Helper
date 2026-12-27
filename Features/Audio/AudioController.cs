namespace HonorMagicBookHelper;

/// <summary>
/// The speaker presets, from the point of view of the window and the tray menu. The state is
/// read from the active speaker backend every time instead of being remembered, because PC
/// Manager writes the same value and whichever tool changed it last is the truth.
/// </summary>
internal static class AudioController
{
    // RPC_C_OPT_CALL_TIMEOUT is ignored on ncalrpc, so a deadlocked DtsApo4Service can hang
    // the native call forever; wait only this long for UI responsiveness and keep the
    // single-flight flag set until the native call exits so threads cannot pile up or race.
    private static readonly TimeSpan DtsOperationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MicrophoneOperationTimeout = TimeSpan.FromSeconds(5);
    private static int _dtsWriteInFlight;
    private static int _dtsInFlightProfileRaw = -1;
    private static int _microphoneWriteInFlight;

    internal static AudioProfile? InFlightDtsProfile
    {
        get
        {
            var raw = Volatile.Read(ref _dtsInFlightProfileRaw);
            return raw >= 0 && Enum.IsDefined((AudioProfile)raw) ? (AudioProfile)raw : null;
        }
    }

    /// <summary>
    /// Raised on a background thread after an in-flight DTS:X Ultra user-mode write exits
    /// (including after a 5 s UI timeout), so open pages can reconcile late results.
    /// </summary>
    internal static event Action<AudioProfile, SpeakerWriteStatus>? DtsWriteCompleted;

    internal static bool TryBeginDtsWrite()
        => Interlocked.CompareExchange(ref _dtsWriteInFlight, 1, 0) == 0;

    internal static void EndDtsWrite()
    {
        Volatile.Write(ref _dtsInFlightProfileRaw, -1);
        Volatile.Write(ref _dtsWriteInFlight, 0);
    }

    internal static bool TryBeginMicrophoneWrite()
        => Interlocked.CompareExchange(ref _microphoneWriteInFlight, 1, 0) == 0;

    internal static void EndMicrophoneWrite()
        => Volatile.Write(ref _microphoneWriteInFlight, 0);

    internal static (HardwareApplyOutcome Outcome, string? Error) MapDtsWriteException(Exception exception)
        => exception is TimeoutException
            ? (HardwareApplyOutcome.Busy, L.T(
                "Служба DTS:X Ultra ещё применяет профиль звука. Результат пока не подтверждён.",
                "DTS:X Ultra is still applying the audio profile. The result is not confirmed yet.",
                "DTS:X Ultra 仍在应用该音效模式，结果尚未确认。"))
            : (HardwareApplyOutcome.Failed, L.T(
                "Не удалось применить звуковой профиль.",
                "Could not apply the audio profile.",
                "无法应用音效模式。"));

    internal static (HardwareApplyOutcome Outcome, string? Error) MapMicrophoneWriteException(Exception exception)
        => exception is TimeoutException
            ? (HardwareApplyOutcome.Busy, L.T(
                "Служба микрофона не отвечает. Результат пока не подтверждён.",
                "The microphone service is not responding. The result is not confirmed yet.",
                "麦克风服务未响应，结果尚未确认。"))
            : (HardwareApplyOutcome.Failed, L.T(
                "Драйвер не принял режим микрофона.",
                "The driver did not accept the microphone mode.",
                "驱动没有接受麦克风拾音模式。"));

    private static void RaiseDtsWriteCompleted(AudioProfile profile, SpeakerWriteStatus status)
    {
        if (DtsWriteCompleted is not { } handlers)
            return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<AudioProfile, SpeakerWriteStatus>)handler)(profile, status);
            }
            catch (Exception exception)
            {
                AppLog.Error("DTS write completion handler failed", exception);
            }
        }
    }

    private static Task<SpeakerWriteStatus> StartDtsWriteWithTimeout(AudioProfile profile)
    {
        Volatile.Write(ref _dtsInFlightProfileRaw, (int)profile);
        Task<SpeakerWriteStatus> task;
        try
        {
            task = Task.Run(() =>
            {
                var status = SpeakerWriteStatus.Failed;
                try
                {
                    status = SpeakerEffectController.WriteDirect(profile);
                    return status;
                }
                finally
                {
                    EndDtsWrite();
                    RaiseDtsWriteCompleted(profile, status);
                }
            });
        }
        catch
        {
            EndDtsWrite();
            throw;
        }

        return task.WaitAsync(DtsOperationTimeout);
    }

    private static Task<MicrophoneWriteStatus> StartMicrophoneWriteWithTimeout(MicrophoneScene scene)
    {
        Task<MicrophoneWriteStatus> task;
        try
        {
            task = Task.Run(() =>
            {
                try
                {
                    return MicrophoneSceneController.WriteDirect(scene);
                }
                finally
                {
                    EndMicrophoneWrite();
                }
            });
        }
        catch
        {
            EndMicrophoneWrite();
            throw;
        }

        return task.WaitAsync(MicrophoneOperationTimeout);
    }

    /// <summary>
    /// Either half is enough for the page to exist: speaker presets need Nahimic, HONOR Histen,
    /// or Awinic; pickup modes need a supported microphone backend; a machine may have one
    /// without the other.
    /// </summary>
    internal static bool IsSupported => SpeakerEffectController.IsAvailable || MicrophoneSceneController.IsAvailableCached;

    internal static AudioProfile? Current => SpeakerEffectController.Current;

    internal static MicrophoneScene? Microphone => MicrophoneSceneController.Read();

    internal static MicrophoneScene? CachedMicrophone => MicrophoneSceneController.CachedScene;

    /// <summary>
    /// Writes the profile in user mode for local RPC backends (DTS:X Ultra) and through the
    /// privileged task for HKLM-backed backends (Nahimic, HONOR Histen, Awinic) so clicks stay
    /// free of UAC prompts.
    /// </summary>
    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyAsync(AudioProfile profile)
    {
        AppLog.Info($"Audio profile requested: {profile}");
        var dtsEscalation = false;
        if (SpeakerEffectController.ActiveBackend == SpeakerBackendKind.DtsXUltra)
        {
            if (!TryBeginDtsWrite())
            {
                AppLog.Info($"DTS:X Ultra profile write skipped because a previous write is still in progress: {profile}");
                return (HardwareApplyOutcome.Busy, L.T(
                    "Предыдущее изменение звука ещё выполняется.",
                    "The previous audio change is still running.",
                    "上一项音效切换仍在进行中。"));
            }

            SpeakerWriteStatus status;
            try
            {
                status = await StartDtsWriteWithTimeout(profile);
            }
            catch (TimeoutException exception)
            {
                AppLog.Error($"DTS:X Ultra profile write timed out (unconfirmed): {profile}");
                return MapDtsWriteException(exception);
            }
            catch (Exception exception)
            {
                AppLog.Error($"Could not change DTS:X Ultra profile to {profile}", exception);
                return MapDtsWriteException(exception);
            }

            if (status == SpeakerWriteStatus.Applied)
                return (HardwareApplyOutcome.Applied, null);
            if (status != SpeakerWriteStatus.NeedsElevation)
                return (HardwareApplyOutcome.Failed, L.T(
                    "Служба DTS:X Ultra не приняла профиль звука.",
                    "DTS:X Ultra did not accept the audio profile.",
                    "DTS:X Ultra 没有接受该音效模式。"));
            dtsEscalation = true;
        }

        if (dtsEscalation)
        {
            var result = await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunAudioProfileTaskAsync(profile),
                "--set-audio-profile",
                profile.ToString());
            if (result.Outcome == HardwareApplyOutcome.Applied)
                DtsAudioRpc.RecordConfirmedProfile(profile);
            return result;
        }

        return await HardwareCommand.ApplyInlineAsync(
            () => PrivilegedHardware.TryRunAudioProfileTaskAsync(profile),
            "--set-audio-profile",
            profile.ToString());
    }

    internal static async Task ApplyFromMenuAsync(AudioProfile profile)
    {
        AppLog.Info($"Audio profile requested from menu: {profile}");
        var dtsEscalation = false;
        if (SpeakerEffectController.ActiveBackend == SpeakerBackendKind.DtsXUltra)
        {
            if (!TryBeginDtsWrite())
            {
                var busyMessage = L.T(
                    "Предыдущее изменение звука ещё выполняется.",
                    "The previous audio change is still running.",
                    "上一项音效切换仍在进行中。");
                AppLog.Info($"DTS:X Ultra profile write from menu skipped because a previous write is still in progress: {profile}");
                MessageBox.Show(busyMessage, "Honor MagicBook Helper",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            SpeakerWriteStatus status;
            try
            {
                status = await StartDtsWriteWithTimeout(profile);
            }
            catch (TimeoutException exception)
            {
                AppLog.Error($"DTS:X Ultra profile write timed out from menu (unconfirmed): {profile}");
                var (_, message) = MapDtsWriteException(exception);
                MessageBox.Show(message ?? string.Empty, "Honor MagicBook Helper",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            catch (Exception exception)
            {
                AppLog.Error($"Could not apply DTS:X Ultra profile from menu: {profile}", exception);
                return;
            }

            if (status == SpeakerWriteStatus.Applied)
                return;
            if (status != SpeakerWriteStatus.NeedsElevation)
            {
                AppLog.Error($"Could not apply DTS:X Ultra profile from menu: {profile} (status={status})");
                return;
            }
            dtsEscalation = true;
        }

        if (dtsEscalation)
        {
            await HardwareCommand.ApplyAsync(
                () => PrivilegedHardware.TryRunAudioProfileTaskAsync(profile),
                "--set-audio-profile",
                profile.ToString(),
                L.T("Не удалось применить звуковой профиль.",
                    "Could not apply the audio profile.",
                    "无法应用音效模式。"),
                () =>
                {
                    // The privileged task verified its write, so keep the new value even if
                    // user-mode Read still fails (for example Proc 0 access denied).
                    DtsAudioRpc.RecordConfirmedProfile(profile);
                    _ = Task.Run(DtsAudioRpc.Read);
                });
            return;
        }

        await HardwareCommand.ApplyAsync(
            () => PrivilegedHardware.TryRunAudioProfileTaskAsync(profile),
            "--set-audio-profile",
            profile.ToString(),
            L.T("Не удалось применить звуковой профиль.",
                "Could not apply the audio profile.",
                "无法应用音效模式。"),
            () => { });
    }

    /// <summary>
    /// Writes the microphone pickup mode in user mode first. Escalates through the privileged
    /// task only when the active backend reports <see cref="MicrophoneWriteStatus.NeedsElevation"/>
    /// (for example <c>E_ACCESSDENIED</c> on Senary <c>IPropertyStore</c>).
    /// </summary>
    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyMicrophoneAsync(MicrophoneScene scene)
    {
        AppLog.Info($"Microphone pickup scene requested: {scene}");
        if (!TryBeginMicrophoneWrite())
        {
            AppLog.Info($"Microphone scene write skipped because a previous write is still in progress: {scene}");
            return (HardwareApplyOutcome.Busy, L.T(
                "Предыдущее изменение режима микрофона ещё выполняется.",
                "The previous microphone change is still running.",
                "上一项麦克风模式切换仍在进行中。"));
        }

        MicrophoneWriteStatus status;
        try
        {
            status = await StartMicrophoneWriteWithTimeout(scene);
        }
        catch (TimeoutException exception)
        {
            AppLog.Error($"Microphone scene write timed out (unconfirmed): {scene}");
            return MapMicrophoneWriteException(exception);
        }
        catch (Exception exception)
        {
            AppLog.Error($"Could not change microphone scene to {scene}", exception);
            return MapMicrophoneWriteException(exception);
        }

        return status switch
        {
            MicrophoneWriteStatus.Applied => (HardwareApplyOutcome.Applied, null),
            MicrophoneWriteStatus.NeedsElevation => await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunMicrophoneSceneTaskAsync(scene),
                "--set-microphone-scene",
                scene.ToString()),
            _ => (HardwareApplyOutcome.Failed, L.T(
                "Драйвер не принял режим микрофона.",
                "The driver did not accept the microphone mode.",
                "驱动没有接受麦克风拾音模式。"))
        };
    }

    internal static async Task ApplyMicrophoneFromMenuAsync(MicrophoneScene scene)
    {
        AppLog.Info($"Microphone pickup scene requested from menu: {scene}");
        if (!TryBeginMicrophoneWrite())
        {
            AppLog.Info($"Microphone scene write from menu skipped because a previous write is still in progress: {scene}");
            MessageBox.Show(L.T(
                "Предыдущее изменение режима микрофона ещё выполняется.",
                "The previous microphone change is still running.",
                "上一项麦克风模式切换仍在进行中。"),
                "Honor MagicBook Helper", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        MicrophoneWriteStatus status;
        try
        {
            status = await StartMicrophoneWriteWithTimeout(scene);
        }
        catch (TimeoutException exception)
        {
            AppLog.Error($"Microphone scene write timed out from menu (unconfirmed): {scene}");
            var (_, message) = MapMicrophoneWriteException(exception);
            MessageBox.Show(message ?? string.Empty, "Honor MagicBook Helper",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        catch (Exception exception)
        {
            AppLog.Error($"Could not switch microphone pickup mode to {scene}", exception);
            return;
        }

        if (status == MicrophoneWriteStatus.NeedsElevation)
        {
            await HardwareCommand.ApplyAsync(
                () => PrivilegedHardware.TryRunMicrophoneSceneTaskAsync(scene),
                "--set-microphone-scene",
                scene.ToString(),
                L.T("Не удалось переключить режим микрофона.",
                    "Could not switch the microphone pickup mode.",
                    "无法切换麦克风拾音模式。"),
                // Refresh tray-side cache from the driver after the elevated child process exits.
                () => _ = Task.Run(MicrophoneSceneController.Read));
        }
        else if (status != MicrophoneWriteStatus.Applied)
        {
            AppLog.Error($"Could not switch microphone pickup mode to {scene} (status={status})");
        }
    }
}
