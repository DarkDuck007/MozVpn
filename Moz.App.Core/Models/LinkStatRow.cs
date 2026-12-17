using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MozUtil;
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

    /// <summary>A line between two groups of rows instead of a link.</summary>
    [ObservableProperty] private bool _isSeparator;
    [ObservableProperty] private string _label = string.Empty;
    [ObservableProperty] private string _state = string.Empty;
    [ObservableProperty] private string _down = "0";
    [ObservableProperty] private string _up = "0";
    [ObservableProperty] private string _total = "0";
    [ObservableProperty] private double _rowOpacity = 1;

    /// <summary>The whole row in words for the details card, which the narrow columns cannot show. Updated in place, so an open
    /// card stays live.</summary>
    public ObservableCollection<LinkDetail> Details { get; } = new();

    public void Update(in LinkStat stat, double seconds)
    {
        IsSeparator = stat.IsSeparator;
        if (stat.IsSeparator)
            return;
        Label = stat.Label;
        State = stat.State;
        double up = 0, down = 0;
        if (_lastTx >= 0 && seconds > 0)
        {
            up = Math.Max(0, stat.TxBytes - _lastTx) / seconds;
            down = Math.Max(0, stat.RxBytes - _lastRx) / seconds;
            Up = Compact(up);
            Down = Compact(down);
        }
        _lastTx = stat.TxBytes;
        _lastRx = stat.RxBytes;
        Total = Compact(stat.TxBytes + stat.RxBytes);
        RowOpacity = stat.Active ? 1 : 0.45;

        int count = 0;
        foreach ((string name, string value) in stat.Details ?? [])
            SetDetail(count++, name, value);
        SetDetail(count++, "Received", Amount(stat.RxBytes, down));
        SetDetail(count++, "Sent", Amount(stat.TxBytes, up));
        while (Details.Count > count)
            Details.RemoveAt(Details.Count - 1);

        static string Amount(long total, double rate) =>
            MozStatic.HumanReadable((ulong)Math.Max(0, total)) + (rate >= 1 ? $" ({MozStatic.HumanReadable((ulong)rate)}/s)" : string.Empty);
    }

    private void SetDetail(int index, string name, string value)
    {
        if (index < Details.Count && Details[index].Name == name)
            Details[index].Value = value;
        else if (index < Details.Count)
            Details[index] = new LinkDetail(name, value);
        else
            Details.Add(new LinkDetail(name, value));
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

/// <summary>One line of a link's details card.</summary>
public sealed partial class LinkDetail : ObservableObject
{
    public LinkDetail(string name, string value) => (Name, _value) = (name, value);

    public string Name { get; }
    [ObservableProperty] private string _value;
}
