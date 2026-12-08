using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Moz_Avalonia.Controls;

/// <summary>What an <see cref="ActivityRing"/> is telling the user. Each value has its own colors in <see cref="RingPalette"/>.</summary>
public enum RingActivity
{
    /// <summary>Nothing in progress: the ring fades out.</summary>
    None,

    /// <summary>A connection is being established: a green comet with no visible track.</summary>
    Connecting,

    /// <summary>The Moz connection is up while something slow runs on top of it (tunnel restart, TUN switch…): yellow on green.</summary>
    Working,

    /// <summary>The Moz connection dropped and is being re-established: yellow on red.</summary>
    Reconnecting,
}

/// <summary>Track and arc colors per <see cref="RingActivity"/>. Change them here to restyle every ring at once.</summary>
public static class RingPalette
{
    public static readonly Color Green = Color.Parse("#34C759");
    public static readonly Color Red = Color.Parse("#FF5A5A");
    public static readonly Color Yellow = Color.Parse("#FFC736");

    /// <summary>A transparent track draws only the comet, so the ring blends into whatever is behind it.</summary>
    public static (Color Track, Color Arc) For(RingActivity activity) => activity switch
    {
        RingActivity.Connecting => (Colors.Transparent, Green),
        RingActivity.Working => (Green, Yellow),
        RingActivity.Reconnecting => (Red, Yellow),
        _ => (Colors.Transparent, Colors.Transparent),
    };
}

/// <summary>
/// A circular track with a rotating "comet" arc (bright head, fading tail). Set <see cref="Activity"/> for the
/// standard meanings and colors, or override <see cref="TrackColor"/> / <see cref="ArcColor"/> for a one-off look.
/// It only draws frames while visible and active (fading in and out over <see cref="FadeDuration"/>), and never takes
/// input, so it can be laid over a button.
/// </summary>
public sealed class ActivityRing : Control
{
    public static readonly StyledProperty<RingActivity> ActivityProperty =
        AvaloniaProperty.Register<ActivityRing, RingActivity>(nameof(Activity));

    public static readonly StyledProperty<Color?> TrackColorProperty =
        AvaloniaProperty.Register<ActivityRing, Color?>(nameof(TrackColor));

    public static readonly StyledProperty<Color?> ArcColorProperty =
        AvaloniaProperty.Register<ActivityRing, Color?>(nameof(ArcColor));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<ActivityRing, double>(nameof(StrokeThickness), 4);

    /// <summary>Length of the comet in degrees, head to end of tail.</summary>
    public static readonly StyledProperty<double> SweepAngleProperty =
        AvaloniaProperty.Register<ActivityRing, double>(nameof(SweepAngle), 140);

    /// <summary>Time for one full revolution.</summary>
    public static readonly StyledProperty<TimeSpan> PeriodProperty =
        AvaloniaProperty.Register<ActivityRing, TimeSpan>(nameof(Period), TimeSpan.FromSeconds(1.2));

    public static readonly StyledProperty<TimeSpan> FadeDurationProperty =
        AvaloniaProperty.Register<ActivityRing, TimeSpan>(nameof(FadeDuration), TimeSpan.FromMilliseconds(250));

    /// <summary>Opacity of the track ring (the arc is always drawn at full strength).</summary>
    public static readonly StyledProperty<double> TrackOpacityProperty =
        AvaloniaProperty.Register<ActivityRing, double>(nameof(TrackOpacity), 0.55);

    private const int TailSegments = 28;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastFrame;
    private double _angle;          // degrees, head position, 0 = 12 o'clock, clockwise
    private double _presence;       // 0..1 fade factor
    private bool _frameRequested;
    private RingActivity _shownActivity; // keeps colors during the fade-out after Activity went to None
    private Pen[]? _tailPens;
    private Pen? _trackPen;

