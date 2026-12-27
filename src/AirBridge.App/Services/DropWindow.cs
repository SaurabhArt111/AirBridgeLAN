using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace AirBridge.App.Services;

/// <summary>
/// A small target that stays on top of other windows: drag files onto it from anywhere, then pick the device. Opened from the quick
/// panel or the tray menu. (Appearing by itself whenever something is dragged would need a system-wide mouse hook; AirBridge has none.)
/// </summary>
public sealed class DropWindow
{
    private const int WidthDip = 220, HeightDip = 128, MarginDip = 16;
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr h);

    private readonly Window _window = new();
    private readonly AppWindow _appWindow;
    private readonly TextBlock _text;
    private bool _placed, _disposed;

    public bool IsOpen { get; private set; }

    public DropWindow()
    {
        _text = new TextBlock { Text = "Drop files to send", HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var target = new Grid
        {
            AllowDrop = true, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Children =
            {
                new StackPanel
                {
                    Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Children = { new FontIcon { Glyph = "\uE896", FontSize = 24 }, _text },
                },
            },
        };
        target.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Send with AirBridge";
            _text.Text = "Let go to send";
        };
        target.DragLeave += (_, _) => _text.Text = "Drop files to send";
        target.Drop += OnDrop;

        _window.Title = "AirBridge LAN - drop files here";
        _window.Content = target;
        if (DesktopAcrylicController.IsSupported()) _window.SystemBackdrop = new DesktopAcrylicBackdrop();
        _appWindow = Win32.GetAppWindow(_window);
        Win32.SetIcon(_appWindow);
        if (_appWindow.Presenter is OverlappedPresenter p) { p.IsResizable = false; p.IsMaximizable = false; p.IsMinimizable = false; p.IsAlwaysOnTop = true; }
        _appWindow.Closing += (_, e) => { if (_disposed) return; e.Cancel = true; Hide(); };
        target.RequestedTheme = AppServices.Theme.Current;
        AppServices.Theme.ThemeChanged += t => target.RequestedTheme = t;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            _text.Text = "Drop files to send";
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            AppServices.Hub.SetPending(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList());
            if (AppServices.Hub.HasPending) App.Flyout!.Show();                    // choose the device there
        }
        finally { deferral.Complete(); }
    }

    public void Toggle() { if (IsOpen) Hide(); else Show(); }

    public void Show()
    {
        if (!_placed)
        {
            // Top centre of the main screen the first time; afterwards it stays where the person moved it.
            var area = DisplayArea.Primary.WorkArea;
            double scale = GetDpiForWindow(Win32.Hwnd(_window)) / 96.0;
            int w = (int)(WidthDip * scale), h = (int)(HeightDip * scale);
            _appWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (int)(MarginDip * scale), w, h));
            _placed = true;
        }
        IsOpen = true;
        _appWindow.Show();
    }

    public void Hide() { IsOpen = false; _appWindow.Hide(); }
    public void Dispose() { _disposed = true; _window.Close(); }
}
