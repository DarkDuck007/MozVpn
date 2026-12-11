using Avalonia.Media;

namespace Moz_Avalonia.Theming;

/// <summary>Colours for controls that draw in code (graphs, rings) and for value converters; XAML uses the dictionaries.</summary>
public sealed record ThemePalette
{
    public required Color Inbound { get; init; }
    public required Color Outbound { get; init; }
    /// <summary>Upload drawn dashed, the design's "- - up" line.</summary>
    public bool DashedOutbound { get; init; }
    public required Color GraphGrid { get; init; }
    public required Color AxisText { get; init; }
    public required Color GraphTop { get; init; }
    public required Color GraphBottom { get; init; }
    public required Color SparkLine { get; init; }
    public required Color SparkBackground { get; init; }

    public required Color RingGreen { get; init; }
    public required Color RingRed { get; init; }
    public required Color RingYellow { get; init; }

    public required Color StatusGood { get; init; }
    public required Color StatusPending { get; init; }
    public required Color StatusBad { get; init; }
    public required Color LatencyGreat { get; init; }
    public required Color LatencyGood { get; init; }
    public required Color LatencyFair { get; init; }
    public required Color LatencyPoor { get; init; }
    public required Color LatencyUnknown { get; init; }
    public required Color TunActive { get; init; }
    public required Color TunInactive { get; init; }

    // Graph paper (Paper only): minor and major lines, and the cell size everything snaps to.
    public Color GridMinor { get; init; }
    public Color GridMajor { get; init; }

    public static readonly ThemePalette ClassicDark = new()
    {
        Inbound = Color.Parse("#4CC9F0"),
        Outbound = Color.Parse("#F72585"),
        GraphGrid = Color.Parse("#294052"),
        AxisText = Color.Parse("#8FA4B7"),
        GraphTop = Color.Parse("#142536"),
        GraphBottom = Color.Parse("#0B1724"),
        SparkLine = Color.Parse("#4CC9F0"),
        SparkBackground = Color.Parse("#0B1724"),
        RingGreen = Color.Parse("#34C759"),
        RingRed = Color.Parse("#FF5A5A"),
        RingYellow = Color.Parse("#FFC736"),
        StatusGood = Colors.LimeGreen,
        StatusPending = Colors.Orange,
        StatusBad = Colors.IndianRed,
        LatencyGreat = Colors.Lime,
        LatencyGood = Colors.Yellow,
        LatencyFair = Colors.Orange,
        LatencyPoor = Colors.Red,
        LatencyUnknown = Colors.Gray,
        TunActive = Colors.LimeGreen,
        TunInactive = Color.Parse("#2962FF"),
    };

    public static readonly ThemePalette PaperLight = new()
    {
        Inbound = Color.Parse("#1F4E9A"),
        Outbound = Color.Parse("#B8324A"),
        DashedOutbound = true,
        GraphGrid = Color.Parse("#6653606B"),
        AxisText = Color.Parse("#53606B"),
        GraphTop = Colors.Transparent,
        GraphBottom = Colors.Transparent,
        SparkLine = Color.Parse("#1F4E9A"),
        SparkBackground = Colors.Transparent,
        RingGreen = Color.Parse("#26303A"),
        RingRed = Color.Parse("#B3261E"),
        RingYellow = Color.Parse("#E8C400"),
        StatusGood = Color.Parse("#2E7D32"),
        StatusPending = Color.Parse("#B26A00"),
        StatusBad = Color.Parse("#B3261E"),
        LatencyGreat = Color.Parse("#2E7D32"),
        LatencyGood = Color.Parse("#6B7F00"),
        LatencyFair = Color.Parse("#B26A00"),
        LatencyPoor = Color.Parse("#B3261E"),
        LatencyUnknown = Color.Parse("#7A848C"),
        TunActive = Color.Parse("#2E7D32"),
        TunInactive = Color.Parse("#26303A"),
        GridMinor = Color.Parse("#E5EDF0"),
        GridMajor = Color.Parse("#C9DAE2"),
    };

    public static readonly ThemePalette ClassicLight = new()
    {
        Inbound = Color.Parse("#0A8FC7"),
        Outbound = Color.Parse("#D0186E"),
        GraphGrid = Color.Parse("#D5DEE7"),
        AxisText = Color.Parse("#5B6B7B"),
        GraphTop = Color.Parse("#F7F9FB"),
        GraphBottom = Color.Parse("#EBF0F5"),
        SparkLine = Color.Parse("#0A8FC7"),
        SparkBackground = Color.Parse("#EEF2F6"),
        RingGreen = Color.Parse("#2DB24F"),
        RingRed = Color.Parse("#E04848"),
        RingYellow = Color.Parse("#E0A800"),
        StatusGood = Color.Parse("#2E9B3A"),
        StatusPending = Color.Parse("#C77700"),
        StatusBad = Color.Parse("#C0392B"),
        LatencyGreat = Color.Parse("#2E9B3A"),
        LatencyGood = Color.Parse("#7F8F00"),
        LatencyFair = Color.Parse("#C77700"),
        LatencyPoor = Color.Parse("#C0392B"),
        LatencyUnknown = Color.Parse("#7A848C"),
        TunActive = Color.Parse("#2E9B3A"),
        TunInactive = Color.Parse("#2962FF"),
    };

    /// <summary>Paper dark: chalk on slate graph paper.</summary>
    public static readonly ThemePalette PaperDark = new()
    {
        Inbound = Color.Parse("#8DB8FF"),
        Outbound = Color.Parse("#FF7F96"),
        DashedOutbound = true,
        GraphGrid = Color.Parse("#66A7B0B8"),
        AxisText = Color.Parse("#A7B0B8"),
        GraphTop = Colors.Transparent,
        GraphBottom = Colors.Transparent,
        SparkLine = Color.Parse("#8DB8FF"),
        SparkBackground = Colors.Transparent,
        RingGreen = Color.Parse("#E4E1D6"),
        RingRed = Color.Parse("#FF8A80"),
        RingYellow = Color.Parse("#FFE45C"),
        StatusGood = Color.Parse("#7CD992"),
        StatusPending = Color.Parse("#F2C14E"),
        StatusBad = Color.Parse("#FF8A80"),
        LatencyGreat = Color.Parse("#7CD992"),
        LatencyGood = Color.Parse("#D4E157"),
        LatencyFair = Color.Parse("#F2C14E"),
        LatencyPoor = Color.Parse("#FF8A80"),
        LatencyUnknown = Color.Parse("#8C949B"),
        TunActive = Color.Parse("#7CD992"),
        TunInactive = Color.Parse("#E4E1D6"),
        GridMinor = Color.Parse("#222C36"),
        GridMajor = Color.Parse("#2C3944"),
    };
}
