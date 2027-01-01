using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.ShareTarget;
using Windows.Storage;

namespace AirBridge.App.Services;

/// <summary>
/// AirBridge in the Share window of Windows. Windows starts a second AirBridge.exe for it, with the identity of the small package that Setup
/// registers for the right-click menu. That process only passes on what was shared and ends; the ordinary AirBridge then shows the devices.
/// </summary>
internal static class ShareTarget
{
    /// <summary>Marks a line in the inbox that names a file in the outbox next to it, instead of a full path.</summary>
    public const string OutboxMark = "outbox|", TextExtension = ".say";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetCurrentPackageFullName(ref int length, IntPtr name);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);

    /// <summary>True: this process was started by the Share window and has done its work.</summary>
    public static bool TryHandle()
    {
        int length = 0;
        if (GetCurrentPackageFullName(ref length, IntPtr.Zero) == 15700 /* no package */) return false;
        // The shared data belongs to the other program and answers on its own thread; waiting for it must not block a window thread.
        return Task.Run(HandleAsync).GetAwaiter().GetResult();
    }

    private static async Task<bool> HandleAsync()
    {
        ShareOperation share;
        try
        {
            if (Windows.ApplicationModel.AppInstance.GetActivatedEventArgs() is not ShareTargetActivatedEventArgs e) return false;
            share = e.ShareOperation;
        }
        catch (Exception) { return false; }

        try
        {
            string name = Path.Combine(Program.ShellInbox, Guid.NewGuid().ToString());
            Directory.CreateDirectory(Program.ShellInbox);
            var data = share.Data;
            if (data.Contains(StandardDataFormats.StorageItems))
            {
                var lines = new List<string>();
                foreach (var item in await data.GetStorageItemsAsync()) lines.Add(await KeepAsync(item));
                Drop(name, ".txt", string.Join('\n', lines));
            }
            else if (data.Contains(StandardDataFormats.WebLink)) Drop(name, TextExtension, (await data.GetWebLinkAsync()).AbsoluteUri);
            else if (data.Contains(StandardDataFormats.Text)) Drop(name, TextExtension, await data.GetTextAsync());
            share.ReportCompleted();
        }
        catch (Exception ex)
        {
            try { share.ReportError("AirBridge could not take this: " + ex.Message); } catch (Exception) { }
            return true;
        }

        AllowSetForegroundWindow(uint.MaxValue);
        if (!IsRunning()) ShellActions.StartOutsidePackage(Environment.ProcessPath!);
        return true;
    }

    /// <summary>Pictures from Photos or the Snipping Tool often live in a private folder that is emptied when the Share window closes.</summary>
    private static async Task<string> KeepAsync(IStorageItem item)
    {
        string own = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (item is not StorageFile file || item.Path.Length > 0 && !item.Path.StartsWith(own, StringComparison.OrdinalIgnoreCase)) return item.Path;
        string folder = Path.Combine(AppPaths.OutboxDir, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        string name = Path.GetFileName(file.Name);
        await using (var from = await file.OpenStreamForReadAsync())
        await using (var to = File.Create(Path.Combine(folder, name))) await from.CopyToAsync(to);
        return OutboxMark + Path.GetFileName(folder) + "|" + name;
    }

    private static void Drop(string name, string extension, string content)
    {
        File.WriteAllText(name + ".tmp", content);
        File.Move(name + ".tmp", name + extension);          // never visible half-written
    }

    private static bool IsRunning()
    {
        try { if (!Mutex.TryOpenExisting(Program.InstanceName, out var m)) return false; m.Dispose(); return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>A line of the inbox as a path. Windows may keep this package's files in a private copy, so the outbox is looked up beside the inbox.</summary>
    public static string Resolve(string inbox, string line)
    {
        if (!line.StartsWith(OutboxMark, StringComparison.Ordinal)) return line;
        var parts = line.Split('|');
        return parts.Length == 3 ? Path.Combine(Path.GetDirectoryName(inbox)!, "outbox", Path.GetFileName(parts[1]), Path.GetFileName(parts[2])) : "";
    }
}
