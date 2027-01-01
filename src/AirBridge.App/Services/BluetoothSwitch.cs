using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace AirBridge.App.Services;

/// <summary>
/// Bluetooth finds phones that are not in the same network. If it is off when Transfer Mode starts, AirBridge offers to turn it on, and turns
/// it off again when Transfer Mode ends. Bluetooth that was already on is never touched.
/// </summary>
public static class BluetoothSwitch
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _offered;

    /// <summary>Call on the UI thread whenever Transfer Mode or the visibility of the window changes.</summary>
    public static void Update()
    {
        if (!AppServices.Shell.IsActive)
        {
            _offered = false;
            if (AppServices.Settings.Current.BluetoothIsOurs) _ = RestoreAsync();
            return;
        }
        var s = AppServices.Settings.Current;
        if (_offered || !s.QuickShareEnabled || !s.NearbyEnabled || s.BluetoothAtStart == "Off") return;
        if (s.BluetoothAtStart == "Ask" && App.MainWindow is not { IsShown: true }) return;             // started hidden: ask when somebody looks
        _offered = true;
        _ = OfferAsync();
    }

    private static async Task<Radio?> FindAsync()
    {
        try { return await BluetoothAdapter.GetDefaultAsync() is { } adapter ? await adapter.GetRadioAsync() : null; }
        catch (Exception) { return null; }
    }

    private static async Task OfferAsync()
    {
        if (await FindAsync() is not { State: RadioState.Off } radio) return;            // on already, no Bluetooth, or switched off by a policy
        var s = AppServices.Settings.Current;
        if (s.BluetoothAtStart == "Ask")
        {
            var remember = new CheckBox { Content = "Do the same next time without asking" };
            var dialog = new ContentDialog
            {
                Title = "Turn on Bluetooth?", PrimaryButtonText = "Turn on", CloseButtonText = "Not now", DefaultButton = ContentDialogButton.Primary,
                Content = new StackPanel
                {
                    Spacing = 14, MaxWidth = 440,
                    Children =
                    {
                        new TextBlock { Text = "With Bluetooth, AirBridge also finds phones that are not in the same Wi-Fi, and they find this PC. It is turned off again when Transfer Mode ends.", TextWrapping = TextWrapping.Wrap },
                        remember,
                    },
                },
            };
            bool yes = await App.MainWindow!.ShowDialogAsync(dialog) == ContentDialogResult.Primary;
            if (remember.IsChecked == true) { s.BluetoothAtStart = yes ? "On" : "Off"; AppServices.Settings.Save(); AppServices.SettingsVm.ShowBluetoothChoice(); }
            if (!yes || !AppServices.Shell.IsActive) return;
        }

        await Gate.WaitAsync();
        try
        {
            // The first call may show a question of Windows itself; it has to come from the UI thread, and this is it.
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed || await radio.SetStateAsync(RadioState.On) != RadioAccessStatus.Allowed)
            {
                AppServices.Hub.Message = "Windows did not let AirBridge turn Bluetooth on. You can do it in the quick settings of Windows (Win+A).";
                return;
            }
            s.BluetoothIsOurs = true;
            AppServices.Settings.Save(raiseChanged: false);
            AppServices.Audit.Log(AuditCategory.System, "BluetoothOn", "Bluetooth was turned on for Transfer Mode.");
        }
        catch (Exception ex) { AppServices.Hub.Message = "Bluetooth could not be turned on: " + ex.Message; return; }
        finally { Gate.Release(); }

        await Task.Delay(1500);                                                          // the adapter needs a moment
        if (!AppServices.Shell.IsActive) { await RestoreAsync(); return; }
        NearbyBeacon.Update(false);
        AppServices.QuickShare.ApplySettings();
        PowerSaver.Update();
    }

    /// <summary>Turns Bluetooth off again if AirBridge turned it on, unless something is using it by now.</summary>
    public static async Task RestoreAsync()
    {
        await Gate.WaitAsync();
        try
        {
            var s = AppServices.Settings.Current;
            if (!s.BluetoothIsOurs) return;
            s.BluetoothIsOurs = false;
            AppServices.Settings.Save(raiseChanged: false);
            if (await FindAsync() is not { State: RadioState.On } radio) return;
            if (await ConnectedAsync() is { } device)
            {
                AppServices.Audit.Log(AuditCategory.System, "BluetoothKept", $"Bluetooth stays on, because {device} is connected.");
                return;
            }
            await radio.SetStateAsync(RadioState.Off);
            AppServices.Audit.Log(AuditCategory.System, "BluetoothOff", "Bluetooth was turned off again.");
        }
        catch (Exception ex) { AppServices.Audit.Log(AuditCategory.System, "BluetoothOff", "Bluetooth could not be turned off again: " + ex.Message, "Warning"); }
        finally { Gate.Release(); }
    }

    /// <summary>Headphones, a mouse or a keyboard that connected meanwhile.</summary>
    private static async Task<string?> ConnectedAsync()
    {
        foreach (string selector in new[] { BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected), BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected) })
            foreach (var d in await DeviceInformation.FindAllAsync(selector))
                return d.Name is { Length: > 0 } n ? n : "a device";
        return null;
    }
}
