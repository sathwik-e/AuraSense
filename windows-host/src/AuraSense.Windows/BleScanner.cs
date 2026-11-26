using System.Runtime.InteropServices.WindowsRuntime;
using AuraSense.Core;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace AuraSense.Windows;

/// <summary>
/// Bluetooth for the proximity engine, from two WinRT sources:
/// <list type="bullet">
/// <item>an active <see cref="BluetoothLEAdvertisementWatcher"/> that hears every advertisement (id <c>addr:&lt;hex&gt;</c>);</item>
/// <item>a watcher on paired devices that reports their signal strength (id <c>aep:&lt;Windows id&gt;</c>). Windows resolves a
/// paired phone's rotating private address, so its advertisements are merged into the paired id.</item>
/// </list>
/// Events arrive on WinRT threads and are posted to the UI thread before the engine sees them.
/// </summary>
internal sealed class BleScanner : IBleScanner, IDisposable
{
    private const string AddressProp = "System.Devices.Aep.DeviceAddress";
    private const string SignalProp = "System.Devices.Aep.SignalStrength";
    private const string PresentProp = "System.Devices.Aep.IsPresent";
    private const string ConnectedProp = "System.Devices.Aep.IsConnected";

    private readonly Action<Action> _post;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, (string Id, string Name)> _pairedByAddress = new();
    private BluetoothLEAdvertisementWatcher? _watcher;
    private DeviceWatcher? _pairedLe;
    private DeviceWatcher? _pairedClassic;
    private Radio? _radio;
    private bool _wanted;

    public event Action<BleReading>? ReadingReceived;
    public event Action? StateChanged;

    public BluetoothRadioState State { get; private set; } = BluetoothRadioState.Unknown;
    public bool IsScanning { get; private set; }

    public BleScanner(Action<Action> post) => _post = post;

    public void Start()
    {
        _wanted = true;
        _ = StartAsync();
    }

    public void Stop()
    {
        _wanted = false;
        try { _watcher?.Stop(); } catch (Exception) { }
        try { _pairedLe?.Stop(); } catch (Exception) { }
        try { _pairedClassic?.Stop(); } catch (Exception) { }
        IsScanning = false;
        _post(() => StateChanged?.Invoke());
    }

