using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace HonorMagicBookHelper;

/// <summary>The five sound presets of PC Manager's smart audio page.</summary>
internal enum AudioProfile
{
    Smart = 0,
    Movie = 1,
    Music = 2,
    Game = 3,
    Call = 4
}

/// <summary>
/// The speaker presets are Nahimic audio profiles. Writing only
/// <c>Applications\Default\ProfileId</c> (plus <c>NotificationClients\*\ApplicationChanged</c>)
/// does not push the profile's <c>kSet_*</c> DSP parameters into active entries under
/// <c>Streams\*</c> unless the Nahimic UI is open. Calling <c>NSControl</c> in
/// <c>NahimicAPO4API.dll</c> runs <c>CNSApplication::SetProfile</c>, which updates
/// <c>ProfileId</c>, refreshes every active stream for <c>Default</c>, and emits the
/// <c>ApplicationChanged</c> notification in one step.
///
/// The five ids below were read off the machine while PC Manager switched modes one by one:
/// the profile tree in the same key holds exactly these five, so the mapping is not a guess.
/// Reading needs no rights; writing does, and goes through the privileged task like every other
/// hardware write.
/// </summary>
internal static class NahimicAudio
{
    private const string KeyPath =
        @"SOFTWARE\Nahimic\NahimicAPO4\A-Volute.Nahimic\NahimicSettings\Applications\Default";

    private const string NotificationClientsPath =
        @"SOFTWARE\Nahimic\NahimicAPO4\A-Volute.Nahimic\NahimicSettings\NotificationClients";

    private const string ProductId = "A-Volute.Nahimic";
    private const string ValueName = "ProfileId";
    private const string AppIdValueName = "AppId";

    private static readonly Guid NsControlClsid = new("7E4EF2C1-2862-11E9-B56E-0800200C9A66");

    internal static readonly AudioProfile[] Profiles = Enum.GetValues<AudioProfile>();

    internal static string ProfileId(AudioProfile profile) => profile switch
    {
        AudioProfile.Smart => "{8AC497F0-3975-4018-A9EF-B08CF31379BD}",
        AudioProfile.Movie => "{77F15D11-D6B9-11E7-8F1A-0800200C9A66}",
        AudioProfile.Music => "{77F15D10-D6B9-11E7-8F1A-0800200C9A66}",
        AudioProfile.Game => "{77F18421-D6B9-11E7-8F1A-0800200C9A66}",
        AudioProfile.Call => "{77F18420-D6B9-11E7-8F1A-0800200C9A66}",
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Undefined audio profile.")
    };

    internal static string Name(AudioProfile profile) => profile switch
    {
        AudioProfile.Smart => L.T("Динамический", "Dynamic", "动态"),
        AudioProfile.Movie => L.T("Кино", "Movie", "电影"),
        AudioProfile.Music => L.T("Музыка", "Music", "音乐"),
        AudioProfile.Game => L.T("Игра", "Game", "游戏"),
        _ => L.T("Звонок", "Call", "通话")
    };

