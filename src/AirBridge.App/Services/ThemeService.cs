using Microsoft.UI;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace AirBridge.App.Services;

/// <summary>
/// System / Light / Dark switching.
///   ElementTheme.Default  → follows Windows live (WinUI raises ActualThemeChanged when the user flips the OS setting)
///   ElementTheme.Light / Dark → forced for the whole window
/// The theme is applied on the window's root element so every control, flyout-less dialog and the caption buttons follow it.
/// </summary>
public sealed class ThemeService
{
    private Window? _window;
    private FrameworkElement? _root;

    public ElementTheme Current { get; private set; } = ElementTheme.Default;
    public event Action<ElementTheme>? ThemeChanged;

    public static ElementTheme Parse(string? s) => s switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    public static string Serialize(ElementTheme t) => t switch
    {
        ElementTheme.Light => "Light",
        ElementTheme.Dark => "Dark",
        _ => "Default",
    };

    /// <summary>Call once, after the window content exists.</summary>
    public void Attach(Window window, FrameworkElement root, ElementTheme initial)
    {
        _window = window;
        _root = root;
        _root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();   // also fires when Windows switches in System mode
        Apply(initial);
    }

    public void Apply(ElementTheme theme)
    {
        Current = theme;
        if (_root != null) _root.RequestedTheme = theme;
        UpdateCaptionButtons();
        ThemeChanged?.Invoke(theme);
    }

    private void UpdateCaptionButtons()
    {
        if (_window == null || _root == null) return;
        try
        {
            var tb = Win32.GetAppWindow(_window).TitleBar;
            bool dark = _root.ActualTheme == ElementTheme.Dark;
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
            tb.ButtonInactiveForegroundColor = dark ? Color.FromArgb(255, 150, 150, 150) : Color.FromArgb(255, 120, 120, 120);
            tb.ButtonHoverBackgroundColor = dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(25, 0, 0, 0);
            tb.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
        }
        catch { /* title bar customisation is cosmetic */ }
    }
}
