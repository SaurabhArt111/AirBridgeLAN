using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AirBridge.Core.Infrastructure;

/// <summary>
/// All on-disk locations.
///   %LOCALAPPDATA%\AirBridge     settings, activity log, device identity: owned and readable by this Windows user only
///   %ProgramData%\AirBridge      recovery state: written by the elevated helper only, readable by users (it is replayed with admin rights)
/// </summary>
public static class AppPaths
{
    public static string UserDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirBridge");
    public static string MachineDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AirBridge");

    /// <summary>Data folder of AirBridge 1.0 and 1.1 (administrators only). Read once by the helper for "Import".</summary>
    public static string LegacyDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AirBridgeLAN");

    public static string RecoveryFile => Path.Combine(MachineDir, "recovery.json");
    public static string StateLockFile => Path.Combine(MachineDir, "netstate.lock");
    /// <summary>What the helper did after the app was gone; the app copies it into its log at the next start.</summary>
    public static string HelperReportFile => Path.Combine(MachineDir, "last-session.json");

    public static string DatabaseFile => Path.Combine(UserDir, "activity.db");
    public static string DatabaseKeyFile => Path.Combine(UserDir, "activity.key");
    public static string CertificateFile => Path.Combine(UserDir, "device.pfx.dpapi");
    public static string SettingsFile => Path.Combine(UserDir, "settings.json");
    /// <summary>The devices that the right-click menu offers.</summary>
    public static string MenuDevicesFile => Path.Combine(UserDir, "devices.txt");
    /// <summary>Text and screenshots pasted for sending. Emptied after a day.</summary>
    public static string OutboxDir => Path.Combine(UserDir, "outbox");

    public static string DefaultDownloadDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AirBridge");

    /// <summary>The user profile already restricts this folder to the user, SYSTEM and administrators.</summary>
    public static void EnsureUserDir() => Directory.CreateDirectory(UserDir);

    /// <summary>
    /// Elevated helper only. Any user can create folders in %ProgramData%, so an existing folder is used only if an administrator
    /// or SYSTEM owns it and it is not a link; otherwise someone could plant a recovery file that is later applied with admin rights.
    /// </summary>
    public static void EnsureMachineDir()
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateDirectory(MachineDir); return; }

        var acl = new DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm("O:BAG:BAD:PAI(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BU)");
        var dir = new DirectoryInfo(MachineDir);
        if (!dir.Exists) dir.Create(acl);
        dir.Refresh();
        if (!IsAdminOwned(dir))
            throw new SecurityException($"The folder {MachineDir} was not created by an administrator. Delete it, then start Transfer Mode again.");
        dir.SetAccessControl(acl);
    }

    internal static bool IsAdminOwned(DirectoryInfo dir)
    {
        if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        if (!OperatingSystem.IsWindows()) return true;
        return dir.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
               (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }
}
