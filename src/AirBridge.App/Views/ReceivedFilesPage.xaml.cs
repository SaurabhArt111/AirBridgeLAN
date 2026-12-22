using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace AirBridge.App.Views;

public sealed partial class ReceivedFilesPage : Page
{
    public ReceivedFilesViewModel ViewModel => AppServices.Received;

    public ReceivedFilesPage()
    {
        InitializeComponent();
        Loaded += (_, _) => ViewModel.Start();
        Unloaded += (_, _) => ViewModel.Stop();
    }

    private void Open(ReceivedItemViewModel item)
    {
        if (item.Model.IsFolder) ViewModel.OpenFolder(item.Model.FullPath);
        else if (item.IsReady) ShellActions.OpenAsUser(item.Model.FullPath);        // never as administrator
    }

    private static ReceivedItemViewModel? ItemOf(object sender) => (sender as FrameworkElement)?.Tag as ReceivedItemViewModel;

    private void Open_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } i) Open(i); }
    private void Reveal_Click(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } i) ShellActions.Reveal(i.Model.FullPath); }
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => ShellActions.OpenAsUser(ViewModel.Folder);

    private void List_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // Two quick clicks on a row's button are not a double-click on the row.
        for (var d = e.OriginalSource as DependencyObject; d != null && d is not ListViewItem; d = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(d))
            if (d is Button) return;
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ReceivedItemViewModel item) Open(item);
    }

    private List<string> Selected() =>
        List.SelectedItems.OfType<ReceivedItemViewModel>().Where(i => i.IsReady).Select(i => i.Model.FullPath).ToList();

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SendButton.Visibility = DeleteButton.Visibility = Fn.Vis(Selected().Count > 0);

    private void SendSelected_Click(object sender, RoutedEventArgs e)
    {
        var paths = Selected();
        if (paths.Count == 0) return;
        AppServices.Hub.SetPending(paths, autoSend: false);
        App.MainWindow!.NavigateTo("hub");
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var paths = Selected();
        if (paths.Count > 0 && ShellActions.Recycle(Win32.Hwnd(App.MainWindow!), paths)) await ViewModel.RefreshAsync();
    }
}
