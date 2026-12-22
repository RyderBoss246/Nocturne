using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassPlayer;

/// <summary>A small panel that opens just above the button it belongs to (speed, equalizer, sleep timer).</summary>
sealed class Popover
{
    public FrameworkElement Panel { get; }
    public FrameworkElement Button { get; }
    public bool IsOpen { get; private set; }
    readonly Grid area;
    readonly Action refresh;
    readonly ScaleTransform scale = new(.96, .96);

    /// <param name="refresh">Brings the panel up to date, just before it shows.</param>
    public Popover(FrameworkElement panel, FrameworkElement button, Grid area, Action refresh)
    {
        (Panel, Button, this.area, this.refresh) = (panel, button, area, refresh);
        panel.RenderTransformOrigin = new Point(.5, 1);
        panel.RenderTransform = scale;
    }

    public void Set(bool open)
    {
        if (open == IsOpen) return;
        IsOpen = open;
        if (open)
        {
            refresh();
            // just above its button, kept inside the column
            var at = Button.TranslatePoint(new Point(Button.ActualWidth / 2, 0), area);
            double w = Panel.Width;
            Panel.Margin = new Thickness(Math.Clamp(at.X - w / 2, 0, Math.Max(0, area.ActualWidth - w)), 0, 0, Math.Max(0, area.ActualHeight - at.Y + 10));
            Panel.Visibility = Visibility.Visible;
            Panel.Opacity = 0;
        }
        MainWindow.Anim(Panel, UIElement.OpacityProperty, open ? 1 : 0, open ? 160 : 120, () => { if (!IsOpen) Panel.Visibility = Visibility.Collapsed; });
        MainWindow.Anim(scale, ScaleTransform.ScaleXProperty, open ? 1 : .96, open ? 200 : 120);
        MainWindow.Anim(scale, ScaleTransform.ScaleYProperty, open ? 1 : .96, open ? 200 : 120);
    }
}

// The equalizer and the sleep timer.
public partial class MainWindow
{
    // ---- the panels above the volume row ----
    Popover speedPop = null!, eqPop = null!, sleepPop = null!;
    Popover? OpenPopover => new[] { speedPop, eqPop, sleepPop }.FirstOrDefault(p => p.IsOpen);

    void InitPopovers()
    {
        speedPop = new(SpeedPanel, SpeedBtn, NowGrid, UpdateSpeedUi);
        eqPop = new(EqPanel, EqBtn, NowGrid, UpdateEqUi);
        sleepPop = new(SleepPanel, SleepBtn, NowGrid, UpdateSleepUi);
        // a click anywhere else closes the one that is open (the click still does what it was for)
        PreviewMouseDown += (_, e) =>
        {
            if (OpenPopover is { } p && e.OriginalSource is DependencyObject d && !Within(d, p.Panel) && !Within(d, p.Button)) p.Set(false);
        };
    }

    void TogglePopover(Popover p)
    {
        bool open = !p.IsOpen;
        OpenPopover?.Set(false);
        p.Set(open);
    }

    static Button PanelChoice(MainWindow w, string text, string spoken, Action act)
    {
        var b = new Button { Style = (Style)w.FindResource("SpeedPreset"), Content = text, Tag = "" };
        AutomationProperties.SetName(b, spoken);
        b.Click += (_, _) => act();
        return b;
    }

    static void MarkChoice(Button b, bool on)
    {
        b.Tag = on ? "on" : "";
        AutomationProperties.SetItemStatus(b, on ? "current" : "");
    }

    static void MarkChip(Button chip, bool on)
    {
        chip.Tag = on ? "on" : "";
        if (on) chip.SetResourceReference(ForegroundProperty, "AcBright"); else chip.ClearValue(ForegroundProperty);
    }

    // ---- equalizer ----
    const string CustomEq = "Custom";
    readonly List<(Button Button, string Name)> eqPresets = new();
    readonly SmoothSlider[] eqBands = new SmoothSlider[AudioEq.Hz.Length];
    readonly TextBlock[] eqValues = new TextBlock[AudioEq.Hz.Length];

    /// <summary>The curve that is picked, whether or not the equalizer is on.</summary>
    double[] EqCurve => cfg.EqPreset == CustomEq && cfg.EqCustom is { } own && own.Length == AudioEq.Hz.Length
        ? own : AudioEq.Presets.FirstOrDefault(p => p.Name == cfg.EqPreset).Bands ?? new double[AudioEq.Hz.Length];

