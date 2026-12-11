using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Moz_Avalonia.Theming;

namespace Moz_Avalonia.Controls;

/// <summary>
/// The Paper theme's graph-paper coordinate system. Every surface and outline uses "content coordinates": the
/// position in the window with every ancestor ScrollViewer's offset added back. So the grid in a scrolled page moves
/// with its content, and outlines inside that page stay on the lines it draws; at zero scroll every surface's grid
/// continues the window's.
/// </summary>
public static class PaperGrid
{
    /// <summary>Minor cell in DIPs (the design's "cell"); every <see cref="MajorEvery"/>th line is a major line.</summary>
    public const double Cell = 5;
    public const int MajorEvery = 5;

    public static Point ContentOrigin(Visual visual)
    {
        if (TopLevel.GetTopLevel(visual) is not { } top) return default;
        var point = visual.TranslatePoint(default, top) ?? default;
        for (var ancestor = visual.GetVisualParent(); ancestor is not null; ancestor = ancestor.GetVisualParent())
        {
            if (ancestor is ScrollViewer scroll)
                point += scroll.Offset;
        }
        return point;
    }

    public static double Scale(Visual visual) => TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1;

    /// <summary>A local coordinate moved onto the nearest device pixel (layout rounding keeps control origins there).</summary>
    public static double Align(double value, double scale) => Math.Round(value * scale) / scale;

    /// <summary>A length of at least one device pixel, in whole device pixels.</summary>
    public static double PixelLength(double length, double scale) => Math.Max(1, Math.Round(length * scale)) / scale;

    /// <summary>
    /// The outline for a control of the given size: the outermost grid lines that lie fully inside it (never outside,
    /// where a clipping parent would cut the stroke), as local, pixel-aligned positions of each line's start.
    /// Returns null when fewer than two cells fit.
    /// </summary>
    public static (double Left, double Top, double Right, double Bottom)? InnerLines(Size size, Point origin, double scale)
    {
        double line = PixelLength(1, scale);
        double left = Math.Max(0, Align(Math.Ceiling(origin.X / Cell) * Cell - origin.X, scale));
        double top = Math.Max(0, Align(Math.Ceiling(origin.Y / Cell) * Cell - origin.Y, scale));
        double right = Math.Min(size.Width - line, Align(Math.Floor((origin.X + size.Width - line) / Cell) * Cell - origin.X, scale));
        double bottom = Math.Min(size.Height - line, Align(Math.Floor((origin.Y + size.Height - line) / Cell) * Cell - origin.Y, scale));
        if (right - left < 2 * Cell - 0.01 || bottom - top < 2 * Cell - 0.01) return null;
        return (left, top, right, bottom);
    }
}

