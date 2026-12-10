using System;
using CommunityToolkit.Mvvm.ComponentModel;
using MozUtil.Types;

namespace Moz.App.Core.Models;

/// <summary>
/// One live row of the link table (a UDP peer/port, an MPRoam stream connection or a LiteNet channel). Rows are kept and
/// updated in place by <see cref="Key"/>, so a refresh never rebuilds the list (or resets its scroll position).
/// </summary>
public sealed partial class LinkStatRow : ObservableObject
{
    private long _lastTx = -1;
    private long _lastRx = -1;

    public LinkStatRow(string key) => Key = key;

    public string Key { get; }

    [ObservableProperty] private string _label = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    [ObservableProperty] private string _down = "0";
    [ObservableProperty] private string _up = "0";
    [ObservableProperty] private string _total = "0";
    [ObservableProperty] private double _rowOpacity = 1;

    public void Update(in LinkStat stat, double seconds)
    {
        Label = stat.Label;
        State = stat.State;
        if (_lastTx >= 0 && seconds > 0)
        {
            Up = Compact(Math.Max(0, stat.TxBytes - _lastTx) / seconds);
            Down = Compact(Math.Max(0, stat.RxBytes - _lastRx) / seconds);
        }
        _lastTx = stat.TxBytes;
        _lastRx = stat.RxBytes;
        Total = Compact(stat.TxBytes + stat.RxBytes);
        RowOpacity = stat.Active ? 1 : 0.45;
    }

    /// <summary>At most 4-5 characters: 0, 950, 9.5K, 950K, 9.5M, 950M, 9.5G.</summary>
    public static string Compact(double bytes)
    {
        if (bytes < 1) return "0";
        if (bytes < 1000) return ((int)bytes).ToString();
        string[] units = ["K", "M", "G", "T"];
        double value = bytes;
        int unit = -1;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return (value < 10 ? value.ToString("0.0") : value.ToString("0")) + units[unit];
    }
}
