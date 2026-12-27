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
        Win32.SetIcon(appWindow);

        // System / Light / Dark from settings (System = follow Windows live).
        AppServices.Theme.Attach(this, RootGrid, ThemeService.Parse(AppServices.Settings.Current.Theme));

        // Also raised when the window is being hidden.
        Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated) IsShown = true; };

        AppServices.Transfer.ApprovalHandler = r => r.Text is { } text ? ShowPhoneTextAsync(r, text) : ShowApprovalDialogAsync(r);
        AppServices.Transfer.TextReceived += (from, text) => _ = AppServices.Ui.RunAsync(() => ShowTextAsync(from, text, null));
        AppServices.Phones.PinHandler = (device, wrong) => AppServices.Ui.RunAsync(() =>
            AskAsync($"{device} asks for a PIN", wrong ? "That PIN was wrong. Look at the other device and try again." : "Enter the PIN that is set in LocalSend on that device.", "PIN", "Continue"));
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

    private async void Paste_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox) return;      // an ordinary paste into a text field
        args.Handled = true;
        string problem = await ClipboardService.PasteAsync();
        if (problem.Length > 0) AppServices.Hub.Message = problem;
        NavigateTo("hub");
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
        if (tag == "settings") { Nav.SelectedItem = Nav.SettingsItem; return; }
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
        App.Drop?.Dispose();
        Close();
        Application.Current.Exit();
    }

    // ------------------------------------------------------------------------------------ small dialogs

    /// <summary>One dialog at a time; brings the window up if it was hidden and hides it again afterwards.</summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, TransferJob? closeWith = null)
    {
        await _dialogGate.WaitAsync();
        try
        {
            bool wasHidden = !IsShown;
            ShowFromTray();
            await EnsureLoadedAsync();
            dialog.XamlRoot = Content.XamlRoot;
            dialog.RequestedTheme = ((FrameworkElement)Content).RequestedTheme;
            // If the sender gives up while the prompt is open, close it.
            void OnJob(TransferJob j) { if (j.IsFinished) DispatcherQueue.TryEnqueue(() => dialog.Hide()); }
            if (closeWith is { IsFinished: true }) return ContentDialogResult.None;
            if (closeWith != null) closeWith.Updated += OnJob;
            try { return await dialog.ShowAsync(); }
            finally
            {
                if (closeWith != null) closeWith.Updated -= OnJob;
                if (wasHidden) HideToTray();
            }
        }
        finally { _dialogGate.Release(); }
    }

    /// <summary>Asks for one line of text; null when cancelled.</summary>
    public async Task<string?> AskAsync(string title, string explanation, string placeholder, string button)
    {
        var box = new TextBox { PlaceholderText = placeholder };
        var dialog = new ContentDialog
        {
            Title = title, PrimaryButtonText = button, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, MinWidth = 340, Children = { new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap }, box } },
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary ? box.Text.Trim() : null;
    }

    /// <summary>Shows a received text or link.</summary>
    private async Task<bool> ShowTextAsync(string from, string text, TransferJob? job)
    {
        bool isLink = ShellActions.IsWebLink(text, out var link);
        var dialog = new ContentDialog
        {
            Title = $"{from} sent you {(isLink ? "a link" : "a text")}", PrimaryButtonText = "Copy", CloseButtonText = "Close", DefaultButton = ContentDialogButton.Primary,
            Content = new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinWidth = 380, MaxHeight = 320 },
        };
        if (isLink) dialog.SecondaryButtonText = $"Open {(link.Host.Length > 28 ? "link" : link.Host)}";
        var result = await ShowDialogAsync(dialog, job);
        if (result == ContentDialogResult.Primary) ClipboardService.Copy(text);
        if (result == ContentDialogResult.Secondary) ShellActions.OpenLink(link);
        return true;
    }

    private Task<ApprovalResult> ShowPhoneTextAsync(IncomingTransferRequest r, string text) =>
        AppServices.Ui.RunAsync(async () => { await ShowTextAsync(r.PeerName, text, r.Job); return new ApprovalResult(true); });

    // ------------------------------------------------------------------------------------ pairing / accept prompt

    /// <summary>Called by the transfer engine (thread-pool thread) when another device wants to send us something.</summary>
    private Task<ApprovalResult> ShowApprovalDialogAsync(IncomingTransferRequest r) =>
        AppServices.Ui.RunAsync(async () =>
        {
            var remember = new CheckBox { Content = "Remember this device (don't ask me again)", Margin = new Thickness(0, 12, 0, 0) };
            bool wasHidden = !IsShown;
            var dialog = new ContentDialog
            {
                Title = $"{r.PeerName} wants to send you files",
                PrimaryButtonText = "Accept",
                CloseButtonText = "Decline",
                DefaultButton = ContentDialogButton.Close,       // Enter must NOT accept by accident
                Content = BuildApprovalContent(r, remember),
            };
            bool accepted = await ShowDialogAsync(dialog, r.Job) == ContentDialogResult.Primary;
            if (accepted && wasHidden) App.Flyout?.Show();       // progress in the small panel
            return new ApprovalResult(accepted, accepted && r.CanRemember && remember.IsChecked == true);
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

        if (r.Kind == PeerKind.LocalSend)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"Accept only if you know who is sending right now: LocalSend shows no confirmation code, and anybody on this network can call their device \"{r.PeerName}\"." +
                       (AppServices.Settings.Current.MarkReceived ? " Windows checks received programs before they start." : ""),
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Opacity = 0.8,
            });
            if (r.CanRemember) panel.Children.Add(remember);     // only if the device proved its identity with a certificate
            return panel;
        }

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
