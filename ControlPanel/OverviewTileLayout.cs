namespace HonorMagicBookHelper;

internal enum OverviewTileKind
{
    Battery = 0, Backlight = 1, RefreshRate = 2, Performance = 3,
    KeepAwake = 4, EyeCare = 5, WinKeyLock = 6, BacklightSchedule = 7,
    FnLock = 8, LidOpenPowerOn = 9, CallNoiseReduction = 10, ExternalBrightness = 11,
    ColorMode = 12, Touchscreen = 13, EyeCareColorMode = 14, NaturalLight = 15,
    RefreshRateAutoSwitch = 16, FunctionHotkeys = 17, LowChargerAlert = 18,
    LowBatteryAlert = 19, Notifications = 20,
    TouchpadGestureBrightness = 21, TouchpadGestureVolume = 22,
    TouchpadGestureControlCenter = 23, TouchpadGestureWindowCorners = 24,
    TouchpadPressure = 25, TouchpadHaptics = 26,
    AutoStart = 27, WindowTopMost = 28, SpeakerProfile = 29, MicScene = 30,
    WindowsTheme = 31, MicMute = 32, CameraMute = 33,
    WindowsPowerMode = 34, OneTimeFullCharge = 35
}

internal enum OverviewTileGroup
{
    BatteryAndPower = 0,
    DisplayAndEyeCare = 1,
    KeyboardAndKeys = 2,
    TouchAndGestures = 3,
    AudioAndSystem = 4
}

/// <summary>
/// Pure catalog, persistence and cycling rules for the overview shortcut tiles.
/// Free of WinForms instances, registry, WMI and localized strings.
/// </summary>
internal static class OverviewTileLayout
{
    internal const int MaxTiles = 8;
    internal const int MinTileColumnWidth = 200;

    internal static int ResolveColumnCount(
        int tileCount,
        int availableWidthPoints,
        int minColumnWidthPoints = MinTileColumnWidth)
    {
        if (tileCount <= 1)
            return 1;

        var fit = Math.Max(1, availableWidthPoints / Math.Max(1, minColumnWidthPoints));
        var desired = tileCount switch
        {
            <= 4 => 2,
            <= 7 => 3,
            _ => 4
        };
        return Math.Min(desired, fit);
    }

    internal static int? MoveFocusIndex(int index, int count, int columns, int rowDelta, int colDelta)
    {
        if (index < 0 || index >= count || columns <= 0)
            return null;

        var col = index % columns;
        if (colDelta < 0)
            return col > 0 ? index - 1 : null;
        if (colDelta > 0)
            return col + 1 < columns && index + 1 < count ? index + 1 : null;
        if (rowDelta < 0)
            return index - columns >= 0 ? index - columns : null;
        if (rowDelta > 0)
            return index + columns < count ? index + columns : null;
        return null;
    }

    internal static int ComputeInsertDestination(int sourceVisibleIndex, int targetVisibleIndex, bool insertAfter)
    {
        var insertBefore = targetVisibleIndex + (insertAfter ? 1 : 0);
        if (insertBefore == sourceVisibleIndex || insertBefore == sourceVisibleIndex + 1)
            return sourceVisibleIndex;
        return insertBefore > sourceVisibleIndex ? insertBefore - 1 : insertBefore;
    }