    private async Task StartAsync()
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter is null || !adapter.IsLowEnergySupported)
            {
                SetState(BluetoothRadioState.Unsupported, false);
                return;
            }
            if (_radio is null)
            {
                var access = await Radio.RequestAccessAsync();
                if (access != RadioAccessStatus.Allowed)
                {
                    SetState(BluetoothRadioState.Unauthorized, false);
                    return;
                }
                _radio = await adapter.GetRadioAsync();
                if (_radio is not null) _radio.StateChanged += (r, _) => OnRadioChanged(r.State);
            }
            if (_radio is not null && _radio.State != RadioState.On)
            {
                SetState(_radio.State == RadioState.Disabled ? BluetoothRadioState.Unauthorized : BluetoothRadioState.Off, false);
                return;
            }

            StartPairedWatchers();
            if (_watcher is null)
            {
                _watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
                try { _watcher.AllowExtendedAdvertisements = true; } catch (Exception) { }
                _watcher.Received += OnAdvertisement;
                _watcher.Stopped += (_, e) =>
                {
                    IsScanning = false;
                    var s = e.Error switch
                    {
                        BluetoothError.RadioNotAvailable => BluetoothRadioState.Off,
                        BluetoothError.DisabledByPolicy or BluetoothError.DisabledByUser or BluetoothError.ConsentRequired => BluetoothRadioState.Unauthorized,
                        BluetoothError.NotSupported => BluetoothRadioState.Unsupported,
                        _ => State,
                    };
                    SetState(s, false);
                };
            }
            if (_watcher.Status != BluetoothLEAdvertisementWatcherStatus.Started) _watcher.Start();
            SetState(BluetoothRadioState.On, true);
        }
        catch (Exception)
        {
            SetState(BluetoothRadioState.Unsupported, false);
        }
    }

    private void OnRadioChanged(RadioState state)
    {
        if (state == RadioState.On)
        {
            if (_wanted) _ = StartAsync();
        }
        else
        {
            try { _watcher?.Stop(); } catch (Exception) { }
            SetState(BluetoothRadioState.Off, false);
        }
    }

    private void SetState(BluetoothRadioState state, bool scanning)
    {
        State = state;
        IsScanning = scanning;
        _post(() => StateChanged?.Invoke());
    }

    // MARK: - Paired devices

    private void StartPairedWatchers()
    {
        var props = new[] { AddressProp, SignalProp, PresentProp, ConnectedProp };
        if (_pairedLe is null)
        {
            _pairedLe = DeviceInformation.CreateWatcher(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), props, DeviceInformationKind.AssociationEndpoint);
            Hook(_pairedLe);
        }
        if (_pairedClassic is null)
        {
            _pairedClassic = DeviceInformation.CreateWatcher(BluetoothDevice.GetDeviceSelectorFromPairingState(true), props, DeviceInformationKind.AssociationEndpoint);
            Hook(_pairedClassic);
        }
        foreach (var w in new[] { _pairedLe, _pairedClassic })
        {
            if (w.Status is DeviceWatcherStatus.Created or DeviceWatcherStatus.Stopped or DeviceWatcherStatus.Aborted)
            {
                try { w.Start(); } catch (Exception) { }
            }
        }
    }

    private readonly Dictionary<string, (string Name, ulong Address)> _pairedById = new();

    private void Hook(DeviceWatcher w)
    {
        w.Added += (_, info) => OnPaired(info.Id, info.Name, info.Properties);
        w.Updated += (_, update) => OnPaired(update.Id, null, update.Properties);
        w.Removed += (_, update) =>
        {
            lock (_gate)
            {
                if (_pairedById.Remove(update.Id, out var p)) _pairedByAddress.Remove(p.Address);
            }
        };
    }

    private void OnPaired(string id, string? name, IReadOnlyDictionary<string, object> props)
    {
        string displayName;
        lock (_gate)
        {
            var known = _pairedById.TryGetValue(id, out var k) ? k : (Name: name ?? "", Address: 0UL);
            if (!string.IsNullOrWhiteSpace(name)) known.Name = name;
            if (props.TryGetValue(AddressProp, out var a) && a is string addr && TryParseAddress(addr, out var parsed))
            {
                known.Address = parsed;
                _pairedByAddress[parsed] = ("aep:" + id, known.Name);
            }
            _pairedById[id] = known;
            displayName = known.Name;
        }
        if (props.TryGetValue(SignalProp, out var s) && s is int rssi && rssi < 0 && rssi > -115)
        {
            var connected = props.TryGetValue(ConnectedProp, out var c) && c is true;
            var nameText = string.IsNullOrWhiteSpace(displayName) ? "Paired Device" : displayName;
            Emit(new BleReading("aep:" + id, nameText, !string.IsNullOrWhiteSpace(displayName), rssi, IsConnected: connected, IsPaired: true));
        }
    }

    private static bool TryParseAddress(string text, out ulong address)
    {
        address = 0;
        var hex = text.Replace(":", "").Replace("-", "");
        return hex.Length == 12 && ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out address);
    }

    // MARK: - Advertisements

    private void OnAdvertisement(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        var rssi = (int)args.RawSignalStrengthInDBm;
        if (rssi >= 0 || rssi <= -115) return;
        string? manufacturer = null;
        byte[]? mfgBytes = null;
        foreach (var m in args.Advertisement.ManufacturerData)
        {
            var data = m.Data.ToArray();
            var full = new byte[data.Length + 2];
            full[0] = (byte)(m.CompanyId & 0xFF);
            full[1] = (byte)(m.CompanyId >> 8);
            data.CopyTo(full, 2);
            switch (m.CompanyId)
            {
                case 0x004C: manufacturer = "Apple Inc."; mfgBytes = full; break;
                case 0x0075: manufacturer ??= "Samsung"; mfgBytes ??= full; break;
                case 0x00E0: manufacturer ??= "Google"; mfgBytes ??= full; break;
                case 0x0006: manufacturer ??= "Microsoft"; break;
            }
        }

        string id;
        string? pairedName = null;
        lock (_gate)
        {
            if (_pairedByAddress.TryGetValue(args.BluetoothAddress, out var p)) { id = p.Id; pairedName = p.Name; }
            else id = "addr:" + args.BluetoothAddress.ToString("X12");
        }
        var local = args.Advertisement.LocalName;
        string name;
        bool hasName;
        if (!string.IsNullOrWhiteSpace(local)) { name = local; hasName = true; }
        else if (!string.IsNullOrWhiteSpace(pairedName)) { name = pairedName!; hasName = true; }
        else if (manufacturer == "Apple Inc.") { name = $"Apple Continuity Device ({args.BluetoothAddress & 0xFFFF:X4})"; hasName = false; }
        else { name = $"BLE Device ({args.BluetoothAddress & 0xFFFF:X4})"; hasName = false; }

        Emit(new BleReading(id, name, hasName, rssi, args.TransmitPowerLevelInDBm, IsPaired: pairedName is not null,
            ManufacturerSummary: manufacturer, ManufacturerData: mfgBytes));
    }

    private void Emit(BleReading reading) => _post(() => ReadingReceived?.Invoke(reading));

    public void Dispose() => Stop();
}
