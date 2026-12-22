using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace GlassPlayer;

// The current song outside the window: on the taskbar and the tray icon, on a small card in the corner, and as a link to share.
public partial class MainWindow
{
    SongCard? card;
    string? copied; // for the tests, which leave the clipboard alone

    void InitSong()
    {
        CardToggle.IsChecked = cfg.SongCard;
        pb.Changed += NameSong;
    }

    // ---- taskbar and tray ----
    void NameSong()
    {
        var text = pb.Current is { } it ? SongText(it.T) : "Nocturne";
        if (Title != text) Title = text;
        if (tray != null && tray.Text != TrayText(text)) tray.Text = TrayText(text);
    }

    static string SongText(Track t) => t.Artist.Length > 0 ? $"{t.Title} – {t.Artist}" : t.Title;
    /// <summary>Windows takes at most 127 characters there; longer ones would be an error.</summary>
    internal static string TrayText(string s) => s.Length <= 127 ? s : s[..(char.IsHighSurrogate(s[125]) ? 125 : 126)] + "…";

    // ---- the card ----
    void ShowSongCard(Track t)
    {
        if (!cfg.SongCard || pb.Held || (IsActive && WindowState != WindowState.Minimized)) return; // you're already looking at it
        card ??= new SongCard();
        foreach (var key in new[] { "Ac", "GlassEdge" }) card.Resources[key] = Resources[key];
        card.FontFamily = FontFamily;
        card.Say(t);
    }

    // ---- a link to share ----
    /// <summary>The song's own page, or null when it has none (files on this PC).</summary>
    internal static string? SongLink(Track t) => t.Source switch
    {
        "YouTube Music" when Regex.IsMatch(t.Id, @"^[A-Za-z0-9_-]{11}$") => "https://music.youtube.com/watch?v=" + t.Id,
        "Spotify" when Regex.Match(t.OpenUri ?? "", @"^spotify:track:([A-Za-z0-9]+)$") is { Success: true } m => "https://open.spotify.com/track/" + m.Groups[1].Value,
        "SoundCloud" when t.OpenUri?.StartsWith("https://soundcloud.com/") == true => t.OpenUri.Split('?')[0],
        _ => null,
    };

    async Task CopyLinkAsync(string link)
    {
        for (int i = 0; i < 8; i++)
        {
            try
            {
                if (TestMode.Background) copied = link; else Clipboard.SetDataObject(link, true);
                ShowNotice("Link copied.");
                return;
            }
            catch (ExternalException) { await Task.Delay(60); } // another program has the clipboard open for a moment
        }
        ShowNotice("Couldn't copy the link: another program is using the clipboard. Try again.");
    }
}

/// <summary>
/// A small card in the corner of the main screen that names the new song for a few seconds. Clicks go straight through it and it
/// never takes the focus, so it can't get in the way of a game.
/// </summary>
sealed class SongCard : Window
{
    readonly TextBlock title = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock artist = new() { FontSize = 12.5, Opacity = .65, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 3, 0, 0) };
    readonly System.Windows.Shapes.Rectangle cover = new() { Width = 52, Height = 52, RadiusX = 8, RadiusY = 8 };
    readonly SourceIcon icon = new() { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 2, 0) };
    readonly DispatcherTimer away = new() { Interval = TimeSpan.FromSeconds(4.5) };
    int gen;

    public SongCard()
    {
        Title = "Nocturne: new song";
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; AllowsTransparency = true; Background = Brushes.Transparent;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; IsHitTestVisible = false;
        Width = 330; Height = 76; Foreground = Brushes.White; Opacity = 0;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(12, 0, 0, 0), Children = { title, artist } };
        var row = new DockPanel { Children = { cover, icon, text } };
        DockPanel.SetDock(cover, Dock.Left); DockPanel.SetDock(icon, Dock.Right);
        var box = new Border { CornerRadius = new(14), BorderThickness = new(1), Padding = new(11, 0, 11, 0), Background = new SolidColorBrush(Color.FromArgb(0xF2, 14, 14, 17)), Child = row };
        box.SetResourceReference(Border.BorderBrushProperty, "Ac");
        Content = box;
        away.Tick += (_, _) =>
        {
            away.Stop();
            int g = gen;
            MainWindow.Anim(this, OpacityProperty, 0, 350, () => { if (g == gen) Hide(); });
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        const int exStyle = -20, transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        var h = new WindowInteropHelper(this).Handle;
        SetWindowLong(h, exStyle, GetWindowLong(h, exStyle) | transparent | toolWindow | noActivate);
    }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);

    public async void Say(Track t)
    {
        int g = ++gen;
        title.Text = t.Title; artist.Text = t.Artist; icon.Service = t.Source;
        cover.Fill = new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255));
        var a = SystemParameters.WorkArea; // the main screen without the taskbar; asked every time, as screens change
        Left = TestMode.Background ? SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 200 : a.Right - Width - 16;
        Top = a.Bottom - Height - 16;
        if (!IsVisible) Show();
        MainWindow.Anim(this, OpacityProperty, 1, 220);
        away.Stop(); away.Start();
        var img = t.Thumb != null ? await ArtCache.GetAsync(t.Thumb, 104) : null;
        if (g == gen && img != null) cover.Fill = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
    }

    internal string Now => $"{(IsVisible && Opacity > .5 ? "shown" : "hidden")}|{title.Text}|{artist.Text}|{icon.Service}|{IsActive}";
}
