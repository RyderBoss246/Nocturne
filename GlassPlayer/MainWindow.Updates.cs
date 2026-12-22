using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlassPlayer;

// The popup about a new version: what changed, "Update now" or "Later". And the update rows in Settings.
public partial class MainWindow
{
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    List<Updates.Release> newer = new();
    CancellationTokenSource? updating;
    bool updateOpen;
    int updatePagesOpened; // for the tests, which must not open a browser

    void InitUpdates()
    {
        UpdatesToggle.IsChecked = cfg.CheckUpdates;
        VersionText.Text = "Nocturne " + Updates.Text(Updates.Mine);
        var args = Environment.GetCommandLineArgs();
        bool done = args.Contains("--updated"), failed = args.Contains("--not-updated");
        if (done || failed)
        {
            Loaded += (_, _) => ShowNotice(done ? $"Updated to Nocturne {Updates.Text(Updates.Mine)}." : "The update didn't work, so you still have the version you had.");
            _ = Task.Run(Updates.Tidy);
        }
        if (failed) updateTimer.Interval = TimeSpan.FromHours(24); // not straight back to the popup
        updateTimer.Tick += async (_, _) =>
        {
            bool first = updateTimer.Interval < TimeSpan.FromMinutes(1);
            updateTimer.Interval = TimeSpan.FromHours(24);
            if (cfg.CheckUpdates && Updates.Possible && updating == null) await CheckUpdatesAsync(asked: false, first);
        };
        updateTimer.Start();
    }

    /// <param name="asked">You pressed the button in Settings.</param>
    /// <param name="popup">Show the popup straight away (when Nocturne has just opened); otherwise a short message, so nothing jumps up while you do something else.</param>
    async Task CheckUpdatesAsync(bool asked, bool popup)
    {
        if (asked) { UpdateDetail.Text = "Looking…"; UpdateBtn.IsEnabled = false; }
        try
        {
            newer = await Updates.NewerAsync();
            UpdateDetail.Text = newer.Count > 0 ? $"Version {Updates.Text(newer[0].Version)} is out." : "You have the newest version.";
            UpdateBtn.Content = newer.Count > 0 ? "Update" : "Check now";
            if (newer.Count == 0) return;
            if (asked || (popup && !settingsOpen && !importOpen && !visOpen)) ToggleUpdate(true);
            else ShowNotice($"Nocturne {Updates.Text(newer[0].Version)} is out.", "See what's new", () => ToggleUpdate(true), stay: true);
        }
        catch { if (asked) UpdateDetail.Text = "Couldn't reach the update page. Try again later."; } // unasked, it just tries again tomorrow
        finally { UpdateBtn.IsEnabled = true; }
    }

    async void Update_Click(object s, RoutedEventArgs e)
    {
        if (newer.Count > 0) ToggleUpdate(true);
        else if (Updates.Possible) await CheckUpdatesAsync(true, true);
    }

    void ToggleUpdate(bool open)
    {
        if (!open && updating != null) return; // Cancel comes first
        updateOpen = open;
        if (open)
        {
            UpdateTitle.Text = $"Nocturne {Updates.Text(newer[0].Version)} is out";
            UpdateHave.Text = $"You have {Updates.Text(Updates.Mine)}. " + (Updates.Home != null
                ? $"The update is {Math.Max(1, newer[0].Size >> 20)} MB. Your sign-ins, settings and queue stay as they are."
                : "This copy was built from source, so it can't update itself: get the new one from the page.");
            UpdateGo.Content = Updates.Home != null ? "Update now" : "Open the page";
            UpdateNote.Text = "";
            ShowProgress(null);
            ChangeList.Children.Clear();
            foreach (var r in newer) AddChanges(r, heading: newer.Count > 1);
            UpdateOverlay.Visibility = Visibility.Visible;
            Anim(UpdateCard, OpacityProperty, 1, 300);
            Anim(UpdateScale, ScaleTransform.ScaleXProperty, 1, 380);
            Anim(UpdateScale, ScaleTransform.ScaleYProperty, 1, 380);
            UpdateGo.Focus();
        }
        else
        {
            Anim(UpdateCard, OpacityProperty, 0, 200);
            Anim(UpdateScale, ScaleTransform.ScaleXProperty, .94, 220);
            Anim(UpdateScale, ScaleTransform.ScaleYProperty, .94, 220, () => { if (!updateOpen) UpdateOverlay.Visibility = Visibility.Collapsed; });
        }
    }

