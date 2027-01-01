using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using Windows.Devices.WiFiDirect;
using Windows.Networking.Sockets;
using Windows.Security.Credentials;

namespace AirBridge.App.Services;

/// <summary>
/// Bluetooth and Wi-Fi Direct through the APIs of Windows, no driver and no administrator rights. Bluetooth finds the devices and starts the
/// transfer; for the files this PC opens a small Wi-Fi network of its own (WPA2, a new random password every time) and closes it afterwards.
/// </summary>
public sealed class NearbyRadio : INearbyRadio
{
    private static readonly Guid Service = BluetoothUuidHelper.FromShortId(0xFEF3), FirstSlot = new("00000000-0000-3000-8000-000000000000");

    public event Action<Stream>? Connected;
    public event Action<byte[], Func<Task<byte[]?>>>? Heard;
    public event Action? SharingHeard;

    // ------------------------------------------------------------------------------------ being found

    private RfcommServiceProvider? _calls;
    private StreamSocketListener? _listener;
    private GattServiceProvider? _shortForm;
    private BluetoothLEAdvertisementPublisher? _longForm;

    public async Task<byte[]?> GetAddressAsync()
    {
        if (await BluetoothAdapter.GetDefaultAsync() is not { IsClassicSupported: true, IsLowEnergySupported: true } adapter) return null;
        if (await adapter.GetRadioAsync() is not { State: RadioState.On }) return null;
        ulong a = adapter.BluetoothAddress;
        return Enumerable.Range(0, 6).Select(i => (byte)(a >> 8 * (5 - i))).ToArray();
    }

    public async Task StartAsync(Func<bool, BluetoothAdvert> advert)
    {
        Stop();
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        // The connection itself first: being found without it would only lead to "could not connect".
        _calls = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(INearbyRadio.CallId));
        _listener = new StreamSocketListener();
        _listener.ConnectionReceived += (_, e) => Connected?.Invoke(new SocketStream(e.Socket));
        await _listener.BindServiceNameAsync(_calls.ServiceId.AsString(), SocketProtectionLevel.PlainSocket);       // Quick Share encrypts by itself
        _calls.StartAdvertising(_listener, false);