/// <summary>
/// A <see cref="Decorator"/> with <see cref="Border"/>'s look properties (shared property identities, so styles
/// written for <c>Border.card</c> etc. apply: <see cref="StyleKeyOverride"/> is Border). Avalonia's Border.Render is
/// sealed, hence this base rather than a Border subclass. Layout matches Border: border thickness plus padding.
/// </summary>
public abstract class PaperDecorator : Decorator
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty = Border.BackgroundProperty.AddOwner<PaperDecorator>();
    public static readonly StyledProperty<IBrush?> BorderBrushProperty = Border.BorderBrushProperty.AddOwner<PaperDecorator>();
    public static readonly StyledProperty<Thickness> BorderThicknessProperty = Border.BorderThicknessProperty.AddOwner<PaperDecorator>();
    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner<PaperDecorator>();

    static PaperDecorator()
    {
        AffectsRender<PaperDecorator>(BackgroundProperty, BorderBrushProperty, BorderThicknessProperty, CornerRadiusProperty);
        AffectsMeasure<PaperDecorator>(BorderThicknessProperty);
    }

    protected PaperDecorator() => Watch = new PaperWatch(this);

    internal PaperWatch Watch { get; }

    protected override Type StyleKeyOverride => typeof(Border);

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public IBrush? BorderBrush
    {
        get => GetValue(BorderBrushProperty);
        set => SetValue(BorderBrushProperty, value);
    }

    public Thickness BorderThickness
    {
        get => GetValue(BorderThicknessProperty);
        set => SetValue(BorderThicknessProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        LayoutHelper.MeasureChild(Child, availableSize, Padding, BorderThickness);

    protected override Size ArrangeOverride(Size finalSize) =>
        LayoutHelper.ArrangeChild(Child, finalSize, Padding, BorderThickness);

    protected double UniformThickness =>
        Math.Max(BorderThickness.Left, Math.Max(BorderThickness.Top, Math.Max(BorderThickness.Right, BorderThickness.Bottom)));

    /// <summary>What a plain Border draws: background and a uniform border inside the bounds.</summary>
    protected void RenderPlain(DrawingContext context)
    {
        double thickness = UniformThickness;
        var rect = new Rect(Bounds.Size).Deflate(thickness / 2);
        var pen = thickness > 0 && BorderBrush is { } brush ? new Pen(brush, thickness) : null;
        double radius = CornerRadius.TopLeft;
        if (Background is null && pen is null) return;
        context.DrawRectangle(Background, pen, rect, radius, radius);
    }
}

/// <summary>
/// A page background. Classic: a plain Border. Paper: the background brush plus graph-paper lines in content
/// coordinates, so they scroll with the page when this sits inside a ScrollViewer.
/// </summary>
public class GridSurface : PaperDecorator
{
    public override void Render(DrawingContext context)
    {
        if (!ThemeManager.IsPaper)
        {
            RenderPlain(context);
            return;
        }

        var size = Bounds.Size;
        if (Background is { } background)
            context.FillRectangle(background, new Rect(size));

        var palette = ThemeManager.Palette;
        var minor = new SolidColorBrush(palette.GridMinor);
        var major = new SolidColorBrush(palette.GridMajor);
        var origin = Watch.Origin = PaperGrid.ContentOrigin(this);
        double scale = PaperGrid.Scale(this);
        DrawLines(context, origin.X, size.Width, size.Height, vertical: true, minor, major, scale);
        DrawLines(context, origin.Y, size.Height, size.Width, vertical: false, minor, major, scale);
    }

    // Lines start on whole device pixels and are whole pixels wide, so they stay crisp at any scaling and outlines
    // (GridBorder, which aligns the same way) cover them exactly.
    private static void DrawLines(DrawingContext context, double origin, double extent, double length, bool vertical,
        IBrush minor, IBrush major, double scale)
    {
        const double c = PaperGrid.Cell;
        double width = PaperGrid.PixelLength(1, scale);
        // Minor lines first so major lines paint over the crossings.
        for (int pass = 0; pass < 2; pass++)
        {
            for (long index = (long)Math.Ceiling(origin / c); ; index++)
            {
                double at = PaperGrid.Align(index * c - origin, scale);
                if (at > extent) break;
                bool isMajor = index % PaperGrid.MajorEvery == 0;
                if (isMajor != (pass == 1)) continue;
                context.FillRectangle(isMajor ? major : minor, vertical ? new Rect(at, 0, width, length) : new Rect(0, at, length, width));
            }
        }
    }
}

/// <summary>
/// A Border whose outline, in the Paper theme, lies on the graph-paper lines: the outermost grid lines that fit fully
/// inside its layout bounds (layout itself is unchanged), each stroke covering its line and running inward, with the
/// theme's rounded corners. Snapping inward keeps the whole stroke visible under clipping parents. Classic draws it
/// like a normal Border. Existing <c>Border.card</c> styles apply.
/// </summary>
public class GridBorder : PaperDecorator
{
    public override void Render(DrawingContext context)
    {
        if (!ThemeManager.IsPaper)
        {
            RenderPlain(context);
            return;
        }

        var origin = Watch.Origin = PaperGrid.ContentOrigin(this);
        double scale = PaperGrid.Scale(this);
        if (PaperGrid.InnerLines(Bounds.Size, origin, scale) is not var (left, top, right, bottom))
        {
            RenderPlain(context);
            return;
        }

        double thickness = UniformThickness > 0 ? PaperGrid.PixelLength(UniformThickness, scale) : 0;
        double line = PaperGrid.PixelLength(1, scale);
        double half = thickness / 2;
        // Outer edge on the first line's start (left/top) and on the last line's end (right/bottom).
        var outline = new Rect(left + half, top + half,
            Math.Max(0, right + line - left - thickness), Math.Max(0, bottom + line - top - thickness));
        double radius = CornerRadius.TopLeft;
        var pen = thickness > 0 && BorderBrush is { } brush ? new Pen(brush, thickness) : null;
        if (Background is null && pen is null) return;
        context.DrawRectangle(Background, pen, outline, radius, radius);
    }
}

/// <summary>
/// Keeps a grid-aware control in step: re-renders when the theme changes or when layout moves it relative to the
/// grid (scrolling does not, by construction). It only listens to layout while the Paper theme is active.
/// </summary>
internal sealed class PaperWatch
{
    private readonly Control _owner;
    private bool _attached;
    private bool _listening;

    public PaperWatch(Control owner)
    {
        _owner = owner;
        owner.AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            ThemeManager.Changed += OnThemeChanged;
            Update();
        };
        owner.DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            ThemeManager.Changed -= OnThemeChanged;
            Update();
        };
    }

    public Point Origin { get; set; }

    private void OnThemeChanged()
    {
        Update();
        _owner.InvalidateVisual();
    }

    private void Update()
    {
        bool listen = _attached && ThemeManager.IsPaper;
        if (listen == _listening) return;
        _listening = listen;
        if (listen) _owner.LayoutUpdated += OnLayoutUpdated;
        else _owner.LayoutUpdated -= OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        var origin = PaperGrid.ContentOrigin(_owner);
        if (origin == Origin) return;
        Origin = origin;
        _owner.InvalidateVisual();
    }
}
