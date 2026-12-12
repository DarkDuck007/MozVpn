using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Moz.App.Core.Hosting;
using Moz.App.Core.Models;
using MozUtil.Net;

namespace Moz.App.Core.ViewModels;

/// <summary>One network interface in the settings table.</summary>
public partial class NetworkInterfaceRowViewModel(string name) : ViewModelBase
{
    /// <summary>The system's interface name; also what the setting stores.</summary>
    public string Name { get; } = name;

    /// <summary>Kind and address, e.g. "Wi-Fi · 192.168.0.120".</summary>
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    /// <summary>Moz traffic through this interface; empty while none of its sockets is open.</summary>
    [ObservableProperty] private string _rates = string.Empty;
    [ObservableProperty] private bool _isUsed = true;

    internal long LastRx = -1;
    internal long LastTx;
}

/// <summary>
/// Settings section "Network interfaces": the default behaviour and a live table of the interfaces with a Use switch.
/// Choices take effect with "Save &amp; apply"; the table refreshes once a second between <see cref="Start"/> and
/// <see cref="Stop"/>.
/// </summary>
public partial class NetworkInterfacesViewModel : ViewModelBase
{
    private readonly ConnectionTuningSettings _saved;
    private readonly Func<NetworkPathSnapshot> _snapshot;
    private Timer? _timer;
    private long _lastRefresh;

    public NetworkInterfacesViewModel(ConnectionTuningSettings saved, Func<NetworkPathSnapshot>? snapshot = null)
    {
        _saved = saved;
        _snapshot = snapshot ?? (() => NetworkPathMonitor.Shared.Current);
        _useOne = saved.InterfaceMode == ConnectionTuningSettings.SingleInterface;
        _useAll = !_useOne;
        if (IsSupported) Refresh();
    }

    /// <summary>False where sockets cannot be bound to an interface (Android for now): the section is hidden.</summary>
    public bool IsSupported => NetworkPathBinder.IsSupported;

    [ObservableProperty] private bool _useAll;
    [ObservableProperty] private bool _useOne;
    [ObservableProperty] private string _notice = string.Empty;

    public ObservableCollection<NetworkInterfaceRowViewModel> Rows { get; } = [];

    partial void OnUseAllChanged(bool value) { if (value) UseOne = false; }
    partial void OnUseOneChanged(bool value) { if (value) UseAll = false; }

    public bool HasChanges =>
        UseOne != (_saved.InterfaceMode == ConnectionTuningSettings.SingleInterface) ||
        !Excluded().ToHashSet(StringComparer.Ordinal).SetEquals(_saved.ExcludedInterfaces);

    public void ApplyTo(ConnectionTuningSettings target)
    {
        target.InterfaceMode = UseOne ? ConnectionTuningSettings.SingleInterface : ConnectionTuningSettings.AllInterfaces;
        target.ExcludedInterfaces = Excluded().ToList();
    }

    /// <summary>Excluded interfaces that are not connected now have a row too, so their switch is never lost.</summary>
    private IEnumerable<string> Excluded() => IsSupported
        ? Rows.Where(r => !r.IsUsed).Select(r => r.Name)
        : _saved.ExcludedInterfaces;

    public void Start()
    {
        if (!IsSupported || _timer is not null) return;
        _timer = new Timer(_ =>
        {
            _snapshot(); // scans here, so the UI thread finds it fresh
            UiDispatcher.Post(() =>
            {
                if (_timer is not null) Refresh();
            });
        }, null, 1000, 1000);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Refresh()
    {
        var snapshot = _snapshot();
        long now = Environment.TickCount64;
        double seconds = Math.Max(0.2, (now - _lastRefresh) / 1000.0);
        _lastRefresh = now;

        // Cards without an internet route are listed so the table explains why they are not used; virtual devices
        // (bridges, container links) and tunnels would only be noise.
        var shown = snapshot.Interfaces.Where(p => p.IsUsable || p.Kind is NetworkPathKind.WiFi or NetworkPathKind.Ethernet
            or NetworkPathKind.Cellular or NetworkPathKind.UsbTethering).ToList();
        var present = shown.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        for (int i = Rows.Count - 1; i >= 0; i--)
            if (!present.Contains(Rows[i].Name) && Rows[i].IsUsed)
                Rows.RemoveAt(i);
        foreach (var path in shown)
            UpdateRow(GetRow(path.Name), path, seconds);
        foreach (string name in _saved.ExcludedInterfaces)
            GetRow(name);
        foreach (var row in Rows.Where(r => !present.Contains(r.Name)))
            (row.Details, row.State, row.Rates) = ("Not connected", "Off", string.Empty);

        Notice = !Rows.Any(r => present.Contains(r.Name)) ? "No network interface found."
            : Rows.All(r => !r.IsUsed) ? "Every interface is off: MZRoam and MPRoam will not connect."
            : string.Empty;
    }

    private NetworkInterfaceRowViewModel GetRow(string name)
    {
        var row = Rows.FirstOrDefault(r => r.Name == name);
        if (row is not null) return row;
        row = new NetworkInterfaceRowViewModel(name) { IsUsed = !_saved.ExcludedInterfaces.Contains(name) };
        Rows.Add(row);
        return row;
    }

    private static void UpdateRow(NetworkInterfaceRowViewModel row, NetworkPath path, double seconds)
    {
        var traffic = NetworkPathTraffic.For(path.Name);
        long rx = traffic.Rx, tx = traffic.Tx;
        bool active = traffic.Sockets > 0;
        row.Rates = active && row.LastRx >= 0
            ? $"↓ {Rate(rx - row.LastRx, seconds)}  ↑ {Rate(tx - row.LastTx, seconds)}"
            : string.Empty;
        (row.LastRx, row.LastTx) = (rx, tx);
        row.Details = $"{KindName(path.Kind)} · {path.Address4 ?? path.Address6 as object ?? "no address"}";
        row.State = !row.IsUsed ? "Off" : !path.IsUsable ? "No internet route" : active ? "In use" : "Available";
    }

    private static string KindName(NetworkPathKind kind) => kind switch
    {
        NetworkPathKind.WiFi => "Wi-Fi",
        NetworkPathKind.UsbTethering => "USB tethering",
        NetworkPathKind.Other => "Network",
        _ => kind.ToString()
    };

    private static string Rate(long bytes, double seconds)
    {
        double perSecond = Math.Max(0, bytes) / seconds;
        return perSecond >= 1024 * 1024 ? $"{perSecond / (1024 * 1024):0.0} MB/s"
            : perSecond >= 1024 ? $"{perSecond / 1024:0} KB/s" : $"{perSecond:0} B/s";
    }
}
