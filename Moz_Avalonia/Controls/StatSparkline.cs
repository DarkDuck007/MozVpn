using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Moz.App.Core.Models;
using Moz_Avalonia.Theming;

namespace Moz_Avalonia.Controls;

public sealed class StatSparkline : Control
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

    public static readonly StyledProperty<StatItem?> StatProperty =
        AvaloniaProperty.Register<StatSparkline, StatItem?>(nameof(Stat));

    private static ThemePalette? _paletteFor;
    private static Pen _linePen = null!;
    private static IBrush _backgroundBrush = null!;

    public StatItem? Stat
    {
        get => GetValue(StatProperty);
        set => SetValue(StatProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != StatProperty) return;
        if (change.OldValue is StatItem oldItem) oldItem.PropertyChanged -= StatChanged;
        if (change.NewValue is StatItem newItem) newItem.PropertyChanged += StatChanged;
        InvalidateVisual();
    }

    private void StatChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StatItem.GraphVersion)) InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var palette = ThemeManager.Palette;
        if (!ReferenceEquals(palette, _paletteFor))
        {
            _paletteFor = palette;
            _linePen = new Pen(new SolidColorBrush(palette.SparkLine), 1.5);
            _backgroundBrush = new SolidColorBrush(palette.SparkBackground);
        }
        context.FillRectangle(_backgroundBrush, new Rect(Bounds.Size), 2);
        if (Stat?.History is not { Count: >= 2 } values) return;

        var minimum = values.Min();
        var range = Math.Max(1, values.Max() - minimum);
        var step = Bounds.Width / Math.Max(59, values.Count - 1);
        for (var i = 1; i < values.Count; i++)
        {
            var x1 = Bounds.Width - (values.Count - i) * step;
            var x0 = x1 - step;
            var y0 = Bounds.Height - (values[i - 1] - minimum) / range * (Bounds.Height - 6) - 3;
            var y1 = Bounds.Height - (values[i] - minimum) / range * (Bounds.Height - 6) - 3;
            context.DrawLine(_linePen, new Point(x0, y0), new Point(x1, y1));
        }
    }
}
