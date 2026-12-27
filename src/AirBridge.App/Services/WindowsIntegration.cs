using System.Diagnostics;
using Microsoft.Win32;

namespace AirBridge.App.Services;

/// <summary>
/// Right-click menu (for everybody on this PC, needs admin rights: done by the elevated helper with AirBridge-Integration.ps1, the same
/// script Setup.exe uses) and start with Windows (for this person only, no admin rights).
/// </summary>
public static class WindowsIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "AirBridge LAN";

    private static string Script => Path.Combine(AppContext.BaseDirectory, "AirBridge-Integration.ps1");

    /// <summary>False when started from Visual Studio: the script and the menu DLL are added by Publish-AirBridge.bat.</summary>
    public static bool IsAvailable => File.Exists(Script);

    public static bool StartWithWindows
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) is string { Length: > 0 }; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" {Program.TrayArg}");
            else k.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }

    /// <summary>"modern" (new Windows 11 menu), "classic" or "none".</summary>
    public static async Task<string> GetMenuAsync() => (await RunScriptAsync("Status")).Menu;

    /// <summary>Runs in the elevated helper. The two possible actions are fixed here; nothing of them comes from the app.</summary>
    public static async Task<string> ChangeMenuAsAdminAsync(bool add) => (await RunScriptAsync(add ? "InstallMenu" : "RemoveMenu")).Message;

    private static async Task<(string Menu, string Message)> RunScriptAsync(string action)
    {
        if (!IsAvailable) return ("none", "");
        string ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(ps) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Script, "-Action", action }) info.ArgumentList.Add(a);

        using var p = Process.Start(info) ?? throw new InvalidOperationException("PowerShell did not start.");
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        var lines = (await output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        string Value(string key) => lines.LastOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";
        string message = Value("error");
        if (message.Length == 0) message = Value("note");
        if (message.Length == 0 && p.ExitCode != 0) message = (await errors).Trim();
        return (Value("menu"), message);
    }
}
