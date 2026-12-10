using Avalonia.Data.Converters;
using Avalonia.Media;
using Moz.App.Core.Models;

namespace Moz_Avalonia.Controls;

/// <summary>Moz's colours for the core's state tones (the view models carry roles, the skin picks colours).</summary>
public static class ToneBrushes
{
    private static readonly IBrush TunInactive = Brush.Parse("#2962FF");

    public static readonly IValueConverter Status = new FuncValueConverter<StatusTone, IBrush>(tone => tone switch
    {
        StatusTone.Good => Brushes.LimeGreen,
        StatusTone.Pending => Brushes.Orange,
        _ => Brushes.IndianRed,
    });

    public static readonly IValueConverter Latency = new FuncValueConverter<LatencyTone, IBrush>(tone => tone switch
    {
        LatencyTone.Great => Brushes.Lime,
        LatencyTone.Good => Brushes.Yellow,
        LatencyTone.Fair => Brushes.Orange,
        LatencyTone.Poor => Brushes.Red,
        _ => Brushes.Gray,
    });

    /// <summary>The per-connection TUN button: green while this connection owns the tunnel.</summary>
    public static readonly IValueConverter TunButton = new FuncValueConverter<bool, IBrush>(active =>
        active ? Brushes.LimeGreen : TunInactive);
}