        bool longForm = false;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && adapter.IsExtendedAdvertisingSupported)
            try
            {
                var p = new BluetoothLEAdvertisementPublisher { UseExtendedAdvertisement = true };
                p.Advertisement.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, new byte[] { 0xF3, 0xFE }.Concat(advert(true).Full).ToArray().AsBuffer()));
                p.Start();
                _longForm = p; longForm = true;
            }
            catch (Exception) { /* the driver refuses; phones read it over a connection instead */ }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) || !adapter.IsPeripheralRoleSupported)
        {
            if (!longForm) throw new IOException("the Bluetooth adapter cannot announce this PC");
            return;
        }
        var a = advert(longForm);
        var created = await GattServiceProvider.CreateAsync(Service);
        if (created.Error != BluetoothError.Success) { if (longForm) return; throw new IOException("the Bluetooth adapter cannot announce this PC"); }
        _shortForm = created.ServiceProvider;
        await _shortForm.Service.CreateCharacteristicAsync(FirstSlot, new GattLocalCharacteristicParameters
        {
            CharacteristicProperties = GattCharacteristicProperties.Read, ReadProtectionLevel = GattProtectionLevel.Plain, StaticValue = a.Full.AsBuffer(),
        });
        _shortForm.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true, ServiceData = a.Header.AsBuffer() });
    }

    public void Stop()
    {
        try { _calls?.StopAdvertising(); } catch (Exception) { }
        try { _listener?.Dispose(); } catch (Exception) { }
        try { _shortForm?.StopAdvertising(); } catch (Exception) { }
        try { _longForm?.Stop(); } catch (Exception) { }
        _calls = null; _listener = null; _shortForm = null; _longForm = null;
    }

    // ------------------------------------------------------------------------------------ finding others

    private BluetoothLEAdvertisementWatcher? _watcher;

    public void Listen(bool on)
    {
        if (on == (_watcher != null)) return;
        try
        {
            if (!on) { _watcher!.Stop(); _watcher = null; return; }
            var w = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) w.AllowExtendedAdvertisements = true;
            w.Received += OnReceived;
            w.Start();
            _watcher = w;
        }
        catch (Exception) { _watcher = null; }           // no Bluetooth, or switched off: tried again when the window opens the next time
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        try
        {
            foreach (var s in e.Advertisement.GetSectionsByType(0x16))
            {
                byte[] d = s.Data.ToArray();
                if (d.Length < 5 || d[1] != 0xFE) continue;
                if (d[0] == 0xF3)
                {
                    ulong from = e.BluetoothAddress;
                    // Phones use a random address here; Windows has to know that to connect to it.
                    var type = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? e.BluetoothAddressType : BluetoothAddressType.Random;
                    Heard?.Invoke(d[2..], () => ReadLongFormAsync(from, type));
                }
                else if (d[0] == 0x2C && d[2] == 0xFC && d[3] == 0x12 && d[4] == 0x8E && !NearbyBeacon.IsOurs(d) && e.RawSignalStrengthInDBm > -90) SharingHeard?.Invoke();
            }
        }
        catch (Exception) { /* a damaged announcement */ }
    }

    private static async Task<byte[]?> ReadLongFormAsync(ulong address, BluetoothAddressType type)
    {
        using var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address, type).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        if (device == null) return null;
        var services = await device.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) return null;
        using var service = services.Services[0];
        var slots = await service.GetCharacteristicsForUuidAsync(FirstSlot, BluetoothCacheMode.Uncached).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        if (slots.Status != GattCommunicationStatus.Success || slots.Characteristics.Count == 0) return null;
        var value = await slots.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        return value.Status == GattCommunicationStatus.Success ? value.Value.ToArray() : null;
    }

    public async Task<Stream> ConnectAsync(string mac, CancellationToken ct)
    {
        ulong address = Convert.ToUInt64(mac.Replace(":", ""), 16);
        var device = await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(ct) ?? throw new IOException("The device is out of range.");
        var socket = new StreamSocket();
        RfcommDeviceService? service = null;
        try
        {
            var found = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(INearbyRadio.CallId), BluetoothCacheMode.Uncached).AsTask(ct);
            service = found.Services.FirstOrDefault() ?? throw new IOException("The device does not receive right now.");
            await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName, SocketProtectionLevel.PlainSocket).AsTask(ct);
            return new SocketStream(socket, service, device);
        }
        catch { socket.Dispose(); service?.Dispose(); device.Dispose(); throw; }
    }

    /// <summary>A Bluetooth connection as an ordinary stream.</summary>
    private sealed class SocketStream : Stream
    {
        private readonly StreamSocket _socket;
        private readonly Stream _in, _out;
        private readonly IDisposable[] _with;                    // have to live as long as the connection
        public SocketStream(StreamSocket socket, params IDisposable[] with) { _socket = socket; _with = with; _in = socket.InputStream.AsStreamForRead(0); _out = socket.OutputStream.AsStreamForWrite(0); }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _out.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) { _out.Write(buffer, offset, count); _out.Flush(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { _socket.Dispose(); foreach (var d in _with) d.Dispose(); } base.Dispose(disposing); }

        // Windows reports a lost Bluetooth connection with COM errors; the rest of AirBridge expects an IOException.
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { return await _in.ReadAsync(buffer, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException) { throw new IOException("The Bluetooth connection was lost.", ex); }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            try { await _out.WriteAsync(buffer, ct).ConfigureAwait(false); await _out.FlushAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException) { throw new IOException("The Bluetooth connection was lost.", ex); }
        }
    }

    // ------------------------------------------------------------------------------------ a Wi-Fi of our own

    private readonly SemaphoreSlim _linkGate = new(1, 1);
    private WiFiDirectAdvertisementPublisher? _wifi;
    private WiFiDirectConnectionListener? _guests;
    private readonly List<WiFiDirectDevice> _connected = new();     // Windows drops a phone whose object nobody keeps
    private (string Ssid, string Password, IPAddress Address) _link;
    private int _users;

    public async Task<DirectLink> OpenLinkAsync(CancellationToken ct)
    {
        await _linkGate.WaitAsync(ct);
        try
        {
            if (_wifi == null)
                try { await StartWifiAsync(ct); }
                catch { StopWifi(); throw; }
            _users++;
            return new DirectLink(_link.Ssid, _link.Password, _link.Address, () => _ = ReleaseAsync());
        }
        finally { _linkGate.Release(); }
    }

    private async Task ReleaseAsync()
    {
        await Task.Delay(3000);                                      // the phone still says goodbye
        await _linkGate.WaitAsync();
        try { if (--_users == 0) StopWifi(); } finally { _linkGate.Release(); }
    }

    private async Task StartWifiAsync(CancellationToken ct)
    {
        const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        string ssid = "DIRECT-" + RandomNumberGenerator.GetString(letters, 2) + "-AirBridge", password = RandomNumberGenerator.GetString(letters, 12);

        _guests = new WiFiDirectConnectionListener();
        _guests.ConnectionRequested += async (_, e) =>
        {
            try
            {
                using var request = e.GetConnectionRequest();
                var device = await WiFiDirectDevice.FromIdAsync(request.DeviceInformation.Id);
                if (device != null) lock (_connected) _connected.Add(device);
            }
            catch (Exception) { /* it changed its mind */ }
        };

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var p = _wifi = new WiFiDirectAdvertisementPublisher();
        p.Advertisement.IsAutonomousGroupOwnerEnabled = true;
        p.Advertisement.LegacySettings.IsEnabled = true;            // phones see an ordinary Wi-Fi network
        p.Advertisement.LegacySettings.Ssid = ssid;
        p.Advertisement.LegacySettings.Passphrase = new PasswordCredential { Password = password };
        p.StatusChanged += (_, e) =>
        {
            if (e.Status == WiFiDirectAdvertisementPublisherStatus.Started) started.TrySetResult();
            else if (e.Status == WiFiDirectAdvertisementPublisherStatus.Aborted)
                started.TrySetException(new IOException(e.Error == WiFiDirectError.RadioNotAvailable ? "Wi-Fi is switched off, or this PC has none" : "the Wi-Fi of this PC cannot open a direct link right now"));
        };
        p.Start();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        for (int i = 0; ; i++)
        {
            if (LocalNet.OwnWifi() is { } address) { _link = (ssid, password, address); return; }
            if (i == 40) throw new IOException("Windows gave the direct link no address");
            await Task.Delay(300, ct);
        }
    }

    private void StopWifi()
    {
        try { _wifi?.Stop(); } catch (Exception) { }
        _wifi = null; _guests = null;
        lock (_connected) { foreach (var d in _connected) try { d.Dispose(); } catch (Exception) { } _connected.Clear(); }
    }

    // ------------------------------------------------------------------------------------ the Wi-Fi of the other device

    public async Task<IDisposable> JoinAsync(string ssid, string password, CancellationToken ct)
    {
        if (await WiFiAdapter.RequestAccessAsync().AsTask(ct) != WiFiAccessStatus.Allowed) throw new IOException("Windows does not let apps look for Wi-Fi networks (Settings, Privacy & security, Location)");
        var adapter = (await WiFiAdapter.FindAllAdaptersAsync().AsTask(ct)).FirstOrDefault() ?? throw new IOException("this PC has no Wi-Fi");
        string? before = null;
        try { before = (await adapter.NetworkAdapter.GetConnectedProfileAsync())?.WlanConnectionProfileDetails?.GetConnectedSsid(); } catch (Exception) { }

        WiFiAvailableNetwork? network;
        while ((network = await FindAsync(adapter, ssid).WaitAsync(ct)) == null) await Task.Delay(400, ct);
        var result = await adapter.ConnectAsync(network, WiFiReconnectionKind.Manual, new PasswordCredential { Password = password }).AsTask(ct);
        var back = new WayBack(adapter, ssid, before);
        if (result.ConnectionStatus == WiFiConnectionStatus.Success) return back;
        back.Dispose();
        throw new IOException($"Windows could not join the phone's Wi-Fi ({result.ConnectionStatus})");
    }

    private static async Task<WiFiAvailableNetwork?> FindAsync(WiFiAdapter adapter, string ssid)
    {
        await adapter.ScanAsync();
        return adapter.NetworkReport.AvailableNetworks.Where(n => n.Ssid == ssid).MaxBy(n => n.NetworkRssiInDecibelMilliwatts);
    }

    /// <summary>Leaves the phone's Wi-Fi, forgets it, and returns to the network the PC was in.</summary>
    private sealed class WayBack : IDisposable
    {
        private readonly WiFiAdapter _adapter; private readonly string _guest; private readonly string? _before;
        private int _done;
        public WayBack(WiFiAdapter adapter, string guest, string? before) { _adapter = adapter; _guest = guest; _before = before; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    _adapter.Disconnect();
                    Forget(_adapter.NetworkAdapter.NetworkAdapterId, _guest);
                    if (string.IsNullOrEmpty(_before)) return;
                    for (int i = 0; i < 5; i++)
                    {
                        if (await FindAsync(_adapter, _before) is { } home && (await _adapter.ConnectAsync(home, WiFiReconnectionKind.Automatic)).ConnectionStatus == WiFiConnectionStatus.Success) return;
                        await Task.Delay(1500);
                    }
                }
                catch (Exception) { /* Windows reconnects by itself */ }
            });
        }

        [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
        [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern uint WlanDeleteProfile(IntPtr handle, ref Guid adapter, string name, IntPtr reserved);

        private static void Forget(Guid adapter, string name)
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0) return;
            WlanDeleteProfile(handle, ref adapter, name, IntPtr.Zero);
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }
}
