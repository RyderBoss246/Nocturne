using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassPlayer;

// Keyboard shortcuts and the repeat button.
public partial class MainWindow
{
    /// <summary>What Settings lists under "keyboard shortcuts" (the handling is in <see cref="HandleKey"/>).</summary>
    static readonly (string Keys, string What)[] Shortcuts =
    {
        ("Space", "Play / pause"),
        ("Ctrl + →  /  Ctrl + ←", "Next / previous song"),
        ("Shift + →  /  Shift + ←", "Forward / back 5 seconds"),
        ("Ctrl + ↑  /  Ctrl + ↓", "Volume up / down"),
        ("Ctrl + S", "Shuffle on / off"),
        ("Ctrl + R", "Repeat: off, all, one"),
        ("Shift + .  /  Shift + ,", "Faster / slower"),
        ("L", "Full-screen lyrics"),
        ("Ctrl + F", "Search"),
        ("F5", "Reload the list (search, playlist, library)"),
        ("↑  ↓  Enter", "Move through a list, play the song"),
        ("Alt + ↑  /  Alt + ↓", "Move a song in the queue"),
        ("Delete", "Remove a song from the queue"),
        ("Esc", "Close a panel, or leave the search box"),
        ("Media keys", "Play / pause, next, previous"),
    };

