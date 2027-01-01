using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.App.Controls;

/// <summary>Content of the <see cref="QuickFlyout"/>.</summary>
public sealed partial class QuickPanel : UserControl
{
    public ShellViewModel Shell => AppServices.Shell;
    public TransferHubViewModel Hub => AppServices.Hub;
    public ActiveTransfersViewModel Transfers => AppServices.Transfers;

    public event Action? ContentHeightChanged;
    public event Action? CloseRequested;

    /// <summary>Height the content needs, in effective pixels.</summary>
    public double ContentHeight => Body.ActualHeight;

    public QuickPanel() => InitializeComponent();

    private void Body_SizeChanged(object sender, SizeChangedEventArgs e) => ContentHeightChanged?.Invoke();

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        var command = Shell.IsActive ? Shell.StopAndRevertCommand : Shell.ActivateCommand;
        if (command.CanExecute(null)) command.Execute(null);
        ModeTile.IsChecked = Shell.IsActive;          // the click already flipped it; show the real state until that changes
    }

    private static string[] PickFiles() => App.Flyout.Hold(() => NativeDialogs.PickFiles(App.Flyout.Hwnd));

    private void SendFiles_Click(object sender, RoutedEventArgs e) => Choose(PickFiles());

    private void SendFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = App.Flyout.Hold(() => NativeDialogs.PickFolder(App.Flyout.Hwnd, "Choose a folder to send"));
        if (folder != null) Choose(new[] { folder });
    }

    private void Choose(string[] paths)
    {
        if (paths.Length == 0) return;
        Hub.SetPending(paths, autoSend: false);       // the device is one click away, right below
        if (Shell.ActivateCommand.CanExecute(null)) Shell.ActivateCommand.Execute(null);
    }

    private void Peer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PeerViewModel peer) return;
        if (Hub.HasPending || peer.IsGuest) { Hub.SendPendingToCommand.Execute(peer); return; }
        var files = PickFiles();
        if (files.Length > 0) Hub.SendTo(peer, files);
    }

    private void ClearPending_Click(object sender, RoutedEventArgs e) => Hub.ClearPendingCommand.Execute(null);

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        string problem = await ClipboardService.PasteAsync();
        if (problem.Length > 0) { Hub.Message = problem; return; }
        if (Shell.ActivateCommand.CanExecute(null)) Shell.ActivateCommand.Execute(null);
    }

    private async void Phone_Click(object sender, RoutedEventArgs e) { CloseRequested?.Invoke(); await QrDialog.ShowAsync(); }
    private void Drop_Click(object sender, RoutedEventArgs e) { CloseRequested?.Invoke(); App.Drop.Toggle(); }
    private void Settings_Click(object sender, RoutedEventArgs e) => OpenMain("settings");

    private void Received_Click(object sender, RoutedEventArgs e) => OpenMain("received");
    private void Transfers_Click(object sender, RoutedEventArgs e) => OpenMain("transfers");
    private void OpenApp_Click(object sender, RoutedEventArgs e) => OpenMain(null);

    private void OpenMain(string? page)
    {
        CloseRequested?.Invoke();
        App.MainWindow!.ShowFromTray(page);
    }
}
