using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel => AppServices.SettingsVm;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => { ViewModel.LoadRemembered(); await ViewModel.LoadIntegrationAsync(); };
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PeerRecord device) ViewModel.Forget(device);
    }

    private void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        string? file = NativeDialogs.SaveFile(Win32.Hwnd(App.MainWindow!), "AirBridge-report.txt", "Text file (*.txt)|*.txt");
        if (file != null) File.WriteAllText(file, ViewModel.BuildReport());
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = NativeDialogs.PickFolder(Win32.Hwnd(App.MainWindow!), "Choose the default download folder");
        if (folder != null) ViewModel.DownloadFolder = folder;
    }
}
