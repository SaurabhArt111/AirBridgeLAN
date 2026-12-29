using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth.Advertisement;

namespace AirBridge.App.Services;

/// <summary>
/// Android phones become visible on the network only while a nearby device asks for it over Bluetooth. This sends that request while somebody
/// looks at the device list. It contains nothing about this PC. Without Bluetooth, phones can still send to the PC.
/// </summary>
public static class NearbyBeacon
{
    private static BluetoothLEAdvertisementPublisher? _publisher;

    public static void Update(bool on)
    {
        if (on == (_publisher != null)) return;
        try
        {
            if (!on) { _publisher!.Stop(); _publisher = null; return; }
            // Service data (type 0x16) for the 16-bit service FE2C: fixed prefix, then random bytes.
            var data = new byte[26];
            new byte[] { 0x2C, 0xFE, 0xFC, 0x12, 0x8E, 0x01, 0x42 }.CopyTo(data, 0);
            RandomNumberGenerator.Fill(data.AsSpan(16));
            var p = new BluetoothLEAdvertisementPublisher();
            p.Advertisement.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, data.AsBuffer()));
            p.Start();
            _publisher = p;
        }
        catch (Exception)                        // no Bluetooth, switched off, or the adapter cannot do it
        {
            _publisher = null;                   // tried again the next time a window opens
        }
    }
}
