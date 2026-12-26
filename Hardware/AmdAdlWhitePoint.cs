using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace HonorMagicBookHelper;

internal enum AmdAdlOutcome
{
    Applied,
    Unavailable,
    HdrActive,
    Failed
}

internal readonly record struct AmdAdlResult(AmdAdlOutcome Outcome, int Displays);

/// <summary>
/// Controls display white point on AMD GPUs via <c>atiadlxx.dll</c> / <c>atiadlxy.dll</c>
/// (<c>ADL_Display_Gamut_Caps</c>, <c>ADL_Display_Gamut_Get</c>, <c>ADL_Display_Gamut_Set</c>),
/// matching HONOR PC Manager's <c>BasicDisplayAdapter.dll</c> (<c>0x18005F5F0</c> /
/// <c>0x18005DF60</c> / <c>0x18005DB50</c>).
///
/// AMD drivers adjust eye-care warmth via the CIE 1931 custom white point in
/// <c>ADLGamutData</c> (44 bytes), not via Intel's 17^3 3D LUT. This backend is kept strictly
/// separate from <see cref="PixelTransformation"/> and runs in user mode. Pending live
/// verification on AMD Ryzen MagicBook hardware.
/// </summary>
internal static class AmdAdlWhitePoint
{
    private const int AdlOk = 0;
    private const int AdapterInfoSize = 0x624;
    private const int AdapterIndexOffset = 0x04;
    private const int DisplayInfoSize = 0x228;
    internal const int DisplayLogicalIndexOffset = 0x00;
    // ADLDisplayID layout: +0x00 logicalIndex, +0x04 physicalIndex, +0x08 logicalAdapterIndex, +0x0C physicalAdapterIndex.
    // Verified against BasicDisplayAdapter.dll!sub_18005DF60 (0x18005E0B6: cmp esi, dword ptr [rdi + r9 + 8]).
    internal const int DisplayLogicalAdapterIndexOffset = 0x08;
    internal const int DisplayInfoValueOffset = 0x224;
    private const int DisplayInfoMappedFlag = 0x02;

    // Official AMD ADL SDK ADLGamutReference bitmask: bit 0 cleared (0) = destination gamut,
    // ADL_GAMUT_REFERENCE_SOURCE (1 << 0 = 1) = source gamut.
    internal const int GamutRefDestination = 0;
    internal const int GamutRefSource = 1;
    internal const int GamutSpaceCustomBit = 0x08;
    internal const int WhitePointCustomBit = 0x10;
    internal const int GamutFeatureWhitePoint = 1;
    internal const int GamutSpaceCustom = 8;

    private const long TransientProbeRetryMilliseconds = 30_000;

    private static readonly Lock Gate = new();
    private static readonly AdlMemoryAlloc AllocCallback = size => Marshal.AllocHGlobal(size);
    private static readonly Dictionary<(int AdapterIndex, int DisplayIndex), AdlGamutData> SavedOriginals = new();

