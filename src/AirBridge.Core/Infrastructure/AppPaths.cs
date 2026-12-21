using System.Security.AccessControl;

namespace AirBridge.Core.Infrastructure;

/// <summary>All on-disk locations used by AirBridge LAN. Lives in %ProgramData% so that the
/// elevated app, the watchdog process and startup recovery always see the same files.</summary>
public static class AppPaths
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AirBridgeLAN");

    public static string RecoveryFile => Path.Combine(DataDir, "recovery.json");
    public static string StateLockFile => Path.Combine(DataDir, "netstate.lock");
    public static string DatabaseFile => Path.Combine(DataDir, "audit.db");
    public static string DatabaseKeyFile => Path.Combine(DataDir, "audit.key");
    public static string CertificateFile => Path.Combine(DataDir, "device.pfx.dpapi");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    public static string DefaultDownloadDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AirBridge");

    public static void EnsureCreated()
    {
        bool existed = Directory.Exists(DataDir);
        Directory.CreateDirectory(DataDir);
        if (existed || !OperatingSystem.IsWindows()) return;
        try
        {
            // Administrators + SYSTEM only: a standard user must not be able to edit recovery.json
            // (it is replayed with admin rights) or read the DB key.
            var sec = new DirectorySecurity();
            sec.SetSecurityDescriptorSddlForm("D:PAI(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)");
            new DirectoryInfo(DataDir).SetAccessControl(sec);
        }
        catch { /* best effort - never block start-up on ACL hardening */ }
    }
}