    void InitKeys()
    {
        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (HandleKey(key, e.KeyboardDevice.Modifiers)) e.Handled = true;
        };
        // the window itself can hold the keyboard focus (never shown), so shortcuts keep working after leaving a text box
        Shell.Focusable = true;
        Shell.FocusVisualStyle = null;
        KeyboardNavigation.SetIsTabStop(Shell, false);
        // clicking anywhere outside a text box stops typing there, so the shortcuts work again
        PreviewMouseDown += (_, e) =>
        {
            if (!Typing()) return;
            for (var o = e.OriginalSource as DependencyObject; o != null; o = o is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o))
                if (o is TextBoxBase or PasswordBox) return;
            LeaveTextBox();
        };
        foreach (var (keys, what) in Shortcuts)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var cap = new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 3), HorizontalAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = keys, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12 },
            };
            var label = new TextBlock { Text = what, FontSize = 13, Opacity = .75, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(label, 1);
            row.Children.Add(cap);
            row.Children.Add(label);
            ShortcutList.Children.Add(row);
        }
        RepeatBtn.IsChecked = cfg.Repeat switch { "All" => true, "One" => null, _ => false };
    }

    /// <summary>True while a text box has the focus: shortcuts then stay out of the way (only Esc and the media keys work).</summary>
    bool Typing() => FocusManager.GetFocusedElement(this) is TextBoxBase or PasswordBox || Keyboard.FocusedElement is TextBoxBase or PasswordBox;

    void LeaveTextBox()
    {
        FocusManager.SetFocusedElement(this, Shell);
        Keyboard.Focus(Shell);
    }

    /// <summary>Handles a key press; returns true if it was a shortcut.</summary>
    bool HandleKey(Key key, ModifierKeys mods)
    {
        switch (key) // these work everywhere, even while typing
        {
            case Key.MediaPlayPause: _ = pb.TogglePauseAsync(); return true;
            case Key.MediaNextTrack: _ = pb.NextAsync(); return true;
            case Key.MediaPreviousTrack: _ = pb.PrevAsync(); return true;
            case Key.Escape:
                if (dragged != null) EndQueueDrag(false);
                else if (OpenPopover is { } pop) pop.Set(false);
                else if (visOpen) ToggleVisualizer(false);
                else if (lyricsFullOpen) ToggleLyricsFull(false);
                else if (updateOpen) ToggleUpdate(false);
                else if (importOpen) ToggleImport(false);
                else if (settingsOpen) ToggleSettings(false);
                else if (Typing()) LeaveTextBox();
                else return false;
                return true;
        }
        if (Typing()) return false; // never get in the way of typing

        bool none = mods == ModifierKeys.None, ctrl = mods == ModifierKeys.Control, shift = mods == ModifierKeys.Shift;
        switch (key)
        {
            case Key.Space when none: _ = pb.TogglePauseAsync(); return true;
            case Key.Right when ctrl: _ = pb.NextAsync(); return true;
            case Key.Left when ctrl: _ = pb.PrevAsync(); return true;
            case Key.Right when shift: SeekBy(5000); return true;
            case Key.Left when shift: SeekBy(-5000); return true;
            case Key.Up when ctrl: StepVolume(+.05); return true;
            case Key.Down when ctrl: StepVolume(-.05); return true;
            case Key.S when ctrl: ShuffleBtn.IsChecked = ShuffleBtn.IsChecked != true; return true;
            case Key.R when ctrl: CycleRepeat(); return true;
            case Key.OemPeriod when shift: StepSpeed(+1); return true;
            case Key.OemComma when shift: StepSpeed(-1); return true;
            case Key.L when none: ToggleLyricsFull(!lyricsFullOpen); return true;
            case Key.F when ctrl: SearchBox.Focus(); SearchBox.SelectAll(); return true;
            case Key.F5 when none: RefreshList(); return true;
            case Key.V when none && visOpen: SetVisStyle(cfg.VisStyle == "Waves" ? "Liquid" : "Waves"); return true;
        }
        return false;
    }

    void SeekBy(long deltaMs)
    {
        if (pb.Current == null || Seek.Maximum <= 1) return;
        long now = seekHold is { } h && DateTime.UtcNow < h.Until ? h.Ms : (long)(Seek.Value * 1000); // presses in a row add up
        long target = Math.Clamp(now + deltaMs, 0, Math.Max(0, (long)(Seek.Maximum * 1000) - 1000));
        Seek.Value = target / 1000.0;
        CommitSeek(target);
    }

    void StepVolume(double delta)
    {
        Volume.Value = Math.Clamp(Math.Round((Volume.Value + delta) * 20) / 20, 0, 1);
        OnVolumeChanged(Volume.Value);
    }

    void StepSpeed(int dir)
    {
        double r = pb.Rate;
        SetSpeed(dir > 0
            ? SpeedPresetValues.FirstOrDefault(v => v > r + 1e-6, SpeedPresetValues[^1])
            : SpeedPresetValues.LastOrDefault(v => v < r - 1e-6, SpeedPresetValues[0]));
    }

    // ---- repeat: off -> all -> one, like Spotify (a three-state button: unchecked, checked, indeterminate) ----
    void CycleRepeat() => RepeatBtn.IsChecked = RepeatBtn.IsChecked switch { false => true, true => null, _ => false };

    void Repeat_Changed(object s, RoutedEventArgs e)
    {
        var mode = RepeatBtn.IsChecked switch { true => RepeatMode.All, null => RepeatMode.One, _ => RepeatMode.Off };
        RepeatBtn.Content = mode == RepeatMode.One ? "" : "";
        RepeatBtn.ToolTip = mode switch
        {
            RepeatMode.All => "Repeat all (autoplay waits while repeat is on)",
            RepeatMode.One => "Repeat this song",
            _ => "Repeat",
        };
        AutomationProperties.SetName(RepeatBtn, mode switch { RepeatMode.All => "Repeat all", RepeatMode.One => "Repeat one", _ => "Repeat off" });
        if (pb == null) return;
        pb.Repeat = mode;
        cfg.Repeat = mode.ToString();
        cfg.Save();
    }

    internal string TestProbe() => pb.TestProbe();

    /// <summary>Test runs only (see <see cref="TestSnapshots"/>): a key press given as text, like "Ctrl+Right". True if it was a shortcut.</summary>
    internal bool TestKey(string spec)
    {
        var parts = spec.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var mods = ModifierKeys.None;
        foreach (var m in parts[..^1]) mods |= Enum.Parse<ModifierKeys>(m == "Ctrl" ? "Control" : m, true);
        return HandleKey(Enum.Parse<Key>(parts[^1], true), mods);
    }
}