    private static bool _probedPermanently;
    private static long _lastTransientProbeTick;
    private static bool _available;
    private static string _summary = "unprobed";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlMemoryAlloc(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlMainControlCreate(AdlMemoryAlloc callback, int enumConnectedAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlMainControlDestroy();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlAdapterNumberOfAdaptersGet(out int numAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlAdapterAdapterInfoGet(byte[] info, int inputSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlDisplayDisplayInfoGet(int adapterIndex, out int numDisplays, out IntPtr displayInfoList, int forceDetect);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlDisplayGamutCaps(int adapterIndex, int displayIndex, int gamutRef, out AdlGamutInfo cap);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlDisplayGamutGet(int adapterIndex, int displayIndex, int gamutRef, out AdlGamutData data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AdlDisplayGamutSet(int adapterIndex, int displayIndex, int gamutRef, ref AdlGamutData data);

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdlGamutInfo
    {
        public int SupportedGamutSpace;
        public int SupportedWhitePoint;
    }

    // 44 bytes (0x2C): matches AMD ADL SDK ADLGamutData.
    [StructLayout(LayoutKind.Sequential)]
    internal struct AdlGamutData
    {
        public int Feature;
        public int PredefinedGamut;
        public int PredefinedWhitePoint;
        public int WhitePointX;
        public int WhitePointY;
        public int RedX;
        public int RedY;
        public int GreenX;
        public int GreenY;
        public int BlueX;
        public int BlueY;
    }

    /// <summary>
    /// Converts RGB gains into CIE 1931 white-point chromaticity scaled by 10,000, matching
    /// <c>BasicDisplayAdapter.dll!sub_18005DB50</c> (D65 weights: 0.95047, 1.0, 1.08883).
    /// </summary>
    internal static (int X, int Y) ComputeWhitePoint10000(double red, double green, double blue)
    {
        var x = red * 0.95047;
        var y = green;
        var z = blue * 1.08883;
        var sum = x + y + z;
        if (!double.IsFinite(sum) || sum <= 0.0)
            return (3127, 3290);

        return ((int)(x / sum * 10000.0), (int)(y / sum * 10000.0));
    }

    internal static bool SupportsCustomWhitePoint(int supportedGamutSpace, int supportedWhitePoint)
        => (supportedGamutSpace & GamutSpaceCustomBit) != 0
            && (supportedWhitePoint & WhitePointCustomBit) != 0;

    internal static AdlGamutData BuildWhitePointGamutData(int whitePointX, int whitePointY) => new()
    {
        Feature = GamutFeatureWhitePoint,
        PredefinedGamut = GamutSpaceCustom,
        PredefinedWhitePoint = 0,
        WhitePointX = whitePointX,
        WhitePointY = whitePointY
    };

    internal static bool IsAvailable()
    {
        lock (Gate)
        {
            if (_probedPermanently)
                return _available;

            if (_lastTransientProbeTick != 0
                && Environment.TickCount64 - _lastTransientProbeTick < TransientProbeRetryMilliseconds)
                return false;

            ProbeLocked();
            return _available;
        }
    }

    internal static (bool Available, string Summary) ProbeDiagnostics()
    {
        lock (Gate)
        {
            ProbeLocked();
            return (_available, _summary);
        }
    }

    internal static AmdAdlResult Apply(EyeCareTemperature temperature)
    {
        if (AdvancedColor.IsEnabled())
            return new AmdAdlResult(AmdAdlOutcome.HdrActive, 0);

        var (r, g, b) = EyeCareController.Gains(temperature);
        var (wpX, wpY) = ComputeWhitePoint10000(r, g, b);
        var target = BuildWhitePointGamutData(wpX, wpY);

        lock (Gate)
        {
            if (!TryOpenSession(out var session, out _))
                return new AmdAdlResult(AmdAdlOutcome.Unavailable, 0);

            try
            {
                var displays = EnumerateCapableDisplays(session, out _);
                if (displays.Count == 0)
                    return new AmdAdlResult(AmdAdlOutcome.Unavailable, 0);

                var applied = 0;
                foreach (var (adapterIndex, displayIndex) in displays)
                {
                    var key = (adapterIndex, displayIndex);
                    if (!SavedOriginals.ContainsKey(key))
                    {
                        // Back up the same reference slot (GamutRefSource = 1) that GamutSet writes below so
                        // Restore() can put it back. Note: BasicDisplayAdapter.dll!sub_18005DB50 calls
                        // GamutGet(..., 0) at 0x18005DBD8 and GamutGet(..., 1) after GamutSet at 0x18005DF20;
                        // pending live verification on AMD Ryzen hardware.
                        var getStatus = session.GamutGet(adapterIndex, displayIndex, GamutRefSource, out var current);
                        if (getStatus != AdlOk)
                        {
                            AppLog.Error($"AMD ADL GamutGet failed for adapter={adapterIndex}, display={displayIndex} (status {getStatus}); skipping white-point write without backup");
                            continue;
                        }
                        SavedOriginals[key] = current;
                    }

                    var data = target;
                    if (session.GamutSet(adapterIndex, displayIndex, GamutRefSource, ref data) == AdlOk)
                        applied++;
                }

                return applied > 0
                    ? new AmdAdlResult(AmdAdlOutcome.Applied, applied)
                    : new AmdAdlResult(AmdAdlOutcome.Failed, 0);
            }
            catch (Exception exception)
            {
                AppLog.Error("AMD ADL white-point apply failed", exception);
                return new AmdAdlResult(AmdAdlOutcome.Failed, 0);
            }
            finally
            {
                session.Dispose();
            }
        }
    }

    internal static bool Restore()
    {
        lock (Gate)
        {
            if (SavedOriginals.Count == 0)
                return true;

            if (!TryOpenSession(out var session, out _))
                return false;

            try
            {
                var allOk = true;
                var restoredKeys = new List<(int, int)>();
                foreach (var (key, original) in SavedOriginals)
                {
                    var data = original;
                    if (session.GamutSet(key.AdapterIndex, key.DisplayIndex, GamutRefSource, ref data) == AdlOk)
                        restoredKeys.Add(key);
                    else
                        allOk = false;
                }

                foreach (var key in restoredKeys)
                    SavedOriginals.Remove(key);

                return allOk;
            }
            catch (Exception exception)
            {
                AppLog.Error("AMD ADL white-point restore failed", exception);
                return false;
            }
            finally
            {
                session.Dispose();
            }
        }
    }

    private static void ProbeLocked()
    {
        if (!TryOpenSession(out var session, out var openError))
        {
            _available = false;
            _summary = openError;
            if (openError == "atiadlxx/atiadlxy absent")
            {
                _probedPermanently = true;
                _lastTransientProbeTick = 0;
            }
            else
            {
                _probedPermanently = false;
                _lastTransientProbeTick = Environment.TickCount64;
            }
            return;
        }

        try
        {
            var displays = EnumerateCapableDisplays(session, out var detail);
            _available = displays.Count > 0;
            _summary = _available
                ? $"supported displays={displays.Count} ({detail})"
                : $"no capable display ({detail})";
            if (_available)
            {
                _probedPermanently = true;
                _lastTransientProbeTick = 0;
            }
            else
            {
                _probedPermanently = false;
                _lastTransientProbeTick = Environment.TickCount64;
            }
        }
        catch (Exception exception)
        {
            _available = false;
            _summary = $"probe error ({exception.Message})";
            _probedPermanently = false;
            _lastTransientProbeTick = Environment.TickCount64;
        }
        finally
        {
            session.Dispose();
        }
    }

    private static List<(int AdapterIndex, int DisplayIndex)> EnumerateCapableDisplays(AdlSession session, out string detail)
    {
        var capable = new List<(int AdapterIndex, int DisplayIndex)>();
        if (session.NumberOfAdaptersGet(out var adapterCount) != AdlOk || adapterCount <= 0)
        {
            detail = $"adapters={adapterCount}";
            return capable;
        }

        var adapterBuffer = new byte[adapterCount * AdapterInfoSize];
        for (var i = 0; i < adapterCount; i++)
            BinaryPrimitives.WriteInt32LittleEndian(adapterBuffer.AsSpan(i * AdapterInfoSize, 4), AdapterInfoSize);

        if (session.AdapterInfoGet(adapterBuffer, adapterBuffer.Length) != AdlOk)
        {
            detail = "adapter info failed";
            return capable;
        }

        var mappedCount = 0;
        var seen = new HashSet<(int, int)>();
        var lastCaps = string.Empty;
        for (var i = 0; i < adapterCount; i++)
        {
            var adapterIndex = BinaryPrimitives.ReadInt32LittleEndian(
                adapterBuffer.AsSpan(i * AdapterInfoSize + AdapterIndexOffset, 4));
            if (session.DisplayInfoGet(adapterIndex, out var displayCount, out var displayInfoPtr, 0) != AdlOk)
                continue;

            try
            {
                if (displayInfoPtr == IntPtr.Zero || displayCount <= 0)
                    continue;

                var byteLen = checked(displayCount * DisplayInfoSize);
                var displayBuffer = new byte[byteLen];
                Marshal.Copy(displayInfoPtr, displayBuffer, 0, byteLen);

                for (var d = 0; d < displayCount; d++)
                {
                    var offset = d * DisplayInfoSize;
                    var infoValue = BinaryPrimitives.ReadInt32LittleEndian(
                        displayBuffer.AsSpan(offset + DisplayInfoValueOffset, 4));
                    var logicalAdapter = BinaryPrimitives.ReadInt32LittleEndian(
                        displayBuffer.AsSpan(offset + DisplayLogicalAdapterIndexOffset, 4));
                    var logicalDisplay = BinaryPrimitives.ReadInt32LittleEndian(
                        displayBuffer.AsSpan(offset + DisplayLogicalIndexOffset, 4));

                    if ((infoValue & DisplayInfoMappedFlag) == 0 || logicalAdapter != adapterIndex)
                        continue;

                    mappedCount++;
                    if (!seen.Add((adapterIndex, logicalDisplay)))
                        continue;

                    if (session.GamutCaps(adapterIndex, logicalDisplay, GamutRefDestination, out var caps) != AdlOk)
                        continue;

                    lastCaps = $"space=0x{caps.SupportedGamutSpace:X}, wp=0x{caps.SupportedWhitePoint:X}";
                    if (SupportsCustomWhitePoint(caps.SupportedGamutSpace, caps.SupportedWhitePoint))
                        capable.Add((adapterIndex, logicalDisplay));
                }
            }
            finally
            {
                if (displayInfoPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(displayInfoPtr);
            }
        }

        detail = lastCaps.Length > 0
            ? $"adapters={adapterCount}, mapped={mappedCount}, {lastCaps}"
            : $"adapters={adapterCount}, mapped={mappedCount}";
        return capable;
    }

    private static bool TryOpenSession(out AdlSession session, out string error)
    {
        session = null!;
        var sysDir = Environment.SystemDirectory;
        var library = IntPtr.Zero;
        foreach (var dllName in new[] { "atiadlxx.dll", "atiadlxy.dll" })
        {
            var fullPath = Path.Combine(sysDir, dllName);
            if (NativeLibrary.TryLoad(fullPath, out library))
                break;
        }

        if (library == IntPtr.Zero)
        {
            error = "atiadlxx/atiadlxy absent";
            return false;
        }

        try
        {
            var create = Resolve<AdlMainControlCreate>(library, "ADL_Main_Control_Create");
            var destroy = Resolve<AdlMainControlDestroy>(library, "ADL_Main_Control_Destroy");
            var numAdapters = Resolve<AdlAdapterNumberOfAdaptersGet>(library, "ADL_Adapter_NumberOfAdapters_Get");
            var adapterInfo = Resolve<AdlAdapterAdapterInfoGet>(library, "ADL_Adapter_AdapterInfo_Get");
            var displayInfo = Resolve<AdlDisplayDisplayInfoGet>(library, "ADL_Display_DisplayInfo_Get");
            var gamutCaps = Resolve<AdlDisplayGamutCaps>(library, "ADL_Display_Gamut_Caps");
            var gamutGet = Resolve<AdlDisplayGamutGet>(library, "ADL_Display_Gamut_Get");
            var gamutSet = Resolve<AdlDisplayGamutSet>(library, "ADL_Display_Gamut_Set");

            if (create is null || destroy is null || numAdapters is null || adapterInfo is null
                || displayInfo is null || gamutCaps is null || gamutGet is null || gamutSet is null)
            {
                NativeLibrary.Free(library);
                error = "required ADL exports missing";
                return false;
            }

            if (create(AllocCallback, 1) != AdlOk)
            {
                NativeLibrary.Free(library);
                error = "ADL_Main_Control_Create failed";
                return false;
            }

            session = new AdlSession(library, destroy, numAdapters, adapterInfo, displayInfo, gamutCaps, gamutGet, gamutSet);
            error = string.Empty;
            return true;
        }
        catch (Exception exception)
        {
            NativeLibrary.Free(library);
            error = $"ADL init error ({exception.Message})";
            return false;
        }
    }

    private static T? Resolve<T>(IntPtr library, string exportName) where T : Delegate
        => NativeLibrary.TryGetExport(library, exportName, out var address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : null;

    private sealed class AdlSession(
        IntPtr library,
        AdlMainControlDestroy destroy,
        AdlAdapterNumberOfAdaptersGet numberOfAdaptersGet,
        AdlAdapterAdapterInfoGet adapterInfoGet,
        AdlDisplayDisplayInfoGet displayInfoGet,
        AdlDisplayGamutCaps gamutCaps,
        AdlDisplayGamutGet gamutGet,
        AdlDisplayGamutSet gamutSet) : IDisposable
    {
        public AdlAdapterNumberOfAdaptersGet NumberOfAdaptersGet { get; } = numberOfAdaptersGet;
        public AdlAdapterAdapterInfoGet AdapterInfoGet { get; } = adapterInfoGet;
        public AdlDisplayDisplayInfoGet DisplayInfoGet { get; } = displayInfoGet;
        public AdlDisplayGamutCaps GamutCaps { get; } = gamutCaps;
        public AdlDisplayGamutGet GamutGet { get; } = gamutGet;
        public AdlDisplayGamutSet GamutSet { get; } = gamutSet;

        public void Dispose()
        {
            try
            {
                _ = destroy();
            }
            catch
            {
            }
            finally
            {
                NativeLibrary.Free(library);
            }
        }
    }
}
