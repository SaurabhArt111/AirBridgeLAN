using System.Runtime.InteropServices;

namespace AirBridge.App.Services;

/// <summary>
/// Notification-area icon through plain Win32 (WinUI 3 has none). A hidden window receives the clicks.
/// Must be created and used on the UI thread, whose message loop also serves the hidden window.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint WM_APP_TRAY = 0x8000 + 77, WM_CONTEXTMENU = 0x007B, WM_NULL = 0, WM_HOTKEY = 0x0312, WM_ENDSESSION = 0x0016;
    private const uint NIN_SELECT = 0x0400, NIN_KEYSELECT = 0x0401;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const string ClassName = "AirBridgeLAN.Tray";

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WNDCLASSEX c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint ex, string cls, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string s);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr inst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? n);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATA d);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr m, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr m, uint flags, int x, int y, IntPtr h, IntPtr p);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);

    private readonly WndProc _proc;               // keeps the delegate alive for as long as the window exists
    private readonly IntPtr _hwnd, _icon;
    private readonly uint _taskbarCreated;
    private string _tip = "AirBridge LAN";
    private bool _disposed;

    public event Action? LeftClick;
    public event Action? MenuRequested;
    public event Action? HotkeyPressed;
    /// <summary>Windows is signing out or shutting down. Runs before Windows ends the process.</summary>
    public event Action? SessionEnding;

    /// <summary>Ctrl+Alt+B from anywhere. False if another program already uses it.</summary>
    public bool SetHotkey(bool on)
    {
        UnregisterHotKey(_hwnd, 1);
        return !on || RegisterHotKey(_hwnd, 1, 0x4000 | 0x0002 | 0x0001 /* NOREPEAT | CONTROL | ALT */, 'B');
    }

    public TrayIcon(string iconPath)
    {
        _proc = OnMessage;
        var inst = GetModuleHandleW(null);
        var wc = new WNDCLASSEX { lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), hInstance = inst, lpszClassName = ClassName };
        wc.cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>();
        RegisterClassExW(ref wc);
        // A normal (never shown) window, not a message-only one: only top-level windows hear "TaskbarCreated".
        _hwnd = CreateWindowExW(0, ClassName, null, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);

        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        const uint IMAGE_ICON = 1, LR_LOADFROMFILE = 0x10;
        _icon = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON, GetSystemMetrics(49 /* SM_CXSMICON */), GetSystemMetrics(50), LR_LOADFROMFILE);
        Add();
    }

    private NOTIFYICONDATA Data(uint flags)
    {
        var d = new NOTIFYICONDATA
        {
            hWnd = _hwnd, uID = 1, uFlags = flags, uCallbackMessage = WM_APP_TRAY, hIcon = _icon,
            szTip = _tip.Length > 127 ? _tip[..127] : _tip, szInfo = "", szInfoTitle = "",
        };
        d.cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>();
        return d;
    }

    private void Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIconW(NIM_ADD, ref d);
        d.uVersion = 4;                                  // NOTIFYICON_VERSION_4: NIN_SELECT / WM_CONTEXTMENU, keyboard support
        Shell_NotifyIconW(NIM_SETVERSION, ref d);
    }

    public void SetTooltip(string text)
    {
        _tip = text;
        var d = Data(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIconW(NIM_MODIFY, ref d);
    }

    public void Notify(string title, string text)
    {
        var d = Data(NIF_INFO);
        d.szInfoTitle = title.Length > 63 ? title[..63] : title;
        d.szInfo = text.Length > 255 ? text[..254] + "…" : text;
        d.dwInfoFlags = 1;                               // NIIF_INFO
        Shell_NotifyIconW(NIM_MODIFY, ref d);
    }

    /// <summary>Shows a native menu at the mouse pointer. A null item is a separator; "&amp;&amp;" is a literal ampersand.</summary>
    public void ShowMenu(IReadOnlyList<(string text, Action run)?> items)
    {
        var menu = CreatePopupMenu();
        try
        {
            for (int i = 0; i < items.Count; i++)
                AppendMenuW(menu, items[i] == null ? 0x800u /* MF_SEPARATOR */ : 0u, (UIntPtr)(uint)(i + 1), items[i]?.text);
            GetCursorPos(out var p);
            SetForegroundWindow(_hwnd);                  // documented requirement, otherwise the menu does not close on click-away
            int id = TrackPopupMenuEx(menu, 0x0100 | 0x0080 | 0x0020 /* RETURNCMD | NONOTIFY | BOTTOMALIGN */, p.X, p.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            if (id > 0) items[id - 1]?.run();
        }
        finally { DestroyMenu(menu); }
    }

    private IntPtr OnMessage(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            if (msg == WM_APP_TRAY)
            {
                switch ((uint)(l.ToInt64() & 0xFFFF))
                {
                    case NIN_SELECT or NIN_KEYSELECT: LeftClick?.Invoke(); break;
                    case WM_CONTEXTMENU: MenuRequested?.Invoke(); break;
                }
                return IntPtr.Zero;
            }
            if (msg == WM_HOTKEY) { HotkeyPressed?.Invoke(); return IntPtr.Zero; }
            if (msg == WM_ENDSESSION && w != IntPtr.Zero) SessionEnding?.Invoke();
            if (msg == _taskbarCreated && msg != 0 && !_disposed) Add();          // Explorer restarted: put the icon back
        }
        catch { /* an exception must not cross the native boundary */ }
        return DefWindowProcW(h, msg, w, l);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var d = Data(0);
        Shell_NotifyIconW(NIM_DELETE, ref d);
        UnregisterHotKey(_hwnd, 1);
        DestroyWindow(_hwnd);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
    }
}
