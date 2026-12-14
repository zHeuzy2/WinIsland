using SkiaSharp;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Networking.Connectivity;

namespace WinIsland.Services;

/// <summary>
/// Raises island alerts for connectivity changes: Wi-Fi connect/disconnect
/// (with SSID when available) and Bluetooth device connect/disconnect. Wi-Fi
/// rides the WinRT <see cref="NetworkInformation.NetworkStatusChanged"/> event;
/// Bluetooth is polled and diffed, which is reliable for unpackaged apps without
/// a declared capability.
/// </summary>
public sealed class ConnectivityService
{
    private readonly AppState _state;
    private readonly Action _notify;

    private bool _wifiConnected;
    private string _wifiSsid = "";
    private bool _primedWifi;

    private readonly HashSet<string> _btConnected = new();
    private bool _primedBt;

    public ConnectivityService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start()
    {
        try
        {
            (_wifiConnected, _wifiSsid) = ReadWifi();
            _primedWifi = true;
            NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
        }
        catch { /* connectivity APIs unavailable */ }

        _ = Task.Run(BluetoothLoopAsync);
    }

    // ---- Wi-Fi ----

    private void OnNetworkStatusChanged(object sender)
    {
        try
        {
            var (connected, ssid) = ReadWifi();
            if (!_primedWifi) { _wifiConnected = connected; _wifiSsid = ssid; _primedWifi = true; return; }

            if (connected == _wifiConnected && ssid == _wifiSsid) return;
            bool wasConnected = _wifiConnected;
            _wifiConnected = connected;
            _wifiSsid = ssid;

            if (connected && !wasConnected)
                ShowAlert("\uE701", Loc.T("wifi.connected"),
                    string.IsNullOrEmpty(ssid) ? null : ssid, new SKColor(10, 132, 255));
            else if (!connected && wasConnected)
                ShowAlert("\uEB5E", Loc.T("wifi.disconnected"), null, new SKColor(142, 142, 147));
        }
        catch { }
    }

    /// <summary>Returns the current Wi-Fi state and SSID (empty when unknown).</summary>
    private static (bool connected, string ssid) ReadWifi()
    {
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            if (profile == null || !profile.IsWlanConnectionProfile) return (false, "");

            bool connected = profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None;
            string ssid = "";
            try { ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid() ?? ""; }
            catch { }
            return (connected, ssid);
        }
        catch { return (false, ""); }
    }

    // ---- Bluetooth ----

    private async Task BluetoothLoopAsync()
    {
        string selector;
        try { selector = BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected); }
        catch { return; } // Bluetooth stack unavailable

        while (true)
        {
            try { await PollBluetoothAsync(selector); }
            catch { }
            await Task.Delay(3000);
        }
    }

    private async Task PollBluetoothAsync(string selector)
    {
        var devices = await DeviceInformation.FindAllAsync(selector);
        var current = new Dictionary<string, string>();
        foreach (var d in devices)
            current[d.Id] = d.Name ?? "Bluetooth";

        if (!_primedBt)
        {
            foreach (var id in current.Keys) _btConnected.Add(id);
            _primedBt = true;
            RefreshBatteries(current, alertLow: false);
            return;
        }

        // Newly connected: wait a moment for the headset to report its battery
        // (HFP sends it a second or two after connecting), then announce it.
        foreach (var kv in current)
            if (!_btConnected.Contains(kv.Key))
                _ = AnnounceConnectedAsync(kv.Key, kv.Value);

        // Newly disconnected.
        foreach (var id in _btConnected.ToArray())
            if (!current.ContainsKey(id))
                ShowAlert("\uE703", Loc.T("bt.disconnected"), null, new SKColor(142, 142, 147));

        bool changed = !_btConnected.SetEquals(current.Keys);
        _btConnected.Clear();
        foreach (var id in current.Keys) _btConnected.Add(id);
        _btNames = current;

        // Battery levels change slowly: refresh every 30 s, or when the set changes.
        if (changed || DateTime.UtcNow - _lastBatteryRead > TimeSpan.FromSeconds(30))
            RefreshBatteries(current, alertLow: true);
    }

    // ---- Bluetooth battery ----

    private Dictionary<string, string> _btNames = new();
    private DateTime _lastBatteryRead = DateTime.MinValue;
    private readonly Dictionary<string, int> _lowWarned = new(); // address -> threshold already announced

    private async Task AnnounceConnectedAsync(string id, string name)
    {
        try
        {
            string addr = AddressFromId(id);
            int pct = -1;
            for (int i = 0; i < 4 && pct < 0; i++)
            {
                await Task.Delay(1500);
                if (BluetoothBattery.Read().TryGetValue(addr, out var b)) pct = b.Percent;
            }
            if (pct >= 0 && _state.Settings.AlertConnection)
            {
                _state.SetAlert(new AlertInfo
                {
                    Icon = "\uE7F6", // headphones
                    Title = name,
                    Progress = pct / 100f,
                    Accent = BatteryColor(pct),
                }, 4500);
                _notify();
            }
            else ShowAlert("\uE702", name, Loc.T("bt.connected"), new SKColor(10, 132, 255));
            RefreshBatteries(_btNames, alertLow: false);
        }
        catch { }
    }

    private void RefreshBatteries(Dictionary<string, string> connected, bool alertLow)
    {
        lock (_lowWarned) RefreshBatteriesLocked(connected, alertLow);
    }

    private void RefreshBatteriesLocked(Dictionary<string, string> connected, bool alertLow)
    {
        _lastBatteryRead = DateTime.UtcNow;
        var levels = BluetoothBattery.Read();
        var list = new List<BtBattery>();
        foreach (var kv in connected)
        {
            string addr = AddressFromId(kv.Key);
            if (!levels.TryGetValue(addr, out var b)) continue;
            list.Add(new BtBattery(addr, kv.Value, b.Percent, b.IsAudio));

            // Low-battery warnings at 20 % and 10 %, once each until it recharges.
            int threshold = b.Percent <= 10 ? 10 : b.Percent <= 20 ? 20 : 0;
            _lowWarned.TryGetValue(addr, out int warned);
            if (threshold == 0) { _lowWarned.Remove(addr); continue; }
            if (alertLow && (warned == 0 || threshold < warned) && _state.Settings.AlertBattery)
            {
                _state.SetAlert(new AlertInfo
                {
                    Icon = "\uE7F6",
                    Title = string.Format(Loc.T("bt.lowbattery"), kv.Value),
                    Progress = b.Percent / 100f,
                    Accent = BatteryColor(b.Percent),
                }, 5000);
            }
            _lowWarned[addr] = warned == 0 ? threshold : Math.Min(warned, threshold);
        }
        _state.BtBatteries = list.ToArray();
        _notify();
    }

    private static SKColor BatteryColor(int pct) =>
        pct <= 10 ? new SKColor(255, 69, 58) : pct <= 20 ? new SKColor(255, 159, 10) : new SKColor(48, 209, 88);

    /// <summary>"Bluetooth#Bluetooth00:1a:..-a0:ac:69:49:86:4a" -> "A0AC6949864A".</summary>
    private static string AddressFromId(string id)
    {
        int dash = id.LastIndexOf('-');
        string tail = dash >= 0 ? id[(dash + 1)..] : id;
        return tail.Replace(":", "").ToUpperInvariant();
    }

    private void ShowAlert(string icon, string title, string? subtitle, SKColor accent)
    {
        if (!_state.Settings.AlertConnection) return;
        _state.SetAlert(new AlertInfo
        {
            Icon = icon,
            Title = title,
            Subtitle = subtitle,
            Accent = accent,
        }, 4000);
        _notify();
    }
}