    /// <summary>
    /// True when the Nahimic settings key carries a string ProfileId; unknown profile IDs
    /// still count as available so the section stays visible.
    /// </summary>
    internal static bool IsAvailable
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
                return key?.GetValue(ValueName) is string;
            }
            catch (Exception exception)
            {
                AppLog.Error("Could not read the Nahimic audio profile", exception);
                return false;
            }
        }
    }

    /// <summary>The profile in use, or null when something else wrote a profile id.</summary>
    internal static AudioProfile? Current
    {
        get
        {
            string? id;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
                id = key?.GetValue(ValueName) as string;
            }
            catch (Exception exception)
            {
                AppLog.Error("Could not read the Nahimic audio profile", exception);
                return null;
            }

            if (id is null)
                return null;

            foreach (var profile in Profiles)
            {
                if (string.Equals(ProfileId(profile), id, StringComparison.OrdinalIgnoreCase))
                    return profile;
            }

            return null;
        }
    }

    /// <summary>Runs in the privileged instance; the caller has already checked the key exists.</summary>
    internal static void Write(AudioProfile profile)
        => WriteCore(
            profile,
            TryApplyViaCom,
            WriteRegistryFallback,
            ReadCurrentProfileId,
            AppLog.Info);

    internal static void WriteCore(
        AudioProfile profile,
        Func<Guid, bool> applyViaCom,
        Action<AudioProfile> writeRegistryFallback,
        Func<string?> readProfileId,
        Action<string> logInfo)
    {
        var wanted = ProfileId(profile);
        var wantedGuid = Guid.Parse(wanted);

        if (applyViaCom(wantedGuid))
        {
            if (string.Equals(readProfileId(), wanted, StringComparison.OrdinalIgnoreCase))
                return;

            logInfo($"Nahimic NSControl SetProfile succeeded for {profile}, but readback did not match; falling back to registry write");
        }
        else
        {
            logInfo($"Falling back to direct Nahimic registry write for {profile}");
        }

        writeRegistryFallback(profile);
    }

    private static string? ReadCurrentProfileId()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not read back the Nahimic audio profile", exception);
            return null;
        }
    }

    private static bool TryApplyViaCom(Guid targetProfileId)
    {
        object? instance = null;
        INSApplication? app = null;
        INSProfile? targetProfile = null;
        try
        {
            var type = Type.GetTypeFromCLSID(NsControlClsid, throwOnError: false);
            if (type is null)
                return false;

            instance = Activator.CreateInstance(type);
            if (instance is not INSControl control)
                return false;

            control.Initialize(ProductId);
            control.GetProfileCount(out var profileCount);
            for (var index = 0; index < profileCount; index++)
            {
                control.GetProfile(index, out var candidate);
                if (candidate is null)
                    continue;

                var matched = false;
                try
                {
                    candidate.GetId(out var candidateId);
                    if (candidateId == targetProfileId)
                    {
                        targetProfile = candidate;
                        matched = true;
                        break;
                    }
                }
                finally
                {
                    if (!matched)
                        ReleaseCom(candidate);
                }
            }

            if (targetProfile is null)
            {
                AppLog.Error($"Nahimic NSControl did not expose profile {targetProfileId:B}");
                return false;
            }

            control.OpenDefaultApplication(out app);
            if (app is null)
            {
                AppLog.Error("Nahimic NSControl returned null for the Default application");
                return false;
            }

            app.SetProfile(targetProfile);
            return true;
        }
        catch (Exception exception) when (exception is COMException
            or InvalidCastException
            or TypeLoadException
            or BadImageFormatException
            or EntryPointNotFoundException
            or PlatformNotSupportedException
            or UnauthorizedAccessException)
        {
            AppLog.Error($"Nahimic NSControl SetProfile failed for {targetProfileId:B}", exception);
            return false;
        }
        finally
        {
            ReleaseCom(targetProfile);
            ReleaseCom(app);
            ReleaseCom(instance);
        }
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.FinalReleaseComObject(comObject);
    }

    private static void WriteRegistryFallback(AudioProfile profile)
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true)
            ?? throw new PrivilegedCommandException(L.T(
                "Не удалось открыть настройки Nahimic для записи.",
                "Could not open the Nahimic settings for writing.",
                "无法写入 Nahimic 的音频设置。"));

        var wanted = ProfileId(profile);
        key.SetValue(ValueName, wanted, RegistryValueKind.String);
        if (!string.Equals(key.GetValue(ValueName) as string, wanted, StringComparison.OrdinalIgnoreCase))
        {
            throw new PrivilegedCommandException(L.T(
                "Аудиопрофиль не совпал при обратном чтении.",
                "The audio profile did not read back as written.",
                "音频配置写入后读回不一致。"));
        }

        // Best-effort notification matching PC Manager's ApplicationChanged entries so active
        // Nahimic clients can reload the updated Default profile without restarting playback.
        if (key.GetValue(AppIdValueName) is string appId && !string.IsNullOrWhiteSpace(appId))
            NotifyApplicationChangedBestEffort(appId);
    }

    private static void NotifyApplicationChangedBestEffort(string appId)
    {
        try
        {
            using var clients = Registry.LocalMachine.OpenSubKey(NotificationClientsPath);
            if (clients is null)
                return;

            var stamp = Stopwatch.GetTimestamp();
            foreach (var clientName in clients.GetSubKeyNames())
            {
                using var changed = clients.OpenSubKey($@"{clientName}\ApplicationChanged", writable: true);
                if (changed is null)
                    continue;

                var nextStamp = stamp;
                foreach (var existing in changed.GetValueNames())
                {
                    if (long.TryParse(existing, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        && parsed >= nextStamp)
                        nextStamp = parsed + 1;
                }

                changed.SetValue(nextStamp.ToString(CultureInfo.InvariantCulture), appId, RegistryValueKind.String);
            }
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not write Nahimic ApplicationChanged notification", exception);
        }
    }

    // Minimal COM declarations matching NahimicAPO4API.dll's TypeLib
    // ({74d716f0-2862-11e9-b56e-0800200c9a66}); declaration order must match the dual vtable.
    [ComImport, Guid("A108D080-10D7-11E4-9191-0800200C9A66"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INSProfile
    {
        void GetId(out Guid id);
        void GetName([MarshalAs(UnmanagedType.BStr)] out string name);
    }

    [ComImport, Guid("A108D081-10D7-11E4-9191-0800200C9A66"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INSApplication
    {
        void GetId(out Guid id);
        void GetExeName([MarshalAs(UnmanagedType.BStr)] out string name);
        void GetFullPath([MarshalAs(UnmanagedType.BStr)] out string fullPath);
        void GetName([MarshalAs(UnmanagedType.BStr)] out string name);
        void GetIconPath([MarshalAs(UnmanagedType.BStr)] out string iconPath);
        void SetIconPath([MarshalAs(UnmanagedType.BStr)] string iconPath);
        void GetProfile(out INSProfile profile);
        void SetProfile(INSProfile profile);
        void GetStreamCount(out int count);
    }

    [ComImport, Guid("7E4EF2C0-2862-11E9-B56E-0800200C9A66"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INSControl
    {
        void GetStreamCount(out int count);
        void GetApplicationCount(out int count);
        void GetApplication(int index, out INSApplication app);
        void AddApplication([MarshalAs(UnmanagedType.BStr)] string name, out INSApplication app);
        void RemoveApplication(INSApplication app);
        void OpenApplication([MarshalAs(UnmanagedType.BStr)] string fileName, out INSApplication app);
        void OpenDefaultApplication(out INSApplication app);
        void GetProfileCount(out int count);
        void GetProfile(int index, out INSProfile profile);
        void AddProfile([MarshalAs(UnmanagedType.BStr)] string name, out INSProfile profile);
        void RemoveProfile(INSProfile profile);
        void OpenProfile(Guid id, out INSProfile profile);
        void OpenDefaultProfile(out INSProfile profile);
        void OpenStore(out object store);
        void GetSettingSource(int setting, out int source);
        void GetVUMeterEnergy(int channel, int device, out float energy);
        void GetNahimicFormFactorOverride([MarshalAs(UnmanagedType.BStr)] string deviceId, out int ff);
        void SetNahimicFormFactorOverride([MarshalAs(UnmanagedType.BStr)] string deviceId, int ff);
        void RegisterNotificationClient(object client);
        void UnregisterNotificationClient(object client);
        void OpenApplicationById(Guid id, out INSApplication app);
        void DuplicateProfile(Guid sourceId, out INSProfile newProfile);
        void OpenEqPresetStore([MarshalAs(UnmanagedType.BStr)] string name, out object store);
        void AddEqPreset([MarshalAs(UnmanagedType.BStr)] string name);
        void GetCaptureEqPresetCount(out int count);
        void GetCaptureEqPresetName(int index, [MarshalAs(UnmanagedType.BStr)] out string name);
        void SetCurrentCaptureEqPreset([MarshalAs(UnmanagedType.BStr)] string name);
        void GetCurrentCaptureEqPreset([MarshalAs(UnmanagedType.BStr)] out string name);
        void SetUseGlobalProfile([MarshalAs(UnmanagedType.VariantBool)] bool useGlobal);
        void GetUseGlobalProfile([MarshalAs(UnmanagedType.VariantBool)] out bool useGlobal);
        void AddProfileFromGUID([MarshalAs(UnmanagedType.BStr)] string name, Guid id, out INSProfile profile);
        void SetGlobalProfile(INSProfile profile);
        void GetGlobalProfile(out INSProfile profile);
        void AddApplicationWithId([MarshalAs(UnmanagedType.BStr)] string name, Guid id, out INSApplication app);
        void Initialize([MarshalAs(UnmanagedType.BStr)] string productId);
    }
}
