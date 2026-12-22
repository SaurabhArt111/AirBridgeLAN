using System.Diagnostics;

namespace AirBridge.App.Services;

/// <summary>Right-click menu and start with Windows: runs AirBridge-Integration.ps1, the same script Setup.exe uses.</summary>
public static class WindowsIntegration
{
    public sealed record Result(string Menu, bool AutoStart, string Message);

    private static string Script => Path.Combine(AppContext.BaseDirectory, "AirBridge-Integration.ps1");

    /// <summary>False when started from Visual Studio: the script and the menu DLL are added by Publish-AirBridge.bat.</summary>
    public static bool IsAvailable => File.Exists(Script);

    public static async Task<Result> RunAsync(string action)
    {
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
        return new Result(Value("menu"), Value("autostart") == "on", message);
    }
}
