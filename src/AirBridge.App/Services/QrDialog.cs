using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AirBridge.App.Services;

/// <summary>"Connect an iPhone": the QR code of the page this PC serves.</summary>
public static class QrDialog
{
    /// <param name="direct">Phone and PC are not in the same Wi-Fi: this PC opens a small one for the two.</param>
    public static async Task ShowAsync(bool direct = false)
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
        if (!AppServices.Page.IsOpen) { hub.Message = problem; App.MainWindow!.ShowFromTray("hub"); return; }
        direct |= problem.Length > 0;                                        // in no network at all: then only a link of our own helps
        if (direct && _link == null)
        {
            hub.Message = "Opening a direct Wi-Fi link…";
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                _link = await AppServices.Radio.OpenLinkAsync(limit.Token);
                hub.Message = "";
                AppServices.Page.Changed += CloseLinkWithPage;
            }
            catch (Exception ex)
            {
                hub.Message = $"No direct link: {(ex is OperationCanceledException or TimeoutException ? "Windows did not open it in time" : ex.Message)}. You can also turn on \"Mobile hotspot\" in the Windows settings and join the phone to it.";
                App.MainWindow!.ShowFromTray("hub");
                return;
            }
        }
        var link = direct ? _link : null;
        var page = AppServices.Page;
        var secondary = (Style)Application.Current.Resources["CaptionSecondaryStyle"];
        var caution = new TextBlock
        {
            Text = "You accept every transfer. The page stays on until Transfer Mode stops. It is not encrypted, because browsers cannot check a private address, so use your own Wi-Fi and not a public one.",
            TextWrapping = TextWrapping.Wrap, Style = secondary,
        };
        bool other = false;
        ContentDialog dialog = null!;
        var instead = new HyperlinkButton { Content = "Not in the same Wi-Fi? Use a direct link", Padding = new Thickness(0) };
        instead.Click += (_, _) => { other = true; dialog.Hide(); };
        dialog = link != null ? DirectDialog(link, page.AddressAt(link.Address), secondary) : new ContentDialog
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
                    instead, caution,
                },
            },
        };
        // Goes away by itself as soon as a phone has opened the page.
        var known = page.Peers.Select(p => p.DeviceId).ToHashSet();
        void OnChanged() => AppServices.Ui.Post(() =>
        {
            if (page.Peers.FirstOrDefault(p => !known.Contains(p.DeviceId)) is not { } phone) return;
            hub.Message = $"{phone.Name} is connected. Choose what to send, or send from the phone.";
            dialog.Hide();                                   // the question about the first files needs the place
        });
        page.Changed += OnChanged;
        try
        {
            var answer = await App.MainWindow!.ShowDialogAsync(dialog);
            if (other) { }
            else if (answer == ContentDialogResult.Secondary) await page.StopAsync();
            else if (fromPanel) App.Flyout.Show();
        }
        finally { page.Changed -= OnChanged; }
        if (other) await ShowAsync(direct: true);
    }

    private static DirectLink? _link;

    private static void CloseLinkWithPage()
    {
        if (AppServices.Page.IsOpen) return;
        AppServices.Page.Changed -= CloseLinkWithPage;
        _link?.Dispose(); _link = null;
    }

    /// <summary>Two codes: the first joins the phone to the small Wi-Fi of this PC, the second opens the page.</summary>
    private static ContentDialog DirectDialog(DirectLink link, string address, Style secondary)
    {
        StackPanel Step(string text, string code, string below) => new()
        {
            Spacing = 8, Width = 232,
            Children =
            {
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MinHeight = 40 }, Picture(code),
                new TextBlock { Text = below, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, Style = secondary },
            },
        };
        return new ContentDialog
        {
            Title = "Direct link, without a common Wi-Fi", PrimaryButtonText = "Done", SecondaryButtonText = "Close the link", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 14, MaxWidth = 490,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 24,
                        Children =
                        {
                            Step("1. Point the camera here and join the Wi-Fi.", $"WIFI:T:WPA;S:{link.Ssid};P:{link.Password};;", $"{link.Ssid}\nPassword: {link.Password}"),
                            Step("2. Then here, and tap the link.", address, address),
                        },
                    },
                    new TextBlock
                    {
                        Text = "The phone may say that this Wi-Fi has no internet: stay connected. You accept every transfer. The link closes when you turn the page off or stop Transfer Mode, and its password is new every time.",
                        TextWrapping = TextWrapping.Wrap, Style = secondary,
                    },
                },
            },
        };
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