    void InitEq()
    {
        foreach (var name in AudioEq.Presets.Select(p => p.Name).Append(CustomEq))
        {
            var b = PanelChoice(this, name, "Equalizer: " + name, () => SetEq(true, name));
            eqPresets.Add((b, name));
            EqPresets.Children.Add(b);
        }
        for (int i = 0; i < eqBands.Length; i++)
        {
            int band = i;
            var value = eqValues[i] = new TextBlock { Style = (Style)FindResource("Mono"), FontSize = 9.5, Opacity = .7, HorizontalAlignment = HorizontalAlignment.Center };
            var s = eqBands[i] = new SmoothSlider { Vertical = true, Height = 128, Minimum = -AudioEq.MaxDb, Maximum = AudioEq.MaxDb };
            s.SetResourceReference(SmoothSlider.FillProperty, "Ac");
            s.SetResourceReference(SmoothSlider.ThumbBrushProperty, "AcBright");
            s.SetResourceReference(FocusVisualStyleProperty, "FocusRing");
            AutomationProperties.SetName(s, AudioEq.HzNames[i].Replace("k", " kilo") + "hertz");
            s.UserChanged += v => MoveBand(band, v, done: false);
            s.UserCommitted += v => MoveBand(band, v, done: true);
            s.MouseRightButtonUp += (_, e) => { e.Handled = true; MoveBand(band, 0, done: true); };
            var hz = new TextBlock { Style = (Style)FindResource("Mono"), Text = AudioEq.HzNames[i], FontSize = 9.5, Opacity = .45, HorizontalAlignment = HorizontalAlignment.Center };
            EqBands.Children.Add(new StackPanel { Children = { value, s, hz } });
        }
        pb.Eq = cfg.EqOn ? EqCurve : null;
        UpdateEqUi();
    }

    void SetEq(bool on, string? preset = null)
    {
        cfg.EqOn = on;
        if (preset != null) cfg.EqPreset = preset;
        ApplyEq(done: true);
    }

    /// <summary>Moving a band turns the curve on show into your own; the preset itself stays as it was.</summary>
    void MoveBand(int band, double db, bool done)
    {
        var curve = (double[])EqCurve.Clone();
        curve[band] = Math.Round(db * 2) / 2;
        (cfg.EqCustom, cfg.EqPreset, cfg.EqOn) = (curve, CustomEq, true);
        ApplyEq(done);
    }

    void ApplyEq(bool done)
    {
        pb.Eq = cfg.EqOn ? EqCurve : null;
        if (done) cfg.Save(); // not for every step of a drag
        UpdateEqUi();
    }

    void UpdateEqUi()
    {
        var curve = EqCurve;
        EqToggle.IsChecked = cfg.EqOn;
        foreach (var (b, name) in eqPresets) MarkChoice(b, name == cfg.EqPreset);
        for (int i = 0; i < eqBands.Length; i++)
        {
            if (!eqBands[i].IsDragging) eqBands[i].Value = curve[i];
            eqValues[i].Text = curve[i].ToString("+0.#;-0.#;0", CultureInfo.InvariantCulture);
        }
        EqBands.Opacity = cfg.EqOn ? 1 : .4;
        MarkChip(EqBtn, cfg.EqOn);
        string now = cfg.EqOn ? cfg.EqPreset : "off";
        AutomationProperties.SetName(EqBtn, "Equalizer: " + now);
        EqBtn.ToolTip = $"Equalizer: {now} (right-click: {(cfg.EqOn ? "off" : "on")})";
        EqNote.Text = pb.IsSpotify
            ? "This song is from Spotify, which plays it itself, so the equalizer can't reach it. It works for YouTube Music, SoundCloud and files."
            : "You hear a change about 2 seconds later. Right-click a band to set it back to 0.";
    }

    void EqBtn_Click(object s, RoutedEventArgs e) => TogglePopover(eqPop);
    void EqBtn_RightClick(object s, MouseButtonEventArgs e) { e.Handled = true; SetEq(!cfg.EqOn); }
    void EqToggle_Changed(object s, RoutedEventArgs e) { if (ready && EqToggle.IsChecked != cfg.EqOn) SetEq(EqToggle.IsChecked == true); }

