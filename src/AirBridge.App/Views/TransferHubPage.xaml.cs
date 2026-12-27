using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;

namespace AirBridge.App.Views;

public sealed partial class TransferHubPage : Page
{
    public TransferHubViewModel ViewModel => AppServices.Hub;

    public TransferHubPage()
    {
        InitializeComponent();
        Loaded += (_, _) => AppServices.Shell.RefreshAdapters();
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

    // A specific PC card
    private void Peer_DragOver(object sender, DragEventArgs e)
    {
        var peer = (sender as FrameworkElement)?.Tag as PeerViewModel;
        AcceptFiles(e, peer != null ? $"Send to {peer.Name}" : "Send");
        e.Handled = true;                       // don't let the zone behind it highlight too
        if (sender is Border b) Highlight(b);
    }

    private void Peer_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border b) Unhighlight(b);
    }

    private async void Peer_Drop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            e.Handled = true;
            if (sender is Border b) Unhighlight(b);
            var peer = (sender as FrameworkElement)?.Tag as PeerViewModel;
            var paths = await ReadPathsAsync(e.DataView);
            if (peer != null && paths.Count > 0) ViewModel.SendTo(peer, paths);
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

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: PeerViewModel peer } button) return;
        ViewModel.ToggleFavorite(peer);
        button.IsChecked = peer.IsFavorite;
    }

    private async void AddAddress_Click(object sender, RoutedEventArgs e)
    {
        string? address = await App.MainWindow!.AskAsync("Add a device by its address",
            $"Its address is shown in AirBridge's Transfer Hub, or in LocalSend under Settings. This PC is {ViewModel.Shell.LocalIpText}.", "192.168.1.20", "Add");
        if (!string.IsNullOrWhiteSpace(address)) await ViewModel.AddByAddressAsync(address);
    }

    private void PendingPeer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PeerViewModel peer) ViewModel.SendPendingToCommand.Execute(peer);
    }
}
