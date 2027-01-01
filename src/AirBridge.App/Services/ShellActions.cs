using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AirBridge.App.Services;

/// <summary>Opening, revealing and deleting received files.</summary>
public static class ShellActions
{
    /// <summary>
    /// Opens a file or folder the way a double-click in Explorer does, so SmartScreen checks programs that came from another PC. Going
    /// through explorer.exe also drops admin rights, in case somebody started AirBridge itself as administrator.
    /// </summary>
    public static void OpenAsUser(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) Explorer($"\"{path}\"");
    }

    public static void Reveal(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) Explorer($"/select,\"{path}\"");
    }

    /// <summary>The folder a transfer went to, with its first item selected.</summary>
    public static void ShowReceived(TransferJob? job)
    {
        string root = AppServices.Settings.Current.DownloadFolder;
        string first = job?.Files.FirstOrDefault()?.Path.Split('/')[0] ?? "";
        string path = Path.Combine(root, first);
        if (first.Length > 0 && ReceivedFolder.IsInside(root, path) && (File.Exists(path) || Directory.Exists(path))) Reveal(path); else OpenAsUser(root);
    }

    /// <summary>Web links only: a received text must not be able to start anything else.</summary>
    public static bool IsWebLink(string text, out Uri link) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out link!) && (link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp);

    public static void OpenLink(Uri link)
    {
        if (link.Scheme != Uri.UriSchemeHttps && link.Scheme != Uri.UriSchemeHttp) return;
        try { using var p = Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Started by Explorer, a program does not inherit the package identity of this process.</summary>
    public static void StartOutsidePackage(string exe) => Explorer($"\"{exe}\"");

    private static void Explorer(string arguments)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        try { using var p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false }); }
        catch (System.ComponentModel.Win32Exception) { /* Explorer is blocked by policy: nothing sensible to do */ }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    /// <summary>Moves items to the Recycle Bin. Windows shows its own confirmation, and warns if something is too big for the bin.</summary>
    public static bool Recycle(IntPtr owner, IEnumerable<string> paths)
    {
        string from = string.Concat(paths.Select(p => p + "\0"));
        if (from.Length == 0) return false;
        var op = new SHFILEOPSTRUCT { hwnd = owner, wFunc = 3 /* FO_DELETE */, pFrom = from + "\0", fFlags = 0x0040 | 0x4000 /* ALLOWUNDO | WANTNUKEWARNING */ };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }
}