    // ---- sleep timer ----
    /// <summary>How long the music takes to fade out at the end.</summary>
    static readonly TimeSpan SleepFade = TimeSpan.FromSeconds(10);
    static readonly (string Text, double Minutes)[] SleepChoices = { ("15 min", 15), ("30 min", 30), ("45 min", 45), ("1 hour", 60), ("1½ hours", 90), ("This song", 0) };
    readonly List<(Button Button, double Minutes)> sleepPresets = new();
    DateTime? sleepAt;     // when the music has to be silent
    double? sleepChoice;   // the button that is on: minutes, 0 for "this song", null for no timer
    string sleepShown = "";

    void InitSleep()
    {
        foreach (var (text, minutes) in SleepChoices)
        {
            var b = PanelChoice(this, text, minutes > 0 ? "Stop the music after " + text : "Stop the music after this song", () => SetSleep(sleepChoice == minutes ? null : minutes));
            sleepPresets.Add((b, minutes));
            SleepPresets.Children.Add(b);
        }
        pb.StoppedAfterSong += () => Slept("The sleep timer stopped the music.");
        UpdateSleepUi();
    }

    /// <param name="minutes">0 = after the song that is playing; null = no timer.</param>
    void SetSleep(double? minutes)
    {
        sleepChoice = minutes;
        sleepAt = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes.Value) : null;
        pb.StopAfterSong = minutes == 0;
        UpdateSleepUi();
    }

    /// <summary>Called 4 times a second.</summary>
    async void SleepTick()
    {
        if (sleepChoice == null) return;
        if (sleepAt is { } at && at - DateTime.UtcNow <= SleepFade)
        {
            sleepAt = null;
            bool playing = pb.Playing;
            var left = at - DateTime.UtcNow; // (none, if the PC slept past the end of it)
            bool stopped = await pb.FadeAndPauseAsync((int)Math.Clamp(left.TotalMilliseconds, 1000, SleepFade.TotalMilliseconds));
            if (sleepAt != null || sleepChoice == null) return; // set anew or turned off meanwhile
            if (!playing) SetSleep(null);
            else if (stopped) Slept("The sleep timer paused the music.");
            else { SetSleep(null); if (pb.Playing) Status.Text = "Sleep timer off: you're still listening."; }
            return;
        }
        UpdateSleepUi();
    }

    void Slept(string text)
    {
        SetSleep(null);
        stoppedText = Status.Text = text;
        ShowNotice(text, "Keep playing", () => { if (!pb.Playing) _ = pb.TogglePauseAsync(); });
    }

    void UpdateSleepUi()
    {
        var left = sleepAt - DateTime.UtcNow;
        string shown = sleepChoice switch
        {
            null => "off",
            0 => "this song",
            _ => left is { } l && l > TimeSpan.Zero ? $"{(int)l.TotalMinutes}:{l.Seconds:00}" : "fading out",
        };
        if (shown == sleepShown) return;
        sleepShown = shown;
        bool on = sleepChoice != null;
        SleepValue.Text = shown;
        foreach (var (b, minutes) in sleepPresets) MarkChoice(b, minutes == sleepChoice);
        SleepOff.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        // the button counts down in whole minutes; the moon comes back when the timer is off
        int min = left is { } m ? Math.Max(1, (int)Math.Ceiling(m.TotalMinutes)) : 0;
        SleepBtnText.Text = min > 0 ? $"{min}m" : "";
        SleepBtnText.Visibility = min > 0 ? Visibility.Visible : Visibility.Collapsed;
        SleepMoon.Visibility = min > 0 ? Visibility.Collapsed : Visibility.Visible;
        MarkChip(SleepBtn, on);
        string says = !on ? "Sleep timer" : sleepChoice == 0 ? "Sleep timer: the music stops after this song" : min > 0 ? $"Sleep timer: the music stops in {min} minute{(min == 1 ? "" : "s")}" : "Sleep timer: the music is fading out";
        AutomationProperties.SetName(SleepBtn, says);
        SleepBtn.ToolTip = on ? says + " (right-click: off)" : says;
        SleepNote.Text = sleepChoice == 0 ? "The music stops when this song ends. Press play to go on with the next one."
                                          : "The music fades out over the last 10 seconds and then pauses. Press play to go on.";
    }

    void SleepBtn_Click(object s, RoutedEventArgs e) => TogglePopover(sleepPop);
    void SleepBtn_RightClick(object s, MouseButtonEventArgs e) { e.Handled = true; SetSleep(null); }
    void SleepOff_Click(object s, RoutedEventArgs e) => SetSleep(null);
}
