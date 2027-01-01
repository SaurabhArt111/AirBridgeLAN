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
        Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated && !IsShown) { IsShown = true; PowerSaver.Update(); } };

        AppServices.Transfer.ApprovalHandler = r => r.Text is { } text ? ShowPhoneTextAsync(r, text) : ShowApprovalDialogAsync(r);
        AppServices.Transfer.TextReceived += (from, text) => _ = AppServices.Ui.RunAsync(() => ShowTextAsync(from, text, null));
        AppServices.Phones.PinHandler = (device, wrong) => AppServices.Ui.RunAsync(() =>
            AskAsync($"{device} asks for a PIN", wrong ? "That PIN was wrong. Look at the other device and try again." : "Enter the PIN that is set in LocalSend on that device.", "PIN", "Continue"));
        AppServices.Hub.TransferStarted += () => NavigateTo("transfers");
        if (!Program.StartedInTray) Nav.SelectedItem = Nav.MenuItems[0];         // started hidden: build the page when somebody wants to see it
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
        NavigateTo(page ?? (Nav.SelectedItem == null ? "hub" : ""));
        IsShown = true;
        PowerSaver.Update();
        Win32.GetAppWindow(this).Show();
        Activate();
        Win32.BringToFront(this);
    }

    private void HideToTray()
    {
        IsShown = false;
        Win32.GetAppWindow(this).Hide();
        PowerSaver.Update();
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
        if (Program.StartedInTray || AppServices.Settings.Current.CloseToTray)
        {
            HideToTray();
            if (!AppServices.Settings.Current.TrayHintShown)
            {
                AppServices.Settings.Current.TrayHintShown = true;
                AppServices.Settings.Save(raiseChanged: false);
                Notifications.Show("AirBridge keeps running", "Press Ctrl+Alt+B or click its icon next to the clock. To quit, right-click the icon.");
            }
            return;
        }
        _closeStarted = true;
        _ = CloseGracefullyAsync();
    }

    private async Task CloseGracefullyAsync()
    {
        ShutdownOverlay.Visibility = Visibility.Visible;
        // Stops discovery + listener, removes firewall rules, restores IP/DNS/profile, flushes the audit log.
        await Task.Run(() => AppServices.Controller.ShutdownAsync());
        try { await BluetoothSwitch.RestoreAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { /* done at the next start */ }
        _closeAllowed = true;
        App.DisposeWindows();
        Close();
        Application.Current.Exit();
    }

    // ------------------------------------------------------------------------------------ small dialogs

    /// <summary>One dialog at a time; brings the window up if it was hidden and hides it again afterwards.</summary>
    public async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, TransferJob? closeWith = null)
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
            var remember = new CheckBox { Content = $"Always accept from {r.PeerName}, without asking" };
            bool wasHidden = !IsShown;
            var dialog = new ContentDialog
            {
                Title = $"Receive files from {r.PeerName}?",
                PrimaryButtonText = "Accept", CloseButtonText = "Decline",
                DefaultButton = ContentDialogButton.None,        // Enter must NOT accept by accident
                PrimaryButtonStyle = (Style)Application.Current.Resources["AccentButtonStyle"],
                Content = BuildApprovalContent(r, remember),
            };
            // The dialog can appear while somebody is typing or clicking elsewhere: ignore what was not meant for it.
            var opened = DateTime.MaxValue;
            dialog.Opened += (_, _) => opened = DateTime.UtcNow;
            dialog.PrimaryButtonClick += (_, e) => e.Cancel = opened == DateTime.MaxValue || DateTime.UtcNow - opened < TimeSpan.FromMilliseconds(700);
            // Somebody working in another program sees the question as a notification as well, and can answer it right there.
            bool? answer = null;
            string id = r.Job?.Id.ToString("N") ?? "";
            dialog.Opened += (_, _) => { if (!Win32.IsInFront(this)) Notifications.Ask(r, id, yes => { answer = yes; dialog.Hide(); }); };
            bool accepted = await ShowDialogAsync(dialog, r.Job) == ContentDialogResult.Primary;
            Notifications.Answered(id);
            accepted = answer ?? accepted;
            // Show how it is going: in the small panel, or in the window if that is what the person is looking at.
            if (accepted) { if (wasHidden) App.Flyout.Show(); else NavigateTo("transfers"); }
            return new ApprovalResult(accepted, accepted && r.CanRemember && remember.IsChecked == true);
        });

    private static T Resource<T>(string key) => (T)Application.Current.Resources[key];

    private static Border Card(UIElement content) => new()
    {
        CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), BorderThickness = new Thickness(1),
        Background = Resource<Brush>("CardBackgroundFillColorSecondaryBrush"), BorderBrush = Resource<Brush>("CardStrokeColorDefaultBrush"), Child = content,
    };

    /// <summary>Glyph, name (cut with "…" if too long) and a text at the right edge.</summary>
    private static Grid Row(string glyph, string name, string right, string? below = null)
    {
        var grid = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
        var icon = new FontIcon { Glyph = glyph, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis } } };
        if (below != null) middle.Children.Add(new TextBlock { Text = below, Style = Resource<Style>("CaptionSecondaryStyle") });
        var end = new TextBlock { Text = right, Style = Resource<Style>("CaptionSecondaryStyle"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(middle, 1); Grid.SetColumn(end, 2);
        grid.Children.Add(icon); grid.Children.Add(middle); grid.Children.Add(end);
        return grid;
    }

    private static UIElement BuildApprovalContent(IncomingTransferRequest r, CheckBox remember)
    {
        const int MaxRows = 4;
        var panel = new StackPanel { Spacing = 12, MinWidth = 400, MaxWidth = 460 };

        // What was selected over there, not every file inside: "JARVIS, 19,053 files, 1.27 GB".
        var rows = new StackPanel { Spacing = 10 };
        foreach (var i in r.Items.Take(r.Items.Count == MaxRows + 1 ? MaxRows + 1 : MaxRows))
            rows.Children.Add(Row(i.IsFolder ? "\uE8B7" : "\uE8A5", i.Name, Fmt.Bytes(i.Bytes), i.IsFolder ? $"Folder, {i.Files:N0} file{(i.Files == 1 ? "" : "s")}" : null));
        if (r.Items.Count > MaxRows + 1) rows.Children.Add(new TextBlock { Text = $"and {r.Items.Count - MaxRows:N0} more", Style = Resource<Style>("CaptionSecondaryStyle") });
        if (r.Items.Count == 0) rows.Children.Add(new TextBlock { Text = string.Join("\n", r.SampleNames.DefaultIfEmpty("A text")), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(Card(rows));
        string kind = r.Kind switch { PeerKind.LocalSend => "LocalSend", PeerKind.QuickShare => "Quick Share", PeerKind.Browser => "page of this PC", _ => r.PeerOs.Split(" (")[0] };
        panel.Children.Add(new TextBlock
        {
            Text = $"{r.FileCount:N0} {(r.FileCount == 1 ? "item" : "items")}, {Fmt.Bytes(r.TotalBytes)} in total. {(r.PeerAddress == "Bluetooth" ? "Over Bluetooth" : "From " + r.PeerAddress)}{(kind.Length > 0 ? $", {kind}" : "")}.",
            Style = Resource<Style>("CaptionSecondaryStyle"), TextWrapping = TextWrapping.Wrap,
        });

        if (r.PairingCode.Length > 0)
        {
            // Both devices derive it from the encryption keys, so a different code reveals somebody in the middle.
            panel.Children.Add(Card(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = r.PairingCode, FontSize = 30, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                        CharacterSpacing = 80, HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    new TextBlock { Text = $"Accept only if {r.PeerName} shows the same code.", Style = Resource<Style>("CaptionSecondaryStyle"), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap },
                },
            }));
        }
        else
            panel.Children.Add(new TextBlock
            {
                Text = $"There is no code to compare here, and anybody in this network can call their device \"{r.PeerName}\". Accept only if you know who is sending right now.",
                TextWrapping = TextWrapping.Wrap, Style = Resource<Style>("CaptionSecondaryStyle"),
            });
        if (r.Job?.HasOldCode == true)
            panel.Children.Add(new TextBlock
            {
                Text = $"{r.PeerName} has an older AirBridge, whose code is easier to imitate. Install the current version there as well.",
                TextWrapping = TextWrapping.Wrap, Style = Resource<Style>("CaptionSecondaryStyle"),
            });
        if (r.CanRemember) panel.Children.Add(remember);         // only if the device proved its identity with a certificate
        return panel;
    }
}
