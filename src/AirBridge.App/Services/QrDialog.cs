using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AirBridge.App.Services;

/// <summary>"Connect an iPhone": the QR code of the page this PC serves.</summary>
public static class QrDialog
{
    public static async Task ShowAsync()
    {
        var hub = AppServices.Hub;
        bool fromPanel = !App.MainWindow!.IsShown;
        if (!AppServices.Shell.IsActive)
        {
            if (!AppServices.Shell.ActivateCommand.CanExecute(null)) { App.MainWindow!.ShowFromTray("hub"); return; }
            await AppServices.Shell.StartAsync();
            if (!AppServices.Shell.IsActive) { App.MainWindow!.ShowFromTray("hub"); return; }                // the reason is shown there
        }
        string problem = hub.OpenPage();
        if (problem.Length > 0) { hub.Message = problem; App.MainWindow!.ShowFromTray("hub"); return; }

        var page = AppServices.Page;
        var secondary = (Style)Application.Current.Resources["CaptionSecondaryStyle"];
        var dialog = new ContentDialog
        {
            Title = "Connect an iPhone or any phone", PrimaryButtonText = "Done", SecondaryButtonText = "Turn the page off", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 14, MinWidth = 380,
                Children =
                {
                    new TextBlock { Text = "1. Join the phone to the same Wi-Fi as this PC.\n2. Point its camera at the code and tap the link.\n3. Choose photos or files there. Nothing has to be installed.", TextWrapping = TextWrapping.Wrap },
                    Picture(page.Address),
                    new TextBlock { Text = page.Address, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Style = secondary },
                    new TextBlock
                    {
                        Text = "You accept every transfer. The page stays on until Transfer Mode stops. It is not encrypted, because browsers cannot check a private address, so use your own Wi-Fi and not a public one.",
                        TextWrapping = TextWrapping.Wrap, Style = secondary,
                    },
                },
            },
        };
        // Goes away by itself as soon as a phone has opened the page.
        var known = page.Peers.Select(p => p.DeviceId).ToHashSet();
        void OnChanged() => AppServices.Ui.Post(() =>
        {
            if (page.Peers.FirstOrDefault(p => !known.Contains(p.DeviceId)) is not { } phone) return;
            hub.Message = $"{phone.Name} is connected. Choose what to send, or send from the phone.";
            dialog.Hide();
        });
        page.Changed += OnChanged;
        try { if (await App.MainWindow!.ShowDialogAsync(dialog) == ContentDialogResult.Secondary) await page.StopAsync(); else if (fromPanel) App.Flyout.Show(); }
        finally { page.Changed -= OnChanged; }
    }

    /// <summary>Always black on white, with the empty border that scanners need, also in dark mode.</summary>
    private static UIElement Picture(string text)
    {
        var code = QrCode.Encode(text);
        int n = code.GetLength(0), quiet = 4;
        const double size = 232;
        double m = size / (n + 2 * quiet);
        var shapes = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
            {
                if (!code[r, c]) continue;
                int start = c;
                while (c + 1 < n && code[r, c + 1]) c++;
                shapes.Children.Add(new RectangleGeometry { Rect = new Rect((start + quiet) * m, (r + quiet) * m, (c - start + 1) * m + 0.1, m + 0.1) });
            }
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            Child = new Microsoft.UI.Xaml.Shapes.Path { Data = shapes, Fill = new SolidColorBrush(Microsoft.UI.Colors.Black) },
        };
    }
}
