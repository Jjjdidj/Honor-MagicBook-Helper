using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace HonorMagicBookHelper;

/// <summary>
/// Camera switch (F8 key).
///
/// The camera remains an enabled device: frames are suppressed by the Device MFT in the
/// camera driver. It reads `HKLM\SOFTWARE\HONOR\ASvidDMFT\Settings\CameraStatus`
/// right in the frame processing (`ControlPrivacy` in SonixDeviceMFT.dll), so
/// writing the value changes the picture immediately, even on a live stream - neither reconnecting
/// the device nor restarting applications is required. 1 - the camera sees,
/// 0 - applications receive a black frame.
///
/// The same value is used by Honor PC Manager: captured by a probe from a running
/// MagicBook Pro 14 - when F8 is pressed (OemWMIEvent 0x288) it toggles
/// exactly CameraStatus, without touching either the Windows privacy switches
/// or the state of the device itself.
///
/// The key belongs to administrators, so write permission is granted to the current
/// user once - by the privileged task, as for ACPI-WMI.
/// </summary>
internal static class CameraMuteController
{
    private const string SettingsPath = @"SOFTWARE\HONOR\ASvidDMFT\Settings";
    private const string CameraStatusValue = "CameraStatus";

    internal static string UnsupportedMessage => L.T(
        "Драйвер не поддерживает выключатель камеры.",
        "The camera switch is not supported by this driver.",
        "当前驱动不支持摄像头开关。");

    /// <summary>
    /// Rejects writes when ASvidDMFT is absent so CLI and privileged task paths never
    /// create an unused registry key and falsely report the camera as disabled.
    /// </summary>
    internal static void EnsureSupported(bool isSupported)
    {
        if (!isSupported)
            throw new PrivilegedCommandException(UnsupportedMessage);
    }

    /// <summary>
    /// true when HONOR's camera privacy filter registry key is present. Without ASvidDMFT
    /// installed, writing CameraStatus would leave the live video feed untouched while
    /// falsely reporting the camera as disabled.
    /// </summary>
    internal static bool IsSupported()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SettingsPath);
            return key is not null;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not probe the camera switch", exception);
            return false;
        }
    }

    /// <summary>
    /// true - the camera is currently off. If the value is absent (a driver with this MFT
    /// is not installed) - the camera is considered on.
    /// </summary>
    internal static bool IsCameraOff()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SettingsPath);
            return key?.GetValue(CameraStatusValue) as int? == 0;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not read the camera switch", exception);
            return false;
        }
    }

    /// <summary>
    /// true - write permission has already been granted and the value is written from here directly.
    /// The check changes nothing: the key is only opened for writing.
    /// </summary>
    internal static bool IsWriteAllowed()
    {
        using var key = OpenForWrite();
        return key is not null;
    }

    /// <summary>
    /// Fast path: writing from a normal process. Returns false until write
    /// permission is granted - then the caller goes through the privileged task.
    /// </summary>
    internal static bool TrySetCameraOff(bool off)
    {
        using var key = OpenForWrite();
        if (key is null)
            return false;

        try
        {
            key.SetValue(CameraStatusValue, off ? 0 : 1, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not write the camera switch", exception);
            return false;
        }
    }

    private static RegistryKey? OpenForWrite()
    {
        try
        {
            // The rights are granted narrowly, for two value operations: opening
            // the whole key for writing would also request creating subkeys
            // and would run into a denial.
            return Registry.LocalMachine.OpenSubKey(
                SettingsPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.QueryValues | RegistryRights.SetValue);
        }
        catch (Exception)
        {
            // Access denied is expected here: the key is opened for writing only to
            // administrators until the permission is granted.
            return null;
        }
    }

    // Runs in the privileged instance of the application.
    internal static void SetCameraOff(bool off)
    {
        EnsureSupported(IsSupported());
        using var key = Registry.LocalMachine.OpenSubKey(
            SettingsPath,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.SetValue)
            ?? throw new PrivilegedCommandException(UnsupportedMessage);
        key.SetValue(CameraStatusValue, off ? 0 : 1, RegistryValueKind.DWord);
    }

    private const string GrantedSidValueName = "GrantedCameraSid";

    // Runs in the privileged instance of the application.
    internal static void GrantAccess()
    {
        EnsureSupported(IsSupported());
        var sid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Не удалось определить SID пользователя.");

        // Changing the access list requires a separate right; normal write access
        // does not include it. Only existing ASvidDMFT keys are granted access; an
        // absent key means the machine lacks HONOR's camera privacy filter.
        using var key = Registry.LocalMachine.OpenSubKey(
            SettingsPath,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)
            ?? throw new PrivilegedCommandException(UnsupportedMessage);

        // The rights are granted narrowly - for reading and writing the values of this key:
        // the rest of its contents is configured by the camera driver.
        var security = key.GetAccessControl(AccessControlSections.Access);
        var desiredRights = RegistryRights.QueryValues | RegistryRights.SetValue;
        var hasRule = false;
        foreach (RegistryAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && rule.IdentityReference is SecurityIdentifier existingSid
                && existingSid == sid
                && (rule.RegistryRights & desiredRights) == desiredRights)
            {
                hasRule = true;
                break;
            }
        }

        if (!hasRule)
        {
            security.AddAccessRule(new RegistryAccessRule(
                sid,
                desiredRights,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
            key.SetAccessControl(security);
            HonorAcpiDirect.RecordGrantedSid(GrantedSidValueName, sid.Value);
        }
    }

    // Runs in the elevated uninstall cleanup instance: removes only the ACE recorded by GrantAccess.
    internal static void RevokeAccess()
    {
        var recordedSid = HonorAcpiDirect.ReadGrantedSid(GrantedSidValueName);
        if (string.IsNullOrEmpty(recordedSid))
            return;

        using var key = Registry.LocalMachine.OpenSubKey(
            SettingsPath,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
        if (key is null)
        {
            HonorAcpiDirect.ClearGrantedSid(GrantedSidValueName);
            return;
        }

        var security = key.GetAccessControl(AccessControlSections.Access);
        security.RemoveAccessRule(new RegistryAccessRule(
            new SecurityIdentifier(recordedSid),
            RegistryRights.QueryValues | RegistryRights.SetValue,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        key.SetAccessControl(security);
        HonorAcpiDirect.ClearGrantedSid(GrantedSidValueName);
    }
}
