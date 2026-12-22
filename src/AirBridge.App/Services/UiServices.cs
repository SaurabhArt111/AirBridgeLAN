using System.Runtime.InteropServices;
using AirBridge.App.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace AirBridge.App.Services;

/// <summary>Lets view models (and Core callbacks on thread-pool threads) touch UI-bound state safely.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
    Task<T> RunAsync<T>(Func<Task<T>> func);
}

public sealed class DispatcherQueueUi : IUiDispatcher
{
    private readonly DispatcherQueue _queue;
    public DispatcherQueueUi(DispatcherQueue queue) => _queue = queue;

    public void Post(Action action)
    {
        if (_queue.HasThreadAccess) action();
        else _queue.TryEnqueue(() => action());
    }

    public Task<T> RunAsync<T>(Func<Task<T>> func)
    {
        if (_queue.HasThreadAccess) return func();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () =>
            {
                try { tcs.SetResult(await func()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }))
            tcs.SetException(new InvalidOperationException("UI thread is not available."));
        return tcs.Task;
    }
}

/// <summary>Number/time formatting used by every view (decimal units, like macOS / network gear).</summary>
public static class Fmt
{
    public static string Bytes(long b)
    {
        if (b < 1000) return $"{b} B";
        string[] u = { "KB", "MB", "GB", "TB" };
        double v = b; int i = -1;
        do { v /= 1000; i++; } while (v >= 1000 && i < u.Length - 1);
        return $"{v:0.##} {u[i]}";
    }

    public static string Rate(double bytesPerSec) =>
        bytesPerSec < 1000 ? "0 MB/s" : bytesPerSec >= 1e9 ? $"{bytesPerSec / 1e9:0.00} GB/s" : $"{bytesPerSec / 1e6:0.0} MB/s";

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
}

/// <summary>Static helpers for x:Bind function bindings (WinUI 3 has no implicit bool→Visibility conversion we rely on).</summary>
public static class Fn
{
    public static Visibility Vis(bool v) => v ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility VisNot(bool v) => v ? Visibility.Collapsed : Visibility.Visible;
    /// <summary>Visible when the first condition holds and the second does not.</summary>
    public static Visibility VisOnlyFirst(bool a, bool b) => Vis(a && !b);
    public static Visibility VisText(string? s) => string.IsNullOrEmpty(s) ? Visibility.Collapsed : Visibility.Visible;
    public static bool Not(bool v) => !v;
    public static bool HasText(string? s) => !string.IsNullOrEmpty(s);

    /// <summary>SHA-256 badge → colour kind of the shared StatusPill.</summary>
    public static StatusKind HashKind(HashBadge b) => b switch
    {
        HashBadge.Verified => StatusKind.Protected,
        HashBadge.Failed => StatusKind.Error,
        _ => StatusKind.Busy,
    };

    public static Visibility VisHash(HashBadge b) => b == HashBadge.None ? Visibility.Collapsed : Visibility.Visible;

    private static readonly SolidColorBrush Green = new(ColorHelper.FromArgb(255, 46, 160, 67));
    private static readonly SolidColorBrush Amber = new(ColorHelper.FromArgb(255, 217, 119, 6));
    private static readonly SolidColorBrush Red = new(ColorHelper.FromArgb(255, 229, 72, 77));

    /// <summary>Small timeline status dot (no text on it, so one fixed colour works in both themes).</summary>
    public static Brush LevelBrush(Level l) => l switch { Level.Error => Red, Level.Warning => Amber, _ => Green };
}

/// <summary>Raw Win32 helpers.</summary>
public static class Win32
{
    public static IntPtr Hwnd(Window w) => WindowNative.GetWindowHandle(w);

    public static AppWindow GetAppWindow(Window w) =>
        AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(Hwnd(w)));

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static void BringToFront(Window w)
    {
        var h = Hwnd(w);
        ShowWindow(h, 9 /* SW_RESTORE */);
        SetForegroundWindow(h);
    }
}

/// <summary>
/// An elevated process normally cannot receive drag-and-drop from a non-elevated Explorer (UIPI blocks the messages).
/// Explicitly allowing the three drag-and-drop messages on our window (and its XAML child windows) lifts that for these
/// messages only. If your Windows build still refuses, use the Browse buttons - they always work.
/// </summary>
public static class UipiDragDropFix
{
    private const uint MSGFLT_ALLOW = 1;
    private static readonly uint[] Messages = { 0x0233 /* WM_DROPFILES */, 0x004A /* WM_COPYDATA */, 0x0049 /* WM_COPYGLOBALDATA */ };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr pChangeFilterStruct);

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

    public static void Enable(IntPtr topLevel)
    {
        try
        {
            Apply(topLevel);
            EnumChildWindows(topLevel, (h, _) => { Apply(h); return true; }, IntPtr.Zero);
        }
        catch { /* purely best effort */ }
    }

    private static void Apply(IntPtr hwnd)
    {
        foreach (var m in Messages) ChangeWindowMessageFilterEx(hwnd, m, MSGFLT_ALLOW, IntPtr.Zero);
    }
}

