using AirBridge.App.Services;
using AirBridge.App.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AirBridge.App.Views;

public sealed partial class ActiveTransfersPage : Page
{
    public ActiveTransfersViewModel ViewModel => AppServices.Transfers;

    public ActiveTransfersPage() => InitializeComponent();
}