    private static readonly Dictionary<string, OverviewTileKind> IdLookup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["battery"] = OverviewTileKind.Battery,
        ["backlight"] = OverviewTileKind.Backlight,
        ["refresh_rate"] = OverviewTileKind.RefreshRate,
        ["performance"] = OverviewTileKind.Performance,
        ["keep_awake"] = OverviewTileKind.KeepAwake,
        ["eye_care"] = OverviewTileKind.EyeCare,
        ["win_key_lock"] = OverviewTileKind.WinKeyLock,
        ["backlight_schedule"] = OverviewTileKind.BacklightSchedule,
        ["fn_lock"] = OverviewTileKind.FnLock,
        ["lid_open_power_on"] = OverviewTileKind.LidOpenPowerOn,
        ["call_noise_reduction"] = OverviewTileKind.CallNoiseReduction,
        ["external_brightness"] = OverviewTileKind.ExternalBrightness,
        ["color_mode"] = OverviewTileKind.ColorMode,
        ["touchscreen"] = OverviewTileKind.Touchscreen,
        ["eye_care_mode"] = OverviewTileKind.EyeCareColorMode,
        ["natural_light"] = OverviewTileKind.NaturalLight,
        ["refresh_rate_auto"] = OverviewTileKind.RefreshRateAutoSwitch,
        ["function_hotkeys"] = OverviewTileKind.FunctionHotkeys,
        ["low_charger_alert"] = OverviewTileKind.LowChargerAlert,
        ["low_battery_alert"] = OverviewTileKind.LowBatteryAlert,
        ["notifications"] = OverviewTileKind.Notifications,
        ["gesture_brightness"] = OverviewTileKind.TouchpadGestureBrightness,
        ["gesture_volume"] = OverviewTileKind.TouchpadGestureVolume,
        ["gesture_control_center"] = OverviewTileKind.TouchpadGestureControlCenter,
        ["gesture_corners"] = OverviewTileKind.TouchpadGestureWindowCorners,
        ["touchpad_pressure"] = OverviewTileKind.TouchpadPressure,
        ["touchpad_haptics"] = OverviewTileKind.TouchpadHaptics,
        ["auto_start"] = OverviewTileKind.AutoStart,
        ["window_topmost"] = OverviewTileKind.WindowTopMost,
        ["speaker_profile"] = OverviewTileKind.SpeakerProfile,
        ["mic_scene"] = OverviewTileKind.MicScene,
        ["windows_theme"] = OverviewTileKind.WindowsTheme,
        ["mic_mute"] = OverviewTileKind.MicMute,
        ["camera_mute"] = OverviewTileKind.CameraMute,
        ["windows_power_mode"] = OverviewTileKind.WindowsPowerMode,
        ["one_time_full_charge"] = OverviewTileKind.OneTimeFullCharge
    };

    // Retired low-frequency settings (FunctionHotkeys, LowChargerAlert, LowBatteryAlert,
    // Notifications, AutoStart, WindowTopMost) remain in IdLookup/ToId for existing configs
    // but are intentionally omitted from the add/replace candidate catalog.
    private static readonly (OverviewTileGroup Group, OverviewTileKind[] Kinds)[] GroupDefinitions =
    [
        (OverviewTileGroup.BatteryAndPower,
            [OverviewTileKind.Battery, OverviewTileKind.OneTimeFullCharge, OverviewTileKind.Performance,
             OverviewTileKind.WindowsPowerMode, OverviewTileKind.KeepAwake, OverviewTileKind.LidOpenPowerOn]),
        (OverviewTileGroup.DisplayAndEyeCare,
            [OverviewTileKind.RefreshRate, OverviewTileKind.RefreshRateAutoSwitch, OverviewTileKind.ColorMode,
             OverviewTileKind.EyeCare, OverviewTileKind.EyeCareColorMode, OverviewTileKind.NaturalLight,
             OverviewTileKind.ExternalBrightness]),
        (OverviewTileGroup.KeyboardAndKeys,
            [OverviewTileKind.Backlight, OverviewTileKind.BacklightSchedule, OverviewTileKind.FnLock,
             OverviewTileKind.WinKeyLock]),
        (OverviewTileGroup.TouchAndGestures,
            [OverviewTileKind.Touchscreen, OverviewTileKind.TouchpadPressure, OverviewTileKind.TouchpadHaptics,
             OverviewTileKind.TouchpadGestureBrightness, OverviewTileKind.TouchpadGestureVolume,
             OverviewTileKind.TouchpadGestureControlCenter, OverviewTileKind.TouchpadGestureWindowCorners]),
        (OverviewTileGroup.AudioAndSystem,
            [OverviewTileKind.WindowsTheme, OverviewTileKind.MicMute, OverviewTileKind.CameraMute,
             OverviewTileKind.SpeakerProfile, OverviewTileKind.MicScene, OverviewTileKind.CallNoiseReduction])
    ];

    // Underlying values (2, 3, 19) are not contiguous; never step by (int) + 1.
    private static readonly MicrophoneScene[] MicrophoneSceneOrder =
        [MicrophoneScene.Single, MicrophoneScene.Group, MicrophoneScene.Ambient];

    internal static IReadOnlyDictionary<string, OverviewTileKind> Ids { get; } = IdLookup;

    internal static IReadOnlyList<OverviewTileKind> DefaultIds { get; } =
        Array.AsReadOnly(new[]
        {
            OverviewTileKind.Battery, OverviewTileKind.Performance,
            OverviewTileKind.RefreshRate, OverviewTileKind.EyeCare,
            OverviewTileKind.Backlight, OverviewTileKind.WindowsTheme
        });

    internal static string ToId(OverviewTileKind kind) => kind switch
    {
        OverviewTileKind.Battery => "battery",
        OverviewTileKind.Backlight => "backlight",
        OverviewTileKind.RefreshRate => "refresh_rate",
        OverviewTileKind.Performance => "performance",
        OverviewTileKind.KeepAwake => "keep_awake",
        OverviewTileKind.EyeCare => "eye_care",
        OverviewTileKind.WinKeyLock => "win_key_lock",
        OverviewTileKind.BacklightSchedule => "backlight_schedule",
        OverviewTileKind.FnLock => "fn_lock",
        OverviewTileKind.LidOpenPowerOn => "lid_open_power_on",
        OverviewTileKind.CallNoiseReduction => "call_noise_reduction",
        OverviewTileKind.ExternalBrightness => "external_brightness",
        OverviewTileKind.ColorMode => "color_mode",
        OverviewTileKind.Touchscreen => "touchscreen",
        OverviewTileKind.EyeCareColorMode => "eye_care_mode",
        OverviewTileKind.NaturalLight => "natural_light",
        OverviewTileKind.RefreshRateAutoSwitch => "refresh_rate_auto",
        OverviewTileKind.FunctionHotkeys => "function_hotkeys",
        OverviewTileKind.LowChargerAlert => "low_charger_alert",
        OverviewTileKind.LowBatteryAlert => "low_battery_alert",
        OverviewTileKind.Notifications => "notifications",
        OverviewTileKind.TouchpadGestureBrightness => "gesture_brightness",
        OverviewTileKind.TouchpadGestureVolume => "gesture_volume",
        OverviewTileKind.TouchpadGestureControlCenter => "gesture_control_center",
        OverviewTileKind.TouchpadGestureWindowCorners => "gesture_corners",
        OverviewTileKind.TouchpadPressure => "touchpad_pressure",
        OverviewTileKind.TouchpadHaptics => "touchpad_haptics",
        OverviewTileKind.AutoStart => "auto_start",
        OverviewTileKind.WindowTopMost => "window_topmost",
        OverviewTileKind.SpeakerProfile => "speaker_profile",
        OverviewTileKind.MicScene => "mic_scene",
        OverviewTileKind.WindowsTheme => "windows_theme",
        OverviewTileKind.MicMute => "mic_mute",
        OverviewTileKind.CameraMute => "camera_mute",
        OverviewTileKind.WindowsPowerMode => "windows_power_mode",
        OverviewTileKind.OneTimeFullCharge => "one_time_full_charge",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    internal static PanelPageKind? GetJumpPage(OverviewTileKind kind) => kind switch
    {
        OverviewTileKind.Battery => PanelPageKind.Power,
        OverviewTileKind.Backlight => PanelPageKind.Keyboard,
        OverviewTileKind.RefreshRate => PanelPageKind.Display,
        OverviewTileKind.Performance => PanelPageKind.Power,
        OverviewTileKind.KeepAwake => PanelPageKind.Display,
        OverviewTileKind.EyeCare => PanelPageKind.EyeCare,
        OverviewTileKind.WinKeyLock => PanelPageKind.Keyboard,
        OverviewTileKind.BacklightSchedule => PanelPageKind.Keyboard,
        OverviewTileKind.FnLock => PanelPageKind.Keyboard,
        OverviewTileKind.LidOpenPowerOn => PanelPageKind.Power,
        OverviewTileKind.CallNoiseReduction => PanelPageKind.Audio,
        OverviewTileKind.ExternalBrightness => PanelPageKind.Display,
        OverviewTileKind.ColorMode => PanelPageKind.Display,
        OverviewTileKind.Touchscreen => PanelPageKind.Touchpad,
        OverviewTileKind.EyeCareColorMode => PanelPageKind.EyeCare,
        OverviewTileKind.NaturalLight => PanelPageKind.EyeCare,
        OverviewTileKind.RefreshRateAutoSwitch => PanelPageKind.Display,
        OverviewTileKind.FunctionHotkeys => PanelPageKind.HonorServices,
        OverviewTileKind.LowChargerAlert => PanelPageKind.Power,
        OverviewTileKind.LowBatteryAlert => PanelPageKind.Power,
        OverviewTileKind.Notifications => PanelPageKind.Settings,
        OverviewTileKind.TouchpadGestureBrightness => PanelPageKind.Touchpad,
        OverviewTileKind.TouchpadGestureVolume => PanelPageKind.Touchpad,
        OverviewTileKind.TouchpadGestureControlCenter => PanelPageKind.Touchpad,
        OverviewTileKind.TouchpadGestureWindowCorners => PanelPageKind.Touchpad,
        OverviewTileKind.TouchpadPressure => PanelPageKind.Touchpad,
        OverviewTileKind.TouchpadHaptics => PanelPageKind.Touchpad,
        OverviewTileKind.AutoStart => PanelPageKind.Settings,
        OverviewTileKind.WindowTopMost => PanelPageKind.Settings,
        OverviewTileKind.SpeakerProfile => PanelPageKind.Audio,
        OverviewTileKind.MicScene => PanelPageKind.Audio,
        OverviewTileKind.WindowsTheme => PanelPageKind.Settings,
        OverviewTileKind.MicMute => null,
        OverviewTileKind.CameraMute => null,
        OverviewTileKind.WindowsPowerMode => PanelPageKind.Power,
        OverviewTileKind.OneTimeFullCharge => PanelPageKind.Power,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    internal static IReadOnlyList<OverviewTileKind> Parse(string? raw)
    {
        var result = new List<OverviewTileKind>();
        if (string.IsNullOrEmpty(raw))
            return result;

        var seen = new HashSet<OverviewTileKind>();
        foreach (var segment in raw.Split(','))
        {
            if (result.Count >= MaxTiles)
                break;
            var id = segment.Trim();
            if (id.Length == 0)
                continue;
            if (IdLookup.TryGetValue(id, out var kind) && seen.Add(kind))
                result.Add(kind);
        }
        return result;
    }

    internal static IReadOnlyList<OverviewTileKind> ResolveConfigured(string? raw)
        => raw is null ? new List<OverviewTileKind>(DefaultIds) : Parse(raw);

    internal static string Serialize(IReadOnlyList<OverviewTileKind> configured)
    {
        var ids = new List<string>(configured.Count);
        foreach (var kind in configured)
            ids.Add(ToId(kind));
        return string.Join(",", ids);
    }

    internal static IReadOnlyList<OverviewTileKind> Add(IReadOnlyList<OverviewTileKind> configured, OverviewTileKind kind)
    {
        if (configured.Contains(kind) || configured.Count >= MaxTiles)
            return new List<OverviewTileKind>(configured);
        var result = new List<OverviewTileKind>(configured) { kind };
        return result;
    }

    internal static IReadOnlyList<OverviewTileKind> ReplaceAt(
        IReadOnlyList<OverviewTileKind> configured, int rawIndex, OverviewTileKind kind)
    {
        if (rawIndex < 0 || rawIndex >= configured.Count || configured.Contains(kind))
            return new List<OverviewTileKind>(configured);
        var result = new List<OverviewTileKind>(configured);
        result[rawIndex] = kind;
        return result;
    }

    internal static IReadOnlyList<OverviewTileKind> RemoveAt(IReadOnlyList<OverviewTileKind> configured, int rawIndex)
    {
        if (rawIndex < 0 || rawIndex >= configured.Count)
            return new List<OverviewTileKind>(configured);
        var result = new List<OverviewTileKind>(configured);
        result.RemoveAt(rawIndex);
        return result;
    }

    internal static IReadOnlyList<OverviewTileKind> MoveVisible(
        IReadOnlyList<OverviewTileKind> configured, int rawIndex, int delta, Func<OverviewTileKind, bool> isVisible)
    {
        var result = new List<OverviewTileKind>(configured);
        if (rawIndex < 0 || rawIndex >= result.Count || delta == 0 || isVisible is null)
            return result;
        var visibleIndices = new List<int>();
        for (int i = 0; i < result.Count; i++)
            if (isVisible(result[i]))
                visibleIndices.Add(i);
        int pos = visibleIndices.IndexOf(rawIndex);
        if (pos < 0)
            return result; // Hidden item itself never moves.

        int targetPos = delta < 0 ? pos - 1 : pos + 1;
        if (targetPos < 0 || targetPos >= visibleIndices.Count)
            return result;

        // Swapping the two visible slots keeps every hidden item's array index and kind unchanged.
        int a = visibleIndices[pos];
        int b = visibleIndices[targetPos];
        (result[a], result[b]) = (result[b], result[a]);
        return result;
    }

    internal static bool IsGestureTileSupported(bool touchpadSupported, bool gestureCapable)
        => touchpadSupported && gestureCapable;

    internal static bool IsEyeCareColorModeSupported(bool pixelTransformationAvailable)
        => pixelTransformationAvailable;

    internal static bool IsColorModeSupported(bool colorModeSupported, bool anyColorSpaceAvailable)
        => colorModeSupported && anyColorSpaceAvailable;

    internal static bool IsAutoRefreshRateSupported(int rateCount)
        => rateCount > 1;

    internal static WindowsPowerMode NextWindowsPowerMode(WindowsPowerMode? current, bool includeBestPerformance) => current switch
    {
        WindowsPowerMode.BestPowerEfficiency => WindowsPowerMode.Balanced,
        WindowsPowerMode.Balanced => includeBestPerformance
            ? WindowsPowerMode.BestPerformance
            : WindowsPowerMode.BestPowerEfficiency,
        WindowsPowerMode.BestPerformance => WindowsPowerMode.BestPowerEfficiency,
        _ => WindowsPowerMode.Balanced
    };

    internal static bool CanToggleOneTimeFullCharge(BatteryProtectionMode? currentMode, BatteryProtectionMode? restoreMode)
        => restoreMode.HasValue || currentMode is not null and not BatteryProtectionMode.Disabled;

    internal static bool CanCommitTileResult(int startedGeneration, int currentGeneration, bool tilePresent)
        => startedGeneration == currentGeneration && tilePresent;

    internal static IReadOnlyList<OverviewTileKind> MoveVisibleTo(
        IReadOnlyList<OverviewTileKind> configured,
        int fromRawIndex,
        int toRawIndex,
        Func<OverviewTileKind, bool> isVisible)
    {
        var result = new List<OverviewTileKind>(configured);
        if (fromRawIndex < 0 || fromRawIndex >= result.Count
            || toRawIndex < 0 || toRawIndex >= result.Count
            || fromRawIndex == toRawIndex || isVisible is null)
            return result;

        var visibleIndices = new List<int>();
        for (var i = 0; i < result.Count; i++)
            if (isVisible(result[i]))
                visibleIndices.Add(i);

        var fromPos = visibleIndices.IndexOf(fromRawIndex);
        var toPos = visibleIndices.IndexOf(toRawIndex);
        if (fromPos < 0 || toPos < 0 || fromPos == toPos)
            return result;

        // Shift only visible items across the visible slots so every hidden item keeps its exact raw index.
        var visibleItems = new List<OverviewTileKind>(visibleIndices.Count);
        foreach (var idx in visibleIndices)
            visibleItems.Add(result[idx]);

        var moved = visibleItems[fromPos];
        visibleItems.RemoveAt(fromPos);
        visibleItems.Insert(toPos, moved);

        for (var pos = 0; pos < visibleIndices.Count; pos++)
            result[visibleIndices[pos]] = visibleItems[pos];

        return result;
    }

    internal static IReadOnlyList<OverviewTileKind> ResetToDefault()
        => new List<OverviewTileKind>(DefaultIds);

    internal static IReadOnlyList<(OverviewTileKind Kind, int RawIndex)> VisibleEntries(
        IReadOnlyList<OverviewTileKind> configured, Func<OverviewTileKind, bool> isSupported)
    {
        var result = new List<(OverviewTileKind Kind, int RawIndex)>();
        for (int i = 0; i < configured.Count; i++)
            if (isSupported(configured[i]))
                result.Add((configured[i], i));
        return result;
    }

    internal static IReadOnlyList<(OverviewTileGroup Group, IReadOnlyList<OverviewTileKind> Kinds)> CandidatesGrouped(
        IReadOnlyList<OverviewTileKind> configured, Func<OverviewTileKind, bool> isSupported)
    {
        var result = new List<(OverviewTileGroup Group, IReadOnlyList<OverviewTileKind> Kinds)>();
        foreach (var (group, kinds) in GroupDefinitions)
        {
            var candidates = new List<OverviewTileKind>();
            foreach (var kind in kinds)
                if (!configured.Contains(kind) && isSupported(kind))
                    candidates.Add(kind);
            if (candidates.Count > 0)
                result.Add((group, candidates));
        }
        return result;
    }

    internal static BatteryProtectionMode NextBatteryMode(BatteryProtectionMode? current) => current switch
    {
        BatteryProtectionMode.Office => BatteryProtectionMode.Home,
        BatteryProtectionMode.Home => BatteryProtectionMode.Travel,
        BatteryProtectionMode.Travel => BatteryProtectionMode.Office,
        _ => BatteryProtectionMode.Office
    };

    // The cycling functions keep their historical null fallbacks for compatibility, so tile
    // clicks gate on a known reading first: cycling an unknown state would write a real mode.
    internal static bool CanCycleBatteryMode(BatteryProtectionMode? current) => current.HasValue;

    internal static bool CanCycleBacklight(KeyboardBacklightLevel? current) => current.HasValue;

    internal static bool CanCycleFnLock(FnLockMode? current) => current.HasValue;

    internal static KeyboardBacklightLevel NextBacklightLevel(KeyboardBacklightLevel? current) => current switch
    {
        KeyboardBacklightLevel.Off => KeyboardBacklightLevel.Low,
        KeyboardBacklightLevel.Low => KeyboardBacklightLevel.High,
        KeyboardBacklightLevel.High => KeyboardBacklightLevel.Off,
        _ => KeyboardBacklightLevel.Off
    };

    internal static WinKeyLockMode NextWinKeyLockMode(WinKeyLockMode current) => current switch
    {
        WinKeyLockMode.Normal => WinKeyLockMode.BlockStandalone,
        WinKeyLockMode.BlockStandalone => WinKeyLockMode.Normal,
        _ => WinKeyLockMode.Normal
    };

    internal static FnLockMode NextFnLockMode(FnLockMode? current) => current switch
    {
        FnLockMode.Multimedia => FnLockMode.FunctionKeys,
        FnLockMode.FunctionKeys => FnLockMode.Multimedia,
        _ => FnLockMode.Multimedia
    };

    internal static EyeCareColorMode NextEyeCareColorMode(EyeCareColorMode current) => current switch
    {
        EyeCareColorMode.Off => EyeCareColorMode.Ebook,
        EyeCareColorMode.Ebook => EyeCareColorMode.Comfort,
        EyeCareColorMode.Comfort => EyeCareColorMode.Off,
        _ => EyeCareColorMode.Off
    };

    internal static EyeCareColorSpace NextColorSpace(EyeCareColorSpace current, IReadOnlyList<EyeCareColorSpace> available)
    {
        if (available is null || available.Count == 0)
            return current;
        var index = -1;
        for (int i = 0; i < available.Count; i++)
        {
            if (available[i] == current)
            {
                index = i;
                break;
            }
        }
        if (index < 0 || index == available.Count - 1)
            return available[0];
        return available[index + 1];
    }

    internal static TouchpadPressureSensitivity NextTouchpadPressure(TouchpadPressureSensitivity? current) => current switch
    {
        TouchpadPressureSensitivity.Low => TouchpadPressureSensitivity.High,
        TouchpadPressureSensitivity.High => TouchpadPressureSensitivity.Low,
        _ => TouchpadPressureSensitivity.Low
    };

    internal static TouchpadHapticsLevel NextTouchpadHaptics(TouchpadHapticsLevel? current) => current switch
    {
        TouchpadHapticsLevel.Low => TouchpadHapticsLevel.Medium,
        TouchpadHapticsLevel.Medium => TouchpadHapticsLevel.High,
        TouchpadHapticsLevel.High => TouchpadHapticsLevel.Low,
        _ => TouchpadHapticsLevel.Low
    };

    internal static MicrophoneScene NextMicrophoneScene(MicrophoneScene? current)
    {
        var index = -1;
        for (int i = 0; i < MicrophoneSceneOrder.Length; i++)
        {
            if (MicrophoneSceneOrder[i] == current)
            {
                index = i;
                break;
            }
        }
        return index < 0 ? MicrophoneScene.Single : MicrophoneSceneOrder[(index + 1) % MicrophoneSceneOrder.Length];
    }

    internal static AudioProfile? NextSpeakerProfile(AudioProfile? current, IReadOnlyList<AudioProfile>? profiles)
    {
        if (profiles is null || profiles.Count == 0)
            return null;
        var index = -1;
        for (int i = 0; i < profiles.Count; i++)
        {
            if (profiles[i] == current)
            {
                index = i;
                break;
            }
        }
        if (index < 0)
            return profiles[0];
        return profiles[(index + 1) % profiles.Count];
    }
}
