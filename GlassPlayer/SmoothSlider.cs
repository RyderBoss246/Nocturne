using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GlassPlayer;

/// <summary>
/// A forgiving, Spotify-style slider for seeking and volume.
/// - The whole control height is grabbable, not just the thin bar or the dot.
/// - Pressing anywhere jumps there AND starts a drag in one motion.
/// - While dragging it keeps hold of the mouse (capture), so drifting off the bar, or even out of the window, doesn't drop it.
/// - <see cref="UserChanged"/> fires live while dragging; <see cref="UserCommitted"/> fires once when you let go.
/// Setting <see cref="Value"/> from code never raises either event.
/// <see cref="Vertical"/> stands it up (equalizer bands): the bar then fills from 0, and the arrow keys work while it has the focus.
/// </summary>
public sealed class SmoothSlider : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(SmoothSlider), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ThumbBrushProperty = DependencyProperty.Register(
        nameof(ThumbBrush), typeof(Brush), typeof(SmoothSlider), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(SmoothSlider), new FrameworkPropertyMetadata(Frozen(Color.FromArgb(0x38, 255, 255, 255)), FrameworkPropertyMetadataOptions.AffectsRender));
    // 0 = resting, 1 = hovered or dragging; animated briefly so the bar and dot grow smoothly
    static readonly DependencyProperty HoverProperty = DependencyProperty.Register(
        "Hover", typeof(double), typeof(SmoothSlider), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush ThumbBrush { get => (Brush)GetValue(ThumbBrushProperty); set => SetValue(ThumbBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    static readonly Brush ShadowBrush = Frozen(Color.FromArgb(0x55, 0, 0, 0));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    const double BarRest = 5, BarHover = 6.5;    // visible bar thickness (same as before at rest)
    const double DotRest = 6, DotHover = 7.5;    // dot radius
    const double Pad = 8;                        // room at each end so the dot is never clipped

    double val, minimum, maximum = 1;

    public double Minimum { get => minimum; set { minimum = value; Clamp(); } }
    public double Maximum { get => maximum; set { maximum = Math.Max(value, minimum); Clamp(); } }
    public double Value { get => val; set { val = value; Clamp(); } }
    public bool IsDragging { get; private set; }

    /// <summary>Raised continuously while the user drags or clicks (not when code sets <see cref="Value"/>).</summary>
    public event Action<double>? UserChanged;
    /// <summary>Raised once when the user releases the slider, with the final value.</summary>
    public event Action<double>? UserCommitted;

    public SmoothSlider()
    {
        Focusable = false;          // keyboard shortcuts (Space etc.) keep working while you use it
        Height = 30;                // generous grab area; the visible bar stays thin
        SnapsToDevicePixels = true;
    }

    void Clamp()
    {
        double v = Math.Clamp(val, minimum, Math.Max(minimum, maximum));
        if (!double.IsFinite(v)) v = minimum;
        val = v;
        InvalidateVisual();
    }

    bool vertical;
    /// <summary>Upright, with the highest value at the top. Set it before the slider is shown.</summary>
    public bool Vertical { get => vertical; set => Focusable = vertical = value; }

    double Fraction(double v) => maximum > minimum ? (v - minimum) / (maximum - minimum) : 0;
    double TrackLength => Math.Max(1, (vertical ? ActualHeight : ActualWidth) - 2 * Pad);

    double ValueAt(Point p) => minimum + Math.Clamp(((vertical ? ActualHeight - p.Y : p.X) - Pad) / TrackLength, 0, 1) * (maximum - minimum);

    void AnimateHover(double to) =>
        BeginAnimation(HoverProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(120)) { EasingFunction = new QuadraticEase() });

    // ---- mouse ----
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsEnabled) return;
        e.Handled = true;
        IsDragging = true;
        if (vertical) Focus();
        CaptureMouse();                       // keep receiving moves even when the cursor leaves the slider or the window
        AnimateHover(1);
        UpdateFromPoint(e.GetPosition(this)); // jump to the press point immediately
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsDragging) UpdateFromPoint(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsDragging) return;
        e.Handled = true;
        UpdateFromPoint(e.GetPosition(this));
        Finish(commit: true);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (IsDragging) Finish(commit: true); // e.g. Alt+Tab mid-drag: keep where it was dragged to
    }

    protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); AnimateHover(1); }
    protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (!IsDragging) AnimateHover(0); }

    void UpdateFromPoint(Point p)
    {
        double v = ValueAt(p);
        if (v == val) return;
        val = v;
        InvalidateVisual();
        UserChanged?.Invoke(v);
    }

    void Finish(bool commit)
    {
        IsDragging = false;                   // first, so releasing capture below doesn't come back in here
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (!IsMouseOver) AnimateHover(0);
        if (commit) UserCommitted?.Invoke(val);
    }

    /// <summary>Ends a drag without applying it (e.g. the song changed underneath it).</summary>
    public void CancelDrag() { if (IsDragging) Finish(commit: false); }

    // ---- keyboard (upright ones only: the others have shortcuts) ----
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double step = e.Key switch { Key.Up => 1, Key.Down => -1, Key.PageUp => 4, Key.PageDown => -4, _ => 0 };
        if (!vertical || step == 0 || e.KeyboardDevice.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        SetFromUser(val + step * (maximum - minimum) / 48); // half a dB for an equalizer band
    }

    /// <summary>Sets the value as if the user had chosen it (used by accessibility tools).</summary>
    void SetFromUser(double v)
    {
        val = v;
        Clamp();
        UserChanged?.Invoke(val);
        UserCommitted?.Invoke(val);
    }

    // ---- drawing ----
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        // An invisible but hit-testable background: the whole control is the grab area, not just what is drawn.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (vertical) { dc.PushTransform(new MatrixTransform(0, -1, 1, 0, 0, h)); (w, h) = (h, w); } // drawn lying down, then stood up

        double hover = (double)GetValue(HoverProperty);
        double bar = BarRest + (BarHover - BarRest) * hover;
        double dot = DotRest + (DotHover - DotRest) * hover;
        double cy = h / 2, x0 = Pad, tw = TrackLength;
        double xv = x0 + tw * Fraction(val);
        double from = x0 + tw * Fraction(Math.Clamp(0, minimum, Math.Max(minimum, maximum))); // the bar starts at 0
        double r = bar / 2;

        if (!IsEnabled) dc.PushOpacity(0.4);
        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(x0, cy - r, tw, bar), r, r);
        if (Math.Abs(xv - from) > 0.5) dc.DrawRoundedRectangle(Fill, null, new Rect(Math.Min(from, xv), cy - r, Math.Abs(xv - from), bar), r, r);
        dc.DrawEllipse(ShadowBrush, null, new Point(xv, cy + 1), dot + 1.5, dot + 1.5);
        dc.DrawEllipse(ThumbBrush, null, new Point(xv, cy), dot, dot);
        if (!IsEnabled) dc.Pop();
        if (vertical) dc.Pop();
    }

    // ---- accessibility (screen readers, UI automation) ----
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer : FrameworkElementAutomationPeer, IRangeValueProvider
    {
        public Peer(SmoothSlider owner) : base(owner) { }
        SmoothSlider S => (SmoothSlider)Owner;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(SmoothSlider);
        public override object GetPattern(PatternInterface p) => p == PatternInterface.RangeValue ? this : base.GetPattern(p);
        public void SetValue(double v)
        {
            if (!S.IsEnabled) throw new ElementNotEnabledException();
            S.SetFromUser(v);
        }
        public double Value => S.Value;
        public double Minimum => S.Minimum;
        public double Maximum => S.Maximum;
        public bool IsReadOnly => !S.IsEnabled;
        public double LargeChange => (S.Maximum - S.Minimum) / 10;
        public double SmallChange => (S.Maximum - S.Minimum) / (S.vertical ? 48 : 100);
    }
}
