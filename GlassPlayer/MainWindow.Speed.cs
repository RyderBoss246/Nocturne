using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassPlayer;

// Playback speed (0.5-2×) and "Keep pitch". Songs Nocturne streams itself (YouTube Music, SoundCloud, files) change
// speed through VLC; Spotify songs always play at 1×, and the speed button then says 1×, never the speed you picked.
public partial class MainWindow
{
    static readonly double[] SpeedPresetValues = { .5, .75, .8, .9, 1, 1.1, 1.25, 1.5, 1.75, 2 };
    readonly List<(Button Button, double Rate)> speedPresets = new();

    static string FmtRate(double r) => r.ToString("0.##", CultureInfo.InvariantCulture) + "×";

    void InitSpeed()
    {
        foreach (var r in SpeedPresetValues)
        {
            var b = new Button { Style = (Style)FindResource("SpeedPreset"), Content = FmtRate(r), Tag = "" };
            AutomationProperties.SetName(b, "Speed " + FmtRate(r));
            b.Click += (_, _) => SetSpeed(r);
            speedPresets.Add((b, r));
            SpeedPresets.Children.Add(b);
        }
        PitchToggle.IsChecked = pb.KeepPitch;
        SpeedSlider.UserChanged += v => { pb.Rate = v; UpdateSpeedUi(); };      // live while dragging
        SpeedSlider.UserCommitted += v => SetSpeed(v);                           // saved once, when you let go
        UpdateSpeedUi();
    }

    static bool Within(DependencyObject? d, DependencyObject container)
    {
        while (d != null)
        {
            if (d == container) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    void SetSpeed(double r)
    {
        pb.Rate = r;
        cfg.Speed = pb.Rate;
        cfg.Save();
        UpdateSpeedUi();
    }

    // Checked/Unchecked rather than Click: screen readers (and Windows' accessibility toggle) switch it without a click
    void PitchToggle_Changed(object s, RoutedEventArgs e)
    {
        bool on = PitchToggle.IsChecked == true;
        if (pb == null || on == pb.KeepPitch) return; // set from code (startup)
        pb.KeepPitch = on;
        cfg.KeepPitch = pb.KeepPitch;
        cfg.Save();
        UpdateSpeedUi();
    }

    /// <summary>Shows the speed the song is really playing at, and keeps the lyrics in time with it.</summary>
    void UpdateSpeedUi()
    {
        double now = pb.EffectiveRate;
        bool spotify = !pb.RateSupported;
        string label = FmtRate(now);
        bool altered = Math.Abs(now - 1) > .001;
        SpeedBtn.Content = label;
        SpeedBtn.Tag = altered ? "on" : "";
        if (altered) SpeedBtn.SetResourceReference(ForegroundProperty, "AcBright"); else SpeedBtn.ClearValue(ForegroundProperty);
        AutomationProperties.SetName(SpeedBtn, spotify ? $"Playback speed {label}, Spotify songs can't change speed" : $"Playback speed {label}");
        SpeedBtn.ToolTip = spotify ? "Spotify songs always play at 1×" : altered ? "Playback speed (right-click: back to 1×)" : "Playback speed";

        // the panel shows the speed you picked; for a Spotify song it also says why this song isn't using it
        SpeedValue.Text = FmtRate(pb.Rate);
        foreach (var (b, r) in speedPresets)
        {
            bool on = Math.Abs(r - pb.Rate) < .001;
            b.Tag = on ? "on" : "";
            AutomationProperties.SetItemStatus(b, on ? "current" : "");
        }
        if (!SpeedSlider.IsDragging) SpeedSlider.Value = pb.Rate;
        PitchHint.Text = pb.KeepPitch ? "Voices sound natural at any speed" : "Faster also sounds higher, like a record";
        SpeedNote.Text = $"This song is from Spotify, which always plays at 1×: Spotify doesn't let other apps change the speed. {FmtRate(pb.Rate)} applies to YouTube Music, SoundCloud and files.";
        SpeedNote.Visibility = spotify ? Visibility.Visible : Visibility.Collapsed;

        SideLyrics.Rate = BigLyrics.Rate = now;
    }

    void SpeedBtn_Click(object s, RoutedEventArgs e) => TogglePopover(speedPop);

    // right-click: straight back to normal speed
    void SpeedBtn_RightClick(object s, MouseButtonEventArgs e) { e.Handled = true; SetSpeed(1); }
}
