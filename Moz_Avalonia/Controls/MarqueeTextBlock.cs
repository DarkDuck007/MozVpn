using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Moz_Avalonia.Controls;

/// <summary>
/// A single-line TextBlock that, only when its text is wider than the space it gets, scrolls it slowly in a loop
/// (text, a gap, then the text again, so it "rotates" through) with a pause at the start of each pass. Text that
/// fits renders exactly like a TextBlock and never animates. Styles for TextBlock apply.
/// </summary>
public class MarqueeTextBlock : TextBlock
{
    /// <summary>Scroll speed in DIPs per second.</summary>
    private const double Speed = 28;
    /// <summary>Space between the end of the text and its next copy.</summary>
    private const double Gap = 36;
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1.8);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(33);

    private DispatcherTimer? _timer;
    private double _textWidth;
    private double _boxWidth;
    private double _offset;
    private DateTime _phaseStart;
    private bool _attached;

    static MarqueeTextBlock()
    {
        TextWrappingProperty.OverrideDefaultValue<MarqueeTextBlock>(TextWrapping.NoWrap);
        TextTrimmingProperty.OverrideDefaultValue<MarqueeTextBlock>(TextTrimming.None);
        ClipToBoundsProperty.OverrideDefaultValue<MarqueeTextBlock>(true);
    }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    // Bounds is only updated after ArrangeOverride returns, so the arranged width is kept here.
    private bool Overflowing => _textWidth > _boxWidth + 0.5;

    protected override Size MeasureOverride(Size availableSize)
    {
        // Measure the whole line, then ask for no more than is available.
        var full = base.MeasureOverride(new Size(double.PositiveInfinity, availableSize.Height));
        _textWidth = full.Width;
        return new Size(Math.Min(full.Width, availableSize.Width), full.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Lay the text out at its full width (no trimming or wrapping); Render clips to our bounds.
        base.ArrangeOverride(new Size(Math.Max(finalSize.Width, _textWidth), finalSize.Height));
        _boxWidth = finalSize.Width;
        UpdateTimer();
        return finalSize;
    }

    // TextBlock.Render is sealed; it draws the text through this hook, and ClipToBounds clips both copies.
    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (!Overflowing)
        {
            base.RenderTextLayout(context, origin);
            return;
        }

        base.RenderTextLayout(context, origin.WithX(origin.X - _offset));
        base.RenderTextLayout(context, origin.WithX(origin.X + _textWidth + Gap - _offset));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UiActivity.Changed += UpdateTimer;
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        UiActivity.Changed -= UpdateTimer;
        UpdateTimer();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == IsVisibleProperty)
        {
            _offset = 0;
            _phaseStart = DateTime.UtcNow;
            UpdateTimer();
        }
    }

    // The timer runs only while the text overflows and is on screen.
    private void UpdateTimer()
    {
        bool run = _attached && IsEffectivelyVisible && Overflowing && !UiActivity.IsResting;
        if (run && _timer is null)
        {
            _offset = 0;
            _phaseStart = DateTime.UtcNow;
            _timer = new DispatcherTimer(Tick, DispatcherPriority.Render, (_, _) => Step());
            _timer.Start();
        }
        else if (!run && _timer is not null)
        {
            _timer.Stop();
            _timer = null;
            if (_offset != 0)
            {
                _offset = 0;
                InvalidateVisual();
            }
        }
    }

    private void Step()
    {
        var elapsed = DateTime.UtcNow - _phaseStart - Pause;
        if (elapsed <= TimeSpan.Zero) return;
        double cycle = _textWidth + Gap;
        double offset = elapsed.TotalSeconds * Speed;
        if (offset >= cycle)
        {
            // The copy has reached the start: this is the same picture as offset 0. Pause, then go again.
            offset = 0;
            _phaseStart = DateTime.UtcNow;
        }
        _offset = offset;
        InvalidateVisual();
    }
}
