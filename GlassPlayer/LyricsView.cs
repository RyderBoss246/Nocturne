using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace GlassPlayer;

/// <summary>
/// Lyrics that follow the song. The current line lights up (word by word when the timing is known), the view glides
/// to keep it in focus, a click on a line jumps the song there, and scrolling by hand pauses the follow for a few
/// seconds. Breaks in the singing show three dots that fill up until the voice comes back.
/// It only animates while it's on screen and the song is playing.
/// </summary>
public sealed class LyricsView : Grid
{
    const double Dim = 0.36, Hover = 0.75, FocusAt = 0.38; // line opacity: not current / under the mouse; where the current line sits (share of the height)
    const int Lead = 350;      // a line lights up this long before it's sung, so your eyes get there in time
    const double Edge = 0.12;  // softness of the edge between sung and unsung parts of a word
    static readonly Brush White = Frozen(Colors.White);
    static readonly Color Unsung = Color.FromArgb(0x5C, 0xFF, 0xFF, 0xFF);

    /// <summary>Font size of the lyric lines.</summary>
    public double LineSize { get; set; } = 20;
    /// <summary>Playback speed, so word timing keeps pace between position updates.</summary>
    public double Rate { get; set; } = 1;
    /// <summary>A line was clicked: jump the song to this position (ms).</summary>
    public event Action<long>? SeekRequested;
    public event Action? RetryRequested;

    sealed class Row
    {
        public int Start, End = -1;
        public FrameworkElement El = null!;
        public TextBlock? Text;
        public LyricLine? Line;
        public Run[]? Runs;                    // one per timed word
        public LinearGradientBrush[]? Fills;   // while current: how much of each word has been sung
        public double[]? Shown;                // last fill per word, so unchanged words aren't touched
        public Ellipse[]? Dots;                // an instrumental break
        public bool Interlude => Dots != null;
        public int ActivateAt => Interlude ? Start : Start - Lead;
    }

