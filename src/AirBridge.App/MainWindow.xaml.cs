using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using AirBridge.App.Views;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;

namespace AirBridge.App;

public sealed partial class MainWindow : Window
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private bool _closeStarted, _closeAllowed;

    public ShellViewModel Shell => AppServices.Shell;

    public MainWindow()
    {
        InitializeComponent();
        Title = "AirBridge LAN";

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = CreateBackdrop();

        var appWindow = Win32.GetAppWindow(this);
        appWindow.Resize(new SizeInt32(1220, 800));
        appWindow.Closing += AppWindow_Closing;
        try { appWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AirBridge.ico")); } catch { /* icon is cosmetic */ }

        // System / Light / Dark from settings (System = follow Windows live).
        AppServices.Theme.Attach(this, RootGrid, ThemeService.Parse(AppServices.Settings.Current.Theme));

        // Drag & drop into an elevated window needs the UIPI message filter lifted (see UipiDragDropFix).
        Activated += OnFirstActivated;

        AppServices.Transfer.ApprovalHandler = ShowApprovalDialogAsync;
        AppServices.Hub.TransferStarted += () => NavigateTo("transfers");
        Nav.SelectedItem = Nav.MenuItems[0];
    }

    // ------------------------------------------------------------------------------------ look & feel

    private static SystemBackdrop? CreateBackdrop()
    {
        if (MicaController.IsSupported()) return new MicaBackdrop();
        if (DesktopAcrylicController.IsSupported()) return new DesktopAcrylicBackdrop();
        return null;     // Windows 10 without composition effects: plain themed background
    }

    private bool _activatedOnce;
    private void OnFirstActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState == WindowActivationState.Deactivated) return;      // also raised when the window is being hidden
        IsShown = true;
        if (_activatedOnce) return;
        _activatedOnce = true;
        UipiDragDropFix.Enable(Win32.Hwnd(this));
        // XAML child windows can appear a moment later; apply once more.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => UipiDragDropFix.Enable(Win32.Hwnd(this)));
    }

    // ------------------------------------------------------------------------------------ navigation

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        Type page = args.IsSettingsSelected
            ? typeof(SettingsPage)
            : (args.SelectedItemContainer?.Tag as string) switch
            {
                "transfers" => typeof(ActiveTransfersPage),
                "received" => typeof(ReceivedFilesPage),
                "audit" => typeof(AuditLogPage),
                _ => typeof(TransferHubPage),
            };
        if (ContentFrame.CurrentSourcePageType != page)
            ContentFrame.Navigate(page, null, new EntranceNavigationTransitionInfo());
    }

    public void NavigateTo(string tag)
    {
        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
        if (item != null) Nav.SelectedItem = item;
    }

    // ------------------------------------------------------------------------------------ hidden in the notification area

    /// <summary>On screen (possibly minimized), as opposed to hidden with only the tray icon left.</summary>
    public bool IsShown { get; private set; }

    public void ShowFromTray(string? page = null)
    {
        if (page != null) NavigateTo(page);
        IsShown = true;
        Win32.GetAppWindow(this).Show();
        Activate();
        Win32.BringToFront(this);
    }

    private void HideToTray()
    {
        IsShown = false;
        Win32.GetAppWindow(this).Hide();
    }

    /// <summary>Dialogs need a window that has been shown at least once.</summary>
    private async Task EnsureLoadedAsync()
    {
        if (RootGrid.IsLoaded) return;
        var loaded = new TaskCompletionSource();
        RoutedEventHandler onLoaded = (_, _) => loaded.TrySetResult();
        RootGrid.Loaded += onLoaded;
        if (RootGrid.IsLoaded) loaded.TrySetResult();
        await loaded.Task;
        RootGrid.Loaded -= onLoaded;
    }

    /// <summary>Really ends the app, whatever the X is set to do.</summary>
    public void Quit()
    {
        if (_closeStarted) return;
        _closeStarted = true;
        ShowFromTray();                             // shows "Restoring your network settings..."
        _ = CloseGracefullyAsync();
    }

    // ------------------------------------------------------------------------------------ closing: revert first

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeAllowed) return;                 // second pass, after the revert finished
        args.Cancel = true;
        if (_closeStarted) return;
        if (Program.StartedInTray || AppServices.Settings.Current.CloseToTray) { HideToTray(); return; }
        _closeStarted = true;
        _ = CloseGracefullyAsync();
    }

    private async Task CloseGracefullyAsync()
    {
        ShutdownOverlay.Visibility = Visibility.Visible;
        // Stops discovery + listener, removes firewall rules, restores IP/DNS/profile, flushes the audit log.
        await Task.Run(() => AppServices.Controller.ShutdownAsync());
        _closeAllowed = true;
        App.Tray?.Dispose();
        App.Flyout?.Dispose();
        Close();
        Application.Current.Exit();
    }

    // ------------------------------------------------------------------------------------ pairing / accept prompt

    /// <summary>Called by the transfer engine (thread-pool thread) when another PC wants to send us something.</summary>
    private Task<ApprovalResult> ShowApprovalDialogAsync(IncomingTransferRequest r) =>
        AppServices.Ui.RunAsync(async () =>
        {
            await _dialogGate.WaitAsync();              // ContentDialog: only one may be open at a time
            try
            {
                bool wasHidden = !IsShown;
                ShowFromTray();
                await EnsureLoadedAsync();

                var remember = new CheckBox { Content = "Remember this device (don't ask me again)", Margin = new Thickness(0, 12, 0, 0) };
                var dialog = new ContentDialog
                {
                    XamlRoot = Content.XamlRoot,
                    Title = $"{r.PeerName} wants to send you files",
                    PrimaryButtonText = "Accept",
                    CloseButtonText = "Decline",
                    DefaultButton = ContentDialogButton.Close,       // Enter must NOT accept by accident
                    Content = BuildApprovalContent(r, remember),
                    RequestedTheme = ((FrameworkElement)Content).RequestedTheme,
                };

                // If the sender gives up while the prompt is open, close it.
                void OnJob(TransferJob j) { if (j.IsFinished) DispatcherQueue.TryEnqueue(() => dialog.Hide()); }
                r.Job.Updated += OnJob;
                try
                {
                    var result = await dialog.ShowAsync();
                    if (wasHidden) { HideToTray(); if (result == ContentDialogResult.Primary) App.Flyout?.Show(); }   // progress in the small panel
                    return new ApprovalResult(result == ContentDialogResult.Primary, remember.IsChecked == true);
                }
                finally { r.Job.Updated -= OnJob; }
            }
            finally { _dialogGate.Release(); }
        });

    private static UIElement BuildApprovalContent(IncomingTransferRequest r, CheckBox remember)
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };

        panel.Children.Add(new TextBlock
        {
            Text = $"{r.FileCount:N0} item{(r.FileCount == 1 ? "" : "s")} · {Fmt.Bytes(r.TotalBytes)}",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        });
        panel.Children.Add(new TextBlock
        {
            Text = string.Join("\n", r.SampleNames) + (r.FileCount > r.SampleNames.Count ? $"\n… and {r.FileCount - r.SampleNames.Count:N0} more" : ""),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"From {r.PeerName} · {r.PeerAddress}" + (string.IsNullOrEmpty(r.PeerOs) ? "" : $" · {r.PeerOs}") +
                   (string.IsNullOrEmpty(r.PeerMac) ? "" : $" · {r.PeerMac}"),
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });

        // The 6-digit pairing code: both PCs derive it from both certificates, so a mismatch reveals a man-in-the-middle.
        var codeCard = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 8, 0, 0),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            Child = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "Confirmation code", HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.7 },
                    new TextBlock
                    {
                        Text = r.PairingCode, FontSize = 38, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"), HorizontalAlignment = HorizontalAlignment.Center,
                        IsTextSelectionEnabled = true,
                    },
                },
            },
        };
        panel.Children.Add(codeCard);
        panel.Children.Add(new TextBlock
        {
            Text = $"Accept only if {r.PeerName} shows the SAME code. Files are saved to your download folder.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Opacity = 0.7,
        });
        panel.Children.Add(remember);
        return panel;
    }
}