/// <summary>
/// Classic Win32 common dialogs called directly (comdlg32 / shell32). They work in an elevated process, where the WinRT
/// pickers do not, and they need no WinForms/WPF dependency.
/// </summary>
public static class NativeDialogs
{
    private const int MaxChars = 32768;                   // file-name buffer, in characters

    private const int OFN_OVERWRITEPROMPT = 0x00000002;
    private const int OFN_NOCHANGEDIR     = 0x00000008;
    private const int OFN_PATHMUSTEXIST   = 0x00000800;
    private const int OFN_FILEMUSTEXIST   = 0x00001000;
    private const int OFN_ALLOWMULTISELECT = 0x00000200;
    private const int OFN_EXPLORER        = 0x00080000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAME
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string? lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", EntryPoint = "GetOpenFileNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileName(ref OPENFILENAME ofn);

    [DllImport("comdlg32.dll", EntryPoint = "GetSaveFileNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetSaveFileName(ref OPENFILENAME ofn);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BROWSEINFO
    {
        public IntPtr hwndOwner;
        public IntPtr pidlRoot;
        public IntPtr pszDisplayName;
        public string? lpszTitle;
        public uint ulFlags;
        public IntPtr lpfn;
        public IntPtr lParam;
        public int iImage;
    }

    [DllImport("shell32.dll", EntryPoint = "SHBrowseForFolderW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHBrowseForFolder(ref BROWSEINFO bi);

    [DllImport("shell32.dll", EntryPoint = "SHGetPathFromIDListW", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDList(IntPtr pidl, IntPtr pszPath);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    private static IntPtr AllocBuffer(int chars, string? initial = null)
    {
        int bytes = chars * 2;
        IntPtr p = Marshal.AllocHGlobal(bytes);
        Marshal.Copy(new byte[bytes], 0, p, bytes);                       // zero it
        if (!string.IsNullOrEmpty(initial))
        {
            var text = initial.Length >= chars ? initial[..(chars - 1)] : initial;
            Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
        }
        return p;
    }

    private static string Filter(string display) => display.Replace('|', '\0') + "\0";   // marshaller adds the final NUL

    public static string[] PickFiles(IntPtr hwnd)
    {
        IntPtr buf = AllocBuffer(MaxChars);
        try
        {
            var ofn = new OPENFILENAME
            {
                hwndOwner = hwnd,
                lpstrFilter = Filter("All files (*.*)|*.*"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = MaxChars,
                lpstrTitle = "Choose files to send",
                Flags = OFN_EXPLORER | OFN_ALLOWMULTISELECT | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR,
            };
            ofn.lStructSize = Marshal.SizeOf<OPENFILENAME>();
            if (!GetOpenFileName(ref ofn)) return Array.Empty<string>();

            // Result: "C:\dir\0a.txt\0b.txt\0\0"  (several files)  or  "C:\dir\a.txt\0\0"  (one file)
            var parts = new List<string>();
            int pos = 0;
            while (pos < MaxChars)
            {
                string part = Marshal.PtrToStringUni(buf + pos * 2) ?? "";
                if (part.Length == 0) break;
                parts.Add(part);
                pos += part.Length + 1;
            }
            if (parts.Count == 0) return Array.Empty<string>();
            if (parts.Count == 1) return new[] { parts[0] };
            return parts.Skip(1).Select(f => Path.Combine(parts[0], f)).ToArray();
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static string? SaveFile(IntPtr hwnd, string suggestedName, string filter)
    {
        IntPtr buf = AllocBuffer(1024, suggestedName);
        try
        {
            var ofn = new OPENFILENAME
            {
                hwndOwner = hwnd,
                lpstrFilter = Filter(filter),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = 1024,
                lpstrDefExt = Path.GetExtension(suggestedName).TrimStart('.'),
                Flags = OFN_EXPLORER | OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR,
            };
            ofn.lStructSize = Marshal.SizeOf<OPENFILENAME>();
            return GetSaveFileName(ref ofn) ? Marshal.PtrToStringUni(buf) : null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static string? PickFolder(IntPtr hwnd, string title)
    {
        const uint BIF_RETURNONLYFSDIRS = 0x0001, BIF_EDITBOX = 0x0010, BIF_NEWDIALOGSTYLE = 0x0040;
        IntPtr display = AllocBuffer(260);
        IntPtr path = AllocBuffer(260);
        IntPtr pidl = IntPtr.Zero;
        try
        {
            var bi = new BROWSEINFO
            {
                hwndOwner = hwnd,
                pszDisplayName = display,
                lpszTitle = title,
                ulFlags = BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE | BIF_EDITBOX,
            };
            pidl = SHBrowseForFolder(ref bi);
            if (pidl == IntPtr.Zero) return null;
            return SHGetPathFromIDList(pidl, path) ? Marshal.PtrToStringUni(path) : null;
        }
        finally
        {
            if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
            Marshal.FreeHGlobal(display);
            Marshal.FreeHGlobal(path);
        }
    }
}