    /// <summary>The changelog as GitHub has it (Markdown), as plain headings, points and lines.</summary>
    void AddChanges(Updates.Release r, bool heading)
    {
        void Add(string text, double size, FontWeight weight, double opacity, Thickness margin) =>
            ChangeList.Children.Add(new TextBlock { Text = text, FontSize = size, FontWeight = weight, Opacity = opacity, Margin = margin, TextWrapping = TextWrapping.Wrap });
        if (heading) Add(Updates.Text(r.Version), 15, FontWeights.SemiBold, 1, new(0, ChangeList.Children.Count > 0 ? 14 : 0, 0, 2));
        var lines = (r.Changes.Length > 6000 ? r.Changes[..6000] + "…" : r.Changes).Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) lines.Add("No description.");
        foreach (var l in lines)
        {
            var t = Regex.Replace(Regex.Replace(l.Trim(), @"\[([^\]]+)\]\([^)]*\)", "$1"), @"\*\*|__|`", "");
            if (t.StartsWith('#')) Add(t.TrimStart('#', ' '), 13.5, FontWeights.SemiBold, .95, new(0, 8, 0, 2));
            else if (Regex.IsMatch(t, @"^[-*+] ")) Add("•  " + t[2..].Trim(), 13, FontWeights.Normal, .8, new(l.StartsWith(' ') ? 18 : 4, 2, 0, 2));
            else Add(t, 13, FontWeights.Normal, .8, new(0, 2, 0, 2));
        }
    }

    void ShowProgress(double? part)
    {
        UpdateBar.Visibility = part != null ? Visibility.Visible : Visibility.Hidden;
        UpdateFill.ScaleX = part ?? 0;
    }

    async void UpdateGo_Click(object s, RoutedEventArgs e)
    {
        if (updating != null || newer.Count == 0) return;
        if (Updates.Home == null)
        {
            updatePagesOpened++;
            if (!TestMode.Background) try { Process.Start(new ProcessStartInfo(Updates.Page) { UseShellExecute = true }); } catch { }
            ToggleUpdate(false);
            return;
        }
        var r = newer[0];
        updating = new();
        UpdateGo.IsEnabled = false;
        UpdateLater.Content = "Cancel";
        UpdateNote.Text = "Downloading…";
        ShowProgress(0);
        try
        {
            int shown = -1;
            var exe = await Updates.FetchAsync(r, p =>
            {
                if ((int)(p * 100) == shown) return;
                shown = (int)(p * 100);
                int now = shown;
                Dispatcher.BeginInvoke(() => { if (updating != null) { ShowProgress(p); UpdateNote.Text = now < 100 ? $"Downloading… {now}%" : "Unpacking…"; } });
            }, updating.Token);
            UpdateNote.Text = "Nocturne restarts now…";
            UpdateLater.IsEnabled = false;
            Updates.Start(exe);
            quitting = true; // also when the close button only hides Nocturne to the tray
            Close();
            return;
        }
        catch (OperationCanceledException) { UpdateNote.Text = "Cancelled."; }
        catch (Exception ex) { UpdateNote.Text = ex is UpdateProblem ? ex.Message : "The update didn't work. Try again later."; }
        updating = null;
        ShowProgress(null);
        UpdateGo.IsEnabled = true;
        UpdateLater.Content = "Later";
    }

    void UpdateLater_Click(object s, RoutedEventArgs e)
    {
        if (updating != null) updating.Cancel();
        else ToggleUpdate(false);
    }
}
