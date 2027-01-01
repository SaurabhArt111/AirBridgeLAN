using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth.Advertisement;

namespace AirBridge.App.Services;

/// <summary>
/// Android phones become visible on the network only while a nearby device asks for it over Bluetooth. This sends that request while somebody
/// looks at the device list. It contains nothing about this PC except that it is AirBridge asking. Without Bluetooth, phones can still send to the PC.
/// </summary>
public static class NearbyBeacon
{
    private static BluetoothLEAdvertisementPublisher? _publisher;

    /// <summary>Lets another AirBridge see that this is no phone.</summary>
    private static readonly byte[] Mark = { 0x41, 0x42, 0x72, 0x31 };
    public static bool IsOurs(byte[] section) => section.Length >= 20 && section.AsSpan(16, 4).SequenceEqual(Mark);

    public static void Update(bool on)
    {
        if (on == (_publisher != null)) return;
        try
        {
            if (!on) { _publisher!.Stop(); _publisher = null; return; }
            // Service data (type 0x16) for the 16-bit service FE2C: fixed prefix, then random bytes.
            var data = new byte[26];
            new byte[] { 0x2C, 0xFE, 0xFC, 0x12, 0x8E, 0x01, 0x42 }.CopyTo(data, 0);
            Mark.CopyTo(data, 16);
            RandomNumberGenerator.Fill(data.AsSpan(16 + Mark.Length));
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