    static ActivityRing()
    {
        AffectsRender<ActivityRing>(TrackColorProperty, ArcColorProperty, StrokeThicknessProperty, SweepAngleProperty, TrackOpacityProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<ActivityRing>(false);
    }

    public RingActivity Activity
    {
        get => GetValue(ActivityProperty);
        set => SetValue(ActivityProperty, value);
    }

    public Color? TrackColor
    {
        get => GetValue(TrackColorProperty);
        set => SetValue(TrackColorProperty, value);
    }

    public Color? ArcColor
    {
        get => GetValue(ArcColorProperty);
        set => SetValue(ArcColorProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public double SweepAngle
    {
        get => GetValue(SweepAngleProperty);
        set => SetValue(SweepAngleProperty, value);
    }

    public TimeSpan Period
    {
        get => GetValue(PeriodProperty);
        set => SetValue(PeriodProperty, value);
    }

    public TimeSpan FadeDuration
    {
        get => GetValue(FadeDurationProperty);
        set => SetValue(FadeDurationProperty, value);
    }

    public double TrackOpacity
    {
        get => GetValue(TrackOpacityProperty);
        set => SetValue(TrackOpacityProperty, value);
    }

    /// <summary>True while the ring is visible or fading.</summary>
    public bool IsSpinning => Activity != RingActivity.None || _presence > 0;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActivityProperty)
        {
            if (Activity != RingActivity.None)
                _shownActivity = Activity;
            InvalidatePens();
            EnsureAnimating();
        }
        else if (change.Property == TrackColorProperty || change.Property == ArcColorProperty ||
                 change.Property == StrokeThicknessProperty || change.Property == TrackOpacityProperty)
        {
            InvalidatePens();
        }
        else if (change.Property == IsVisibleProperty)
        {
            EnsureAnimating();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EnsureAnimating();
    }

    private void EnsureAnimating()
    {
        if (_frameRequested || !IsSpinning || !IsEffectivelyVisible)
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null)
            return;
        _frameRequested = true;
        _lastFrame = _clock.Elapsed;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan _)
    {
        _frameRequested = false;
        var now = _clock.Elapsed;
        double dt = Math.Clamp((now - _lastFrame).TotalSeconds, 0, 0.1); // no jump after the window was hidden
        _lastFrame = now;

        double period = Math.Max(0.1, Period.TotalSeconds);
        _angle = (_angle + dt / period * 360) % 360;

        double fade = Math.Max(0.01, FadeDuration.TotalSeconds);
        double target = Activity != RingActivity.None ? 1 : 0;
        _presence = target > _presence ? Math.Min(1, _presence + dt / fade) : Math.Max(0, _presence - dt / fade);

        InvalidateVisual();
        EnsureAnimating();
    }

    private void InvalidatePens()
    {
        _tailPens = null;
        _trackPen = null;
        InvalidateVisual();
    }

    private void BuildPens()
    {
        var (paletteTrack, paletteArc) = RingPalette.For(_shownActivity);
        var track = TrackColor ?? paletteTrack;
        var arc = ArcColor ?? paletteArc;
        double thickness = Math.Max(0.5, StrokeThickness);

        _trackPen = track.A == 0 || TrackOpacity <= 0 ? null : new Pen(new SolidColorBrush(track, TrackOpacity), thickness);
        _tailPens = new Pen[TailSegments];
        for (int i = 0; i < TailSegments; i++)
        {
            // i = 0 is the head. A 1.6-power falloff keeps the head bright and the tail visible but soft.
            double t = 1 - (double)i / TailSegments;
            _tailPens[i] = new Pen(new SolidColorBrush(arc, Math.Pow(t, 1.6)), thickness, lineCap: i == 0 ? PenLineCap.Round : PenLineCap.Flat);
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        EnsureAnimating(); // resumes if Activity changed while the window was hidden (tray)
        if (_presence <= 0)
            return;
        if (_tailPens is null)
            BuildPens();

        double thickness = Math.Max(0.5, StrokeThickness);
        double radius = (Math.Min(Bounds.Width, Bounds.Height) - thickness) / 2;
        if (radius <= 0)
            return;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);

        using (context.PushOpacity(_presence))
        {
            if (_trackPen is not null) // transparent track: comet only
                context.DrawEllipse(null, _trackPen, center, radius, radius);

            double sweep = Math.Clamp(SweepAngle, 10, 350);
            double step = sweep / TailSegments;
            // Draw tail first so the head paints on top.
            for (int i = TailSegments - 1; i >= 0; i--)
            {
                double end = _angle - i * step;
                double start = end - step * 1.15; // slight overlap hides seams between segments
                DrawArc(context, _tailPens![i], center, radius, start, end);
            }
        }
    }

    private static void DrawArc(DrawingContext context, Pen pen, Point center, double radius, double fromDeg, double toDeg)
    {
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(PointOn(center, radius, fromDeg), false);
            g.ArcTo(PointOn(center, radius, toDeg), new Size(radius, radius), 0, (toDeg - fromDeg) > 180, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    private static Point PointOn(Point center, double radius, double degrees)
    {
        double rad = (degrees - 90) * Math.PI / 180; // 0° = 12 o'clock
        return new Point(center.X + radius * Math.Cos(rad), center.Y + radius * Math.Sin(rad));
    }
}
