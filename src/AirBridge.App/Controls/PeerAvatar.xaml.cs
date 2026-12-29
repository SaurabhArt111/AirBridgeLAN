using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace AirBridge.App.Controls;

public sealed partial class PeerAvatar : UserControl
{
    public PeerViewModel Peer { get; }

    public PeerAvatar(PeerViewModel peer)
    {
        Peer = peer;                             // before the bindings are set up
        InitializeComponent();
    }

    private static TransferHubViewModel Hub => AppServices.Hub;

    private void Root_Click(object sender, RoutedEventArgs e)
    {
        if (Hub.HasPending) { Hub.SendPendingToCommand.Execute(Peer); return; }
        PeerMenu.Create(Peer, Win32.Hwnd(App.MainWindow!)).ShowAt(Root);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;                        // the drop zone below is a different target
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = $"Send to {Peer.Name}";
        e.DragUIOverride.IsGlyphVisible = true;
        Target.Opacity = 1;
    }

    private void Root_DragLeave(object sender, DragEventArgs e) => Target.Opacity = 0;

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            e.Handled = true; Target.Opacity = 0;
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count > 0) Hub.SendTo(Peer, paths);
        }
        finally { deferral.Complete(); }
    }
}
