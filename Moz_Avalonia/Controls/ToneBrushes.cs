using System;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Moz.App.Core.Models;
using Moz_Avalonia.Theming;

namespace Moz_Avalonia.Controls;

/// <summary>
/// Moz's colours for the core's state tones (the view models carry roles, the skin picks colours). Each tone is one
/// shared brush that is recoloured when the theme changes, so bound views follow the theme without being rebuilt.
/// </summary>
public static class ToneBrushes
{
    private static readonly SolidColorBrush StatusGood = new(), StatusPending = new(), StatusBad = new();
    private static readonly SolidColorBrush LatencyGreat = new(), LatencyGood = new(), LatencyFair = new(),
        LatencyPoor = new(), LatencyUnknown = new();
    private static readonly SolidColorBrush TunActive = new(), TunInactive = new();

    static ToneBrushes()
    {
        Recolor();
        ThemeManager.Changed += Recolor;
    }

    private static void Recolor()
    {
        var p = ThemeManager.Palette;
        StatusGood.Color = p.StatusGood;
        StatusPending.Color = p.StatusPending;
        StatusBad.Color = p.StatusBad;
        LatencyGreat.Color = p.LatencyGreat;
        LatencyGood.Color = p.LatencyGood;
        LatencyFair.Color = p.LatencyFair;
        LatencyPoor.Color = p.LatencyPoor;
        LatencyUnknown.Color = p.LatencyUnknown;
        TunActive.Color = p.TunActive;
        TunInactive.Color = p.TunInactive;
    }

    public static readonly IValueConverter Status = new FuncValueConverter<StatusTone, IBrush>(tone => tone switch
    {
        StatusTone.Good => StatusGood,
        StatusTone.Pending => StatusPending,
        _ => StatusBad,
    });

    public static readonly IValueConverter Latency = new FuncValueConverter<LatencyTone, IBrush>(tone => tone switch
    {
        LatencyTone.Great => LatencyGreat,
        LatencyTone.Good => LatencyGood,
        LatencyTone.Fair => LatencyFair,
        LatencyTone.Poor => LatencyPoor,
        _ => LatencyUnknown,
    });

    /// <summary>The per-connection TUN button: green while this connection owns the tunnel.</summary>
    public static readonly IValueConverter TunButton = new FuncValueConverter<bool, IBrush>(active => active ? TunActive : TunInactive);
}