    readonly ScrollViewer sv = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    readonly StackPanel panel = new();
    readonly StackPanel msg = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 30) };
    readonly TextBlock msgTitle = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Opacity = .8 };
    readonly TextBlock msgDetail = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = .55, Margin = new Thickness(0, 6, 0, 0) };
    readonly Button retry, follow;
    readonly List<Row> rows = new();
    bool synced;
    int active = -1;

    public LyricsView()
    {
        ClipToBounds = true;
        sv.Content = panel;
        sv.OpacityMask = EdgeFade; // lines fade out at the top and bottom edges instead of being cut off
        sv.Background = Brushes.Transparent; // so the fade spans the whole view, not just wherever text happens to be
        Children.Add(sv);
        retry = Pill("Try again", "Load the lyrics again");
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        retry.Margin = new Thickness(0, 14, 0, 0);
        retry.Click += (_, _) => RetryRequested?.Invoke();
        msg.Children.Add(msgTitle); msg.Children.Add(msgDetail); msg.Children.Add(retry);
        Children.Add(msg);
        follow = Pill("↓  Back to the current line", "Follow the song again");
        follow.HorizontalAlignment = HorizontalAlignment.Center;
        follow.VerticalAlignment = VerticalAlignment.Bottom;
        follow.Margin = new Thickness(0, 0, 0, 14);
        follow.Visibility = Visibility.Collapsed;
        follow.Click += (_, _) => ResumeFollow();
        Children.Add(follow);
        AutomationProperties.SetName(this, "Lyrics");

        sv.SizeChanged += (_, _) =>
        {
            // room above the first line and below the last, so every line can sit at the focus point
            double h = sv.ActualHeight;
            panel.Margin = new Thickness(0, h * FocusAt, 0, h * (1 - FocusAt));
            if (synced) Dispatcher.BeginInvoke(() => ScrollTo(active, false), DispatcherPriority.Loaded);
        };
        sv.PreviewMouseWheel += OnWheel;
        sv.ScrollChanged += (_, e) =>
        {
            // scrolled by something other than this view (keyboard, touch, a screen reader): stop following for a while
            if (e.VerticalChange == 0 || e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0) return; // layout, not a scroll
            if (Math.Abs(e.VerticalOffset - expectOffset) < 1) return;                                       // our own glide
            if (synced) { scrolling = false; PauseFollow(); }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && synced) Dispatcher.BeginInvoke(() => ScrollTo(active, false), DispatcherPriority.Loaded);
            Pump();
        };
        ShowMessage("Play a song to see its lyrics here.");
    }

    // screen readers see the lyrics as one group of lines (the current one is marked "current")
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    sealed class Peer(LyricsView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(LyricsView);
    }

    /// <summary>The line being sung now (for the visualizer), or null.</summary>
    public string? CurrentText => active >= 0 && active < rows.Count ? rows[active].Line?.Text : null;

    // ---- content ----

    public void ShowMessage(string title, string? detail = null, bool canRetry = false)
    {
        Reset();
        msgTitle.Text = title;
        msgTitle.FontSize = Math.Max(14, LineSize * 0.8);
        msgDetail.Text = detail ?? "";
        msgDetail.Visibility = detail == null ? Visibility.Collapsed : Visibility.Visible;
        retry.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        msg.Visibility = Visibility.Visible;
        sv.Visibility = Visibility.Collapsed;
    }

    public void SetLyrics(LyricsResult r)
    {
        Reset();
        msg.Visibility = Visibility.Collapsed;
        sv.Visibility = Visibility.Visible;
        if (!r.Synced) { BuildPlain(r); return; }
        synced = true;
        var lines = r.Lines;
        int first = lines.FindIndex(l => l.Text.Length > 0);
        if (first >= 0 && lines[first].Ms >= 5000) AddBreak(0, lines[first].Ms); // the intro
        for (int i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            int next = i + 1 < lines.Count ? lines[i + 1].Ms : -1;
            if (l.Text.Length == 0)
            {
                // an empty line marks a pause in the singing; worth showing when it's long
                if (i > first && next > 0 && next - l.Ms >= 4000) AddBreak(l.Ms, next);
                continue;
            }
            AddLine(l);
            if (l.End > l.Ms && next > 0 && next - l.End >= 5000) AddBreak(l.End, next); // word timing knows when the line ends
        }
        panel.Children.Add(Footer(r.Kind == LyricsKind.WordSynced ? "word-synced lyrics · lrclib.net" : "lyrics · lrclib.net"));
        ScrollSelf(0);
    }

    void Reset()
    {
        foreach (var r in rows) if (r.Text != null) r.Text.BeginAnimation(OpacityProperty, null);
        rows.Clear();
        panel.Children.Clear();
        active = -1;
        synced = false;
        scrolling = false;
        followPausedUntil = default;
        follow.Visibility = Visibility.Collapsed;
        Pump();
    }

    void BuildPlain(LyricsResult r)
    {
        double size = Math.Round(LineSize * 0.82);
        panel.Children.Add(new TextBlock
        {
            Text = r.Note ?? "These lyrics aren't time-synced, so they don't follow the song.",
            FontSize = 12, Opacity = .6, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 8, size),
        });
        foreach (var l in r.Lines)
        {
            if (l.Text.Length == 0) { panel.Children.Add(new Border { Height = size * 0.7 }); continue; }
            var tb = new TextBlock { FontSize = size, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = White, Opacity = .85, Margin = new Thickness(8, 3, 8, 3) };
            tb.Inlines.Add(new Run(l.Text));
            if (l.Extra != null) { tb.Inlines.Add(new LineBreak()); tb.Inlines.Add(new Run(l.Extra) { FontSize = size * 0.75, FontWeight = FontWeights.Normal }); }
            panel.Children.Add(tb);
        }
        panel.Children.Add(Footer("lyrics · lrclib.net"));
        Dispatcher.BeginInvoke(() => ScrollSelf(panel.Margin.Top - sv.ActualHeight * 0.1), DispatcherPriority.Loaded); // start at the top, just below the edge fade
    }

    void AddLine(LyricLine l)
    {
        var row = new Row { Start = l.Ms, End = l.End, Line = l };
        var tb = new TextBlock
        {
            FontSize = LineSize, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Foreground = White,
            Opacity = Dim, LineHeight = Math.Round(LineSize * 1.22), LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        if (l.Words is { Count: > 0 } ws)
        {
            row.Runs = ws.Select(w => new Run(w.Text)).ToArray();
            tb.Inlines.AddRange(row.Runs);
        }
        else tb.Inlines.Add(new Run(l.Text));
        if (l.Extra != null)
        {
            tb.Inlines.Add(new LineBreak());
            tb.Inlines.Add(new Run(l.Extra) { FontSize = LineSize * 0.68, FontWeight = FontWeights.SemiBold });
        }
        var b = new Button
        {
            Template = LineTemplate, FocusVisualStyle = FocusRing, Content = tb, Cursor = Cursors.Hand,
            Padding = new Thickness(8, LineSize * 0.3, 8, LineSize * 0.3), HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(b, l.Extra == null ? l.Text : l.Text + " / " + l.Extra);
        AutomationProperties.SetHelpText(b, "Jump to " + Fmt(l.Ms));
        b.Click += (_, _) => { ResumeFollow(); SeekRequested?.Invoke(Math.Max(0, l.Ms - 250)); };
        b.MouseEnter += (_, _) => { if (Current != row) Fade(tb, Hover, 140); };
        b.MouseLeave += (_, _) => { if (Current != row) Fade(tb, Dim, 260); };
        row.El = b;
        row.Text = tb;
        rows.Add(row);
        panel.Children.Add(b);
    }

    void AddBreak(int from, int to)
    {
        double d = Math.Round(LineSize * 0.42);
        var dots = Enumerable.Range(0, 3).Select(_ => new Ellipse { Width = d, Height = d, Fill = White, Opacity = .3, Margin = new Thickness(0, 0, d * .7, 0) }).ToArray();
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, LineSize * 0.5, 8, LineSize * 0.5) };
        foreach (var e in dots) sp.Children.Add(e);
        AutomationProperties.SetName(sp, "Instrumental break");
        rows.Add(new Row { Start = from, End = to, El = sp, Dots = dots });
        panel.Children.Add(sp);
    }

    static TextBlock Footer(string text) => new() { Text = text, FontSize = 11, Opacity = .55, Margin = new Thickness(8, 22, 8, 0) }; // .55: still quiet, but readable

    // ---- following the song ----

    long basePos, lastFill;
    bool playing;
    readonly Stopwatch clock = new();
    Row? Current => active >= 0 && active < rows.Count ? rows[active] : null;

    /// <summary>The window's 4-times-a-second update: where the song is, and whether it's playing.</summary>
    public void Update(long pos, bool isPlaying)
    {
        basePos = pos;
        clock.Restart();
        playing = isPlaying;
        if (!synced || rows.Count == 0) return;
        int idx = Find(pos);
        if (idx != active) SetActive(idx, IsVisible);
        if (followPausedUntil != default && DateTime.UtcNow >= followPausedUntil) ResumeFollow();
        Pump();
    }

    long Now() => playing ? basePos + (long)(clock.ElapsedMilliseconds * Rate) : basePos;

    int Find(long t)
    {
        int i = -1;
        for (int k = 0; k < rows.Count && rows[k].ActivateAt <= t; k++) i = k;
        return i;
    }

    void SetActive(int idx, bool animate)
    {
        if (Current is { } old) Deactivate(old, animate);
        active = idx;
        if (Current is { } now) Activate(now, animate);
        if (followPausedUntil == default) ScrollTo(idx, animate);
    }

    void Activate(Row r, bool animate)
    {
        if (r.Text != null)
        {
            Set(r.Text, 1, animate ? 220 : 0);
            AutomationProperties.SetItemStatus(r.El, "current");
            if (r.Runs != null)
            {
                r.Fills = new LinearGradientBrush[r.Runs.Length];
                r.Shown = new double[r.Runs.Length];
                for (int i = 0; i < r.Runs.Length; i++)
                {
                    var g = new LinearGradientBrush { StartPoint = new Point(0, .5), EndPoint = new Point(1, .5) };
                    g.GradientStops.Add(new GradientStop(Colors.White, -Edge));
                    g.GradientStops.Add(new GradientStop(Unsung, Edge));
                    r.Fills[i] = g;
                    r.Shown[i] = -1;
                    r.Runs[i].Foreground = g;
                }
                lastFill = long.MinValue;
                Fill(r, Now());
            }
        }
        else Dots(r, Now());
    }

    void Deactivate(Row r, bool animate)
    {
        if (r.Text != null)
        {
            bool hover = r.El.IsMouseOver;
            Set(r.Text, hover ? Hover : Dim, animate ? 420 : 0);
            AutomationProperties.SetItemStatus(r.El, "");
            if (r.Runs != null) foreach (var run in r.Runs) run.ClearValue(TextElement.ForegroundProperty);
            r.Fills = null; r.Shown = null;
        }
        else if (r.Dots != null) foreach (var d in r.Dots) Set(d, .3, animate ? 300 : 0);
    }

    /// <summary>Lights each word as far as it has been sung, with a soft edge that sweeps through it.</summary>
    void Fill(Row r, long t)
    {
        if (r.Fills == null || r.Shown == null || r.Line?.Words is not { } ws) return;
        // between the window's updates the clock is estimated; never let the light step back a little (only a real seek moves it back)
        if (t < lastFill && lastFill - t < 600) t = lastFill;
        lastFill = t;
        for (int i = 0; i < ws.Count && i < r.Fills.Length; i++)
        {
            var w = ws[i];
            double p = Math.Clamp((t - w.Start) / (double)Math.Max(1, w.End - w.Start), 0, 1);
            if (Math.Abs(p - r.Shown[i]) < 0.004) continue;
            r.Shown[i] = p;
            double at = -Edge + p * (1 + 2 * Edge);
            r.Fills[i].GradientStops[0].Offset = at - Edge;
            r.Fills[i].GradientStops[1].Offset = at + Edge;
        }
    }

    /// <summary>The three dots of a break fill up one after another until the singing starts again.</summary>
    void Dots(Row r, long t)
    {
        if (r.Dots == null) return;
        double p = Math.Clamp((t - r.Start) / (double)Math.Max(1, r.End - r.Start), 0, 1);
        for (int i = 0; i < 3; i++)
        {
            double o = .3 + .7 * Math.Clamp(p * 3 - i, 0, 1);
            r.Dots[i].BeginAnimation(OpacityProperty, null);
            if (Math.Abs(r.Dots[i].Opacity - o) > .01) r.Dots[i].Opacity = o;
        }
    }

    // ---- per-frame work: only while on screen and something is moving ----

    bool rendering, scrolling;
    double scrollGoal;
    TimeSpan lastFrame, lastWork;

    void Pump()
    {
        var c = Current;
        bool need = IsVisible && (scrolling || (playing && c != null && (c.Fills != null || c.Interlude)));
        if (need == rendering) return;
        rendering = need;
        if (need) { lastFrame = TimeSpan.Zero; CompositionTarget.Rendering += OnFrame; }
        else CompositionTarget.Rendering -= OnFrame;
    }

    void OnFrame(object? s, EventArgs e)
    {
        var rt = ((RenderingEventArgs)e).RenderingTime;
        if (scrolling) StepScroll(rt);
        if (playing && synced && rt - lastWork >= TimeSpan.FromMilliseconds(33)) // 30 updates a second is smooth for words, and half the work
        {
            lastWork = rt;
            long t = Now();
            int idx = Find(t);
            if (idx != active) SetActive(idx, true); // switch lines right on time, between the window's updates
            if (Current is { } c) { if (c.Fills != null) Fill(c, t); else if (c.Interlude) Dots(c, t); }
        }
        Pump();
    }

    double expectOffset = double.NaN; // the offset this view last asked for

    void ScrollSelf(double offset)
    {
        expectOffset = Math.Clamp(offset, 0, sv.ScrollableHeight);
        sv.ScrollToVerticalOffset(expectOffset);
    }

    void ScrollTo(int idx, bool animate)
    {
        if (!synced || !IsVisible) return;
        double goal = 0;
        if (idx >= 0 && idx < rows.Count)
        {
            var el = rows[idx].El;
            if (el.ActualHeight == 0) { Dispatcher.BeginInvoke(() => ScrollTo(active, false), DispatcherPriority.Loaded); return; }
            double y = el.TranslatePoint(new Point(0, 0), panel).Y + panel.Margin.Top;
            goal = y + el.ActualHeight / 2 - sv.ViewportHeight * FocusAt;
        }
        goal = Math.Clamp(goal, 0, sv.ScrollableHeight);
        if (!animate) { scrolling = false; ScrollSelf(goal); Pump(); return; }
        scrollGoal = goal;
        scrolling = true;
        Pump();
    }

    void StepScroll(TimeSpan rt)
    {
        double dt = lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((rt - lastFrame).TotalSeconds, 0, 0.1);
        lastFrame = rt;
        double diff = scrollGoal - sv.VerticalOffset;
        if (Math.Abs(diff) < 0.5) { ScrollSelf(scrollGoal); scrolling = false; return; }
        ScrollSelf(sv.VerticalOffset + diff * (1 - Math.Exp(-dt / 0.11))); // eases in about a third of a second
    }

    // ---- scrolling by hand pauses the follow ----

    DateTime followPausedUntil;

    void OnWheel(object s, MouseWheelEventArgs e)
    {
        e.Handled = true;
        double from = scrolling ? scrollGoal : sv.VerticalOffset;
        scrollGoal = Math.Clamp(from - e.Delta * 0.9, 0, sv.ScrollableHeight);
        scrolling = true;
        if (synced) PauseFollow();
        Pump();
    }

    void PauseFollow()
    {
        followPausedUntil = DateTime.UtcNow.AddSeconds(4);
        if (follow.Visibility != Visibility.Visible) { follow.Visibility = Visibility.Visible; follow.Opacity = 0; Set(follow, 1, 200); }
    }

    void ResumeFollow()
    {
        if (followPausedUntil == default) return;
        followPausedUntil = default;
        Set(follow, 0, 160, () => { if (followPausedUntil == default) follow.Visibility = Visibility.Collapsed; });
        ScrollTo(active, true);
    }

    // ---- helpers ----

    static void Set(UIElement el, double to, int ms, Action? done = null)
    {
        if (ms <= 0) { el.BeginAnimation(OpacityProperty, null); el.Opacity = to; done?.Invoke(); return; }
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (done != null) a.Completed += (_, _) => done();
        el.BeginAnimation(OpacityProperty, a);
    }

    static void Fade(UIElement el, double to, int ms) => Set(el, to, ms);

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    static readonly Brush EdgeFade = MakeEdgeFade();
    static Brush MakeEdgeFade()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        g.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        g.GradientStops.Add(new GradientStop(Colors.Black, 0.08));
        g.GradientStops.Add(new GradientStop(Colors.Black, 0.86));
        g.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        g.Freeze();
        return g;
    }

    static string Fmt(long ms) { var t = TimeSpan.FromMilliseconds(ms); return $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }

    const string Ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    static readonly ControlTemplate LineTemplate = (ControlTemplate)XamlReader.Parse(
        $"<ControlTemplate TargetType='Button' {Ns}><Border Background='Transparent' CornerRadius='10' Padding='{{TemplateBinding Padding}}'><ContentPresenter/></Border></ControlTemplate>");

    // a ring that shows only when moving through lines with the keyboard
    static readonly Style FocusRing = (Style)XamlReader.Parse(
        $"<Style TargetType='Control' {Ns}><Setter Property='Template'><Setter.Value><ControlTemplate><Border CornerRadius='10' BorderBrush='#66FFFFFF' BorderThickness='1.5'/></ControlTemplate></Setter.Value></Setter></Style>");

    static readonly ControlTemplate PillTemplate = (ControlTemplate)XamlReader.Parse(
        $"<ControlTemplate TargetType='Button' {Ns}><Border x:Name='b' Background='#F2232328' BorderBrush='#38FFFFFF' BorderThickness='1' CornerRadius='14' Padding='14,6'><ContentPresenter/></Border>" +
        "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#F2303036'/></Trigger></ControlTemplate.Triggers></ControlTemplate>");

    static Button Pill(string text, string name)
    {
        var b = new Button { Template = PillTemplate, FocusVisualStyle = FocusRing, Content = new TextBlock { Text = text, FontSize = 12, Foreground = White }, Cursor = Cursors.Hand };
        AutomationProperties.SetName(b, name);
        return b;
    }
}
