using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.App.Views;

public sealed partial class AuditLogPage : Page
{
    public AuditLogViewModel ViewModel => AppServices.AuditLog;

    public AuditLogPage()
    {
        InitializeComponent();
        // Live-tail only while the page is on screen.
        Loaded += (_, _) => ViewModel.StartAutoRefresh();
        Unloaded += (_, _) => ViewModel.StopAutoRefresh();
    }

    private async void ExportCsv_Click(object sender, RoutedEventArgs e) => await ExportAsync(csv: true);
    private async void ExportJson_Click(object sender, RoutedEventArgs e) => await ExportAsync(csv: false);

    private async Task ExportAsync(bool csv)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
        string? path = csv
            ? NativeDialogs.SaveFile(Win32.Hwnd(App.MainWindow!), $"airbridge-audit-{stamp}.csv", "CSV file (*.csv)|*.csv")
            : NativeDialogs.SaveFile(Win32.Hwnd(App.MainWindow!), $"airbridge-audit-{stamp}.json", "JSON file (*.json)|*.json");
        if (path != null) await ViewModel.ExportAsync(path, csv);
    }
}
