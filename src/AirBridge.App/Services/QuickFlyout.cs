using System.Runtime.InteropServices;
using AirBridge.App.Controls;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace AirBridge.App.Services;

/// <summary>
/// The small panel above the clock, in the style of Windows' own Quick Settings. Opened from the tray icon and by
/// "Send with AirBridge". (Windows offers no way to add tiles to the real Quick Settings panel, so this is a look-alike of our own.)
/// </summary>
public sealed class QuickFlyout
{
    private const int WidthDip = 360, MarginDip = 12, MinHeightDip = 200;

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PointInt32 p);

    private readonly Window _window = new();
    private readonly QuickPanel _panel = new();
    private readonly AppWindow _appWindow;
    private readonly IntPtr _hwnd;
    private PointInt32 _anchor;
    private DateTime _hiddenAt;
    private int _hold;

    public bool IsOpen { get; private set; }
    public IntPtr Hwnd => _hwnd;

    public QuickFlyout()
    {
        _window.Title = "AirBridge LAN - quick panel";
        _window.Content = _panel;
        if (DesktopAcrylicController.IsSupported()) _window.SystemBackdrop = new DesktopAcrylicBackdrop();
        _hwnd = Win32.Hwnd(_window);
        _appWindow = Win32.GetAppWindow(_window);

        if (_appWindow.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false; p.IsMaximizable = false; p.IsMinimizable = false; p.IsAlwaysOnTop = true;
            p.SetBorderAndTitleBar(true, false);
        }
        Win32.SetIcon(_appWindow);
        try { _appWindow.IsShownInSwitchers = false; } catch { /* cosmetic */ }
        int round = 2;
        DwmSetWindowAttribute(_hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));     // ignored on Windows 10

        _appWindow.Closing += (_, e) => { e.Cancel = !_disposed; if (!_disposed) Hide(); };                // Alt+F4 only hides it
        _window.Activated += (_, e) =>
        {
            // Click elsewhere closes it - but not while files are waiting for a PC, or while a file dialog of ours is open.
            if (e.WindowActivationState == WindowActivationState.Deactivated && _hold == 0 && !AppServices.Hub.HasPending) Hide();
        };
        _panel.ContentHeightChanged += () => { if (IsOpen) Place(); };
        _panel.CloseRequested += Hide;
        _panel.RequestedTheme = AppServices.Theme.Current;
        AppServices.Theme.ThemeChanged += t => _panel.RequestedTheme = t;
    }

    private bool _disposed;
    public void Dispose() { _disposed = true; _window.Close(); }

    public void Toggle()
    {
        // Clicking the tray icon first deactivates (= hides) the open panel; do not open it again with the same click.
        if (IsOpen) Hide();
        else if (DateTime.UtcNow - _hiddenAt > TimeSpan.FromMilliseconds(350)) Show();
    }

    public void Show()
    {
        GetCursorPos(out _anchor);                       // the monitor the person is working on
        if (!AppServices.Shell.IsActive) AppServices.Shell.RefreshAdapters();
        IsOpen = true;
        PowerSaver.Update();
        Place();
        _appWindow.Show();
        _window.Activate();
        Win32.BringToFront(_window);
    }

    public void Hide()
    {
        if (!IsOpen) return;
        IsOpen = false; _hiddenAt = DateTime.UtcNow;
        _appWindow.Hide();
        PowerSaver.Update();
    }

    /// <summary>Runs a modal native dialog without the panel closing underneath it.</summary>
    public T Hold<T>(Func<T> dialog)
    {
        _hold++;
        try { return dialog(); }
        finally { _hold--; }
    }

    private void Place()
    {
        var area = DisplayArea.GetFromPoint(_anchor, DisplayAreaFallback.Nearest).WorkArea;
        double scale = GetDpiForWindow(_hwnd) / 96.0;
        int margin = (int)(MarginDip * scale), w = (int)(WidthDip * scale);
        // The window is a little larger than what it shows (invisible border): without this the last line is cut off.
        int frameW = Math.Max(0, _appWindow.Size.Width - _appWindow.ClientSize.Width), frameH = Math.Max(0, _appWindow.Size.Height - _appWindow.ClientSize.Height);
        w += frameW;
        int h = (int)Math.Ceiling(Math.Max(MinHeightDip, _panel.ContentHeight) * scale) + frameH + 1;
        h = Math.Min(h, area.Height - 2 * margin);
        _appWindow.MoveAndResize(new RectInt32(area.X + area.Width - w - margin, area.Y + area.Height - h - margin, w, h));
    }
}
