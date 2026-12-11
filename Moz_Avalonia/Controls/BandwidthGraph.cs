using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Moz.App.Core.ViewModels;
using Moz_Avalonia.Theming;

namespace Moz_Avalonia.Controls;

public sealed class BandwidthGraph : Control
{
    // Redraw with the new palette when the theme changes (pens are rebuilt lazily on render).
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ThemeManager.Changed += InvalidateVisual;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ThemeManager.Changed -= InvalidateVisual;
        base.OnDetachedFromVisualTree(e);
    }

    public static readonly StyledProperty<ConnectionViewModel?> ConnectionProperty =
        AvaloniaProperty.Register<BandwidthGraph, ConnectionViewModel?>(nameof(Connection));

    // Pens and brushes for the current theme, rebuilt when it changes (see ThemeManager.Palette).
    private static ThemePalette? _paletteFor;
    private static Pen _inboundPen = null!;
    private static Pen _outboundPen = null!;
    private static Pen _gridPen = null!;
    private static IBrush _axisTextBrush = null!;
    private static IBrush _backgroundBrush = null!;
    private static Typeface _axisTypeface;

    private static void EnsureTheme()
    {
        var p = ThemeManager.Palette;
        if (ReferenceEquals(p, _paletteFor)) return;
        _paletteFor = p;
        _inboundPen = new Pen(new SolidColorBrush(p.Inbound), 2.0, lineJoin: PenLineJoin.Round);
        _outboundPen = new Pen(new SolidColorBrush(p.Outbound), p.DashedOutbound ? 1.8 : 2.0,
            dashStyle: p.DashedOutbound ? new DashStyle([2.8, 2.2], 0) : null, lineJoin: PenLineJoin.Round);
        _gridPen = new Pen(new SolidColorBrush(p.GraphGrid), 1);
        _axisTextBrush = new SolidColorBrush(p.AxisText);
        _backgroundBrush = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = RelativePoint.BottomRight,
            GradientStops = { new GradientStop(p.GraphTop, 0), new GradientStop(p.GraphBottom, 1) }
        };
        var family = ThemeManager.IsPaper && Application.Current?.TryGetResource("MozHandFont", null, out var font) == true && font is FontFamily hand
            ? hand
            : FontFamily.Default;
        _axisTypeface = new Typeface(family, FontStyle.Normal, FontWeight.Normal);
    }

    public ConnectionViewModel? Connection
    {
        get => GetValue(ConnectionProperty);
        set => SetValue(ConnectionProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ConnectionProperty)
        {
            if (change.OldValue is ConnectionViewModel oldConnection) oldConnection.PropertyChanged -= ConnectionChanged;
            if (change.NewValue is ConnectionViewModel newConnection) newConnection.PropertyChanged += ConnectionChanged;
            InvalidateVisual();
        }
    }

    private void ConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.GraphVersion)) InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 4 || Bounds.Height <= 4) return;

        EnsureTheme();
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(_backgroundBrush, bounds, 3);

        double rawMax = Connection is null
            ? 0
            : Connection.InboundHistory.Concat(Connection.OutboundHistory).DefaultIfEmpty().Max();
        double maximum = Math.Max(1024, rawMax);

        const double topPad = 8;
        const double bottomPad = 8;
        const double rightPad = 4;
        const double axisGutter = 56;
        double plotLeft = Math.Min(axisGutter, Bounds.Width * 0.35);
        double plotRight = Math.Max(plotLeft + 4, Bounds.Width - rightPad);
        double plotWidth = plotRight - plotLeft;
        double plotHeight = Math.Max(4, Bounds.Height - topPad - bottomPad);

        // Adaptive Y-axis ticks: 3 labels for compact/mini graphs, 5 for full graphs.
        int divisions = Bounds.Height < 125 ? 2 : 4;
        double fontSize = Bounds.Height < 125 ? 9.0 : 10.0;

        for (int i = 0; i <= divisions; i++)
        {
            double frac = (double)i / divisions; // 0 = top (max), 1 = bottom (0)
            double y = topPad + frac * plotHeight;
            double value = maximum * (1.0 - frac);

            if (i > 0 && i < divisions)
            {
                context.DrawLine(_gridPen, new Point(plotLeft, y), new Point(plotRight, y));
            }

            string label = FormatRate(value);
            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                _axisTypeface,
                fontSize,
                _axisTextBrush);

            double textX = Math.Max(3, plotLeft - ft.Width - 6);
            double textY = Math.Clamp(y - ft.Height / 2.0, 1, Math.Max(1, Bounds.Height - ft.Height - 1));
            context.DrawText(ft, new Point(textX, textY));
        }

        // Subtle vertical axis separator
        context.DrawLine(_gridPen, new Point(plotLeft, topPad), new Point(plotLeft, Bounds.Height - bottomPad));

        if (Connection is null) return;
        DrawSeries(context, Connection.InboundHistory, maximum, _inboundPen, plotLeft, plotWidth, topPad, plotHeight);
        DrawSeries(context, Connection.OutboundHistory, maximum, _outboundPen, plotLeft, plotWidth, topPad, plotHeight);
    }

    private static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond < 1) return "0 B/s";
        if (bytesPerSecond < 1024) return $"{Math.Round(bytesPerSecond):0} B/s";
        double kb = bytesPerSecond / 1024.0;
        if (kb < 1024) return $"{Math.Round(kb, 1):0.#} KB/s";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{Math.Round(mb, 1):0.#} MB/s";
        double gb = mb / 1024.0;
        return $"{Math.Round(gb, 1):0.#} GB/s";
    }

    private static void DrawSeries(
        DrawingContext context,
        IReadOnlyList<double> values,
        double maximum,
        Pen pen,
        double plotLeft,
        double plotWidth,
        double topPad,
        double plotHeight)
    {
        if (values.Count < 2) return;
        double step = plotWidth / Math.Max(89, values.Count - 1);
        double plotRight = plotLeft + plotWidth;
        double plotBottom = topPad + plotHeight;

        // One polyline per series (a dashed pen then dashes evenly instead of restarting on every segment).
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            bool started = false;
            for (int i = 1; i < values.Count; i++)
            {
                double x1 = plotRight - (values.Count - i) * step;
                double x0 = x1 - step;
                if (x1 < plotLeft) continue;
                if (x0 < plotLeft) x0 = plotLeft;

                double y1 = plotBottom - Math.Clamp(values[i] / maximum, 0, 1) * plotHeight;
                if (!started)
                {
                    double y0 = plotBottom - Math.Clamp(values[i - 1] / maximum, 0, 1) * plotHeight;
                    g.BeginFigure(new Point(x0, y0), false);
                    started = true;
                }
                g.LineTo(new Point(x1, y1));
            }
            if (started) g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}
