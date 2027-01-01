using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace AirBridge.App.Views;

public sealed partial class TransferHubPage : Page
{
    public TransferHubViewModel ViewModel => AppServices.Hub;
    public ActiveTransfersViewModel Transfers => AppServices.Transfers;

    public TransferHubPage()
    {
        InitializeComponent();
        Radar.EmptySeatClicked += Radar_EmptySeatClicked;
        Loaded += (_, _) => AppServices.Shell.RefreshAdapters();
        AppServices.Shell.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellViewModel.IsWatched)) Radar.IsPaused = !AppServices.Shell.IsWatched; };
    }

    private static IntPtr Hwnd => Win32.Hwnd(App.MainWindow!);

    // ------------------------------------------------------------------------------------ drag & drop

    private static async Task<List<string>> ReadPathsAsync(DataPackageView view)
    {
        var paths = new List<string>();
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            var items = await view.GetStorageItemsAsync();
            paths.AddRange(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)));
        }
        return paths;
    }

    private static void AcceptFiles(DragEventArgs e, string caption)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = caption;
        e.DragUIOverride.IsGlyphVisible = true;
    }

    // Drop-target highlight: remember the original brush, swap in the accent brush, restore on leave/drop.
    private readonly Dictionary<Border, (Microsoft.UI.Xaml.Media.Brush? brush, Thickness thickness)> _saved = new();

    private void Highlight(Border b)
    {
        if (!_saved.ContainsKey(b)) _saved[b] = (b.BorderBrush, b.BorderThickness);
        b.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        b.BorderThickness = new Thickness(2);
    }

    private void Unhighlight(Border b)
    {
        if (!_saved.Remove(b, out var orig)) return;
        b.BorderBrush = orig.brush;
        b.BorderThickness = orig.thickness;
    }

    // Whole zone
    private void Zone_DragOver(object sender, DragEventArgs e)
    {
        AcceptFiles(e, "Send with AirBridge");
        Highlight(DropZone);
    }

    private void Zone_DragLeave(object sender, DragEventArgs e) => Unhighlight(DropZone);

    private async void Zone_Drop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            Unhighlight(DropZone);
            var paths = await ReadPathsAsync(e.DataView);
            if (paths.Count > 0) ViewModel.SetPending(paths);
        }
        finally { deferral.Complete(); }
    }

    // ------------------------------------------------------------------------------------ browse buttons

    private void BrowseFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = NativeDialogs.PickFiles(Hwnd);
        if (files.Length > 0) ViewModel.SetPending(files);
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = NativeDialogs.PickFolder(Hwnd, "Choose a folder to send");
        if (folder != null) ViewModel.SetPending(new[] { folder });
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        string problem = await ClipboardService.PasteAsync();
        if (problem.Length > 0) ViewModel.Message = problem;
    }

    /// <summary>An empty place on the disc: who may sit there?</summary>
    private void Radar_EmptySeatClicked(FrameworkElement seat)
    {
        var menu = new MenuFlyout();
        foreach (var peer in ViewModel.Others.Where(p => p.CanBeFavorite))
        {
            var item = new MenuFlyoutItem { Text = peer.Name, Icon = new FontIcon { Glyph = peer.LinkGlyph } };
            item.Click += (_, _) => ViewModel.ToggleFavorite(peer);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "No other device is here. Open AirBridge, LocalSend or Quick Share on one.", IsEnabled = false });
        menu.ShowAt(seat);
    }

    private void AllDevices_Click(object sender, RoutedEventArgs e)
    {
        var anchor = (FrameworkElement)sender;
        var menu = new MenuFlyout();
        foreach (var peer in ViewModel.Peers)
        {
            var item = new MenuFlyoutItem { Text = $"{peer.Name}   {peer.Status}", Icon = new FontIcon { Glyph = peer.LinkGlyph } };
            item.Click += (_, _) => DispatcherQueue.TryEnqueue(() => PeerMenu.Create(peer, Win32.Hwnd(App.MainWindow!)).ShowAt(anchor));
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var again = new MenuFlyoutItem { Text = "Search again", Icon = new FontIcon { Glyph = "\uE72C" } };
        again.Click += (_, _) => ViewModel.SearchAgain();
        menu.Items.Add(again);
        menu.ShowAt(anchor);
    }

    private void AllTransfers_Click(object sender, RoutedEventArgs e) => App.MainWindow!.NavigateTo("transfers");

    private void Steps_Click(object sender, RoutedEventArgs e) { Steps.IsExpanded = true; Steps.StartBringIntoView(); }

    private async void Phone_Click(object sender, RoutedEventArgs e) => await QrDialog.ShowAsync();

    private void MorePeer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PeerViewModel peer } button) return;
        if (ViewModel.HasPending) ViewModel.SendPendingToCommand.Execute(peer); else PeerMenu.Create(peer, Hwnd).ShowAt(button);
    }

    private async void AddAddress_Click(object sender, RoutedEventArgs e)
    {
        string? address = await App.MainWindow!.AskAsync("Add a device by its address",
            $"Its address is shown in AirBridge's Transfer Hub, or in LocalSend under Settings. This PC is {(ViewModel.Shell.LocalIpText.Length > 0 ? ViewModel.Shell.LocalIpText : "not connected")}.", "192.168.1.20", "Add");
        if (!string.IsNullOrWhiteSpace(address)) await ViewModel.AddByAddressAsync(address);
    }

    private void PendingPeer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PeerViewModel peer) ViewModel.SendPendingToCommand.Execute(peer);
    }
}
