using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace GlassPlayer;

/// <summary>Accent colour, tray icon, start with Windows, always on top, and remembering the window's place.</summary>
public partial class MainWindow
{
    static readonly (string Name, string Hex)[] Accents =
    {
        ("Crimson", "#E0334C"), ("Ember", "#F0652A"), ("Gold", "#E5B33A"), ("Lime", "#86CF3C"), ("Mint", "#2EC4A0"),
        ("Cyan", "#22B8E0"), ("Azure", "#3A7BFF"), ("Violet", "#8A5CF6"), ("Pink", "#E04FA8"), ("Silver", "#B8B8C4"),
    };

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "Nocturne";
    WinForms.NotifyIcon? tray;
    bool quitting;

    // ---- accent colour ----
    static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    static Color Lighten(Color c, double f) => Color.FromRgb((byte)(c.R + (255 - c.R) * f), (byte)(c.G + (255 - c.G) * f), (byte)(c.B + (255 - c.B) * f));

    static Color? ParseHex(string s)
    {
        try { return (Color)ColorConverter.ConvertFromString(s.Trim().StartsWith('#') ? s.Trim() : "#" + s.Trim()); }
        catch { return null; }
    }

    void BuildAccentSwatches()
    {
        AccentSwatches.Children.Clear();
        foreach (var (name, hex) in Accents)
        {
            var c = ParseHex(hex)!.Value;
            var sw = new Border
            {
                Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 10, 8),
                Background = new SolidColorBrush(c), BorderThickness = new Thickness(2), Cursor = Cursors.Hand, ToolTip = name, Tag = hex,
            };
            sw.MouseLeftButtonUp += (_, _) => SetAccent(hex);
            AccentSwatches.Children.Add(sw);
        }
        MarkAccentSwatch();
    }

    void MarkAccentSwatch()
    {
        foreach (var b in AccentSwatches.Children.OfType<Border>())
            b.BorderBrush = string.Equals((string)b.Tag, cfg.Accent, StringComparison.OrdinalIgnoreCase) ? Brushes.White : Brushes.Transparent;
    }

    void ApplyAccent(Color c)
    {
        Brush B(Color x) { var b = new SolidColorBrush(x); b.Freeze(); return b; }
        Resources["Ac"] = B(c);
        Resources["AcBright"] = B(Lighten(c, .25));
        Resources["AcPill"] = B(WithAlpha(c, 0x66));
        Resources["AcSel"] = B(WithAlpha(c, 0x38));
        Resources["AcHover"] = B(WithAlpha(c, 0x40));
        Resources["AcGlowC"] = WithAlpha(c, 0x38);
        Resources["AcClearC"] = WithAlpha(c, 0);
        var edge = new LinearGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(c, 0x80), 0), new(Color.FromArgb(0x18, 255, 255, 255), .5), new(WithAlpha(c, 0x40), 1),
        }, new Point(0, 0), new Point(1, 1));
        edge.Freeze();
        Resources["GlassEdge"] = edge;
        AsciiCanvas.SetAccent(c);
    }

    void SetAccent(string hex)
    {
        if (ParseHex(hex) is not { } c) { AccentHex.Text = ""; return; }
        cfg.Accent = hex.StartsWith('#') ? hex : "#" + hex;
        cfg.Save();
        ApplyAccent(c);
        MarkAccentSwatch();
    }

    void AccentHex_Click(object s, RoutedEventArgs e) => SetAccent(AccentHex.Text);
    void AccentHex_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) SetAccent(AccentHex.Text); }

    // ---- window options ----
    void InitWindowOptions()
    {
        ApplyAccent(ParseHex(cfg.Accent) ?? ParseHex("#E0334C")!.Value);
        BuildAccentSwatches();
        Topmost = cfg.Topmost && !TestMode.Background;
        TopmostToggle.IsChecked = cfg.Topmost;
        TrayToggle.IsChecked = cfg.Tray;
        RememberWinToggle.IsChecked = cfg.RememberWindow;
        StartupToggle.IsChecked = IsStartupEnabled();
        if (cfg.Tray && !TestMode.Background) ShowTrayIcon(true);

        if (TestMode.Background)
        {
            // a test run: open just past the right edge of the screens, without focus, a taskbar button or an Alt+Tab entry
            ShowActivated = false;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = 1300; Height = 760;
            Left = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 200;
            Top = SystemParameters.VirtualScreenTop;
            return;
        }

        if (cfg.RememberWindow)
        {
            double px = WinForms.Screen.PrimaryScreen!.Bounds.Width / SystemParameters.PrimaryScreenWidth; // screen pixels per WPF unit
            var screens = WinForms.Screen.AllScreens.OrderByDescending(s => s.Primary).Select(s => s.WorkingArea)
                .Select(a => new Rect(a.X / px, a.Y / px, a.Width / px, a.Height / px)).ToArray();
            var (size, at) = PlaceWindow(cfg.WinLeft is { } l && cfg.WinTop is { } t ? new Point(l, t) : null, new Size(cfg.WinWidth, cfg.WinHeight), new Size(MinWidth, MinHeight), screens);
            (Width, Height) = (size.Width, size.Height);
            WindowStartupLocation = at != null ? WindowStartupLocation.Manual : WindowStartupLocation.CenterScreen;
            if (at is { } p) (Left, Top) = (p.X, p.Y);
            if (cfg.WinMaximized) Loaded += (_, _) => WindowState = WindowState.Maximized;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    /// <summary>
    /// The size and place to open with: as you left it if you could still grab its title bar there, else in the middle of
    /// the main screen (null). Never larger than the screen it opens on.
    /// </summary>
    /// <param name="screens">The parts of the screens windows can use, the main one first.</param>
    internal static (Size Size, Point? At) PlaceWindow(Point? at, Size size, Size min, Rect[] screens)
    {
        Rect? on = null;
        if (at is { } p)
            foreach (var s in screens)
            {
                var bar = Rect.Intersect(new Rect(p, new Size(Math.Max(min.Width, size.Width), 40)), s);
                if (!bar.IsEmpty && bar.Width >= 150 && bar.Height >= 20 && (on == null || s.Contains(p))) on = s;
            }
        var room = on ?? screens[0];
        var fit = new Size(Math.Max(min.Width, Math.Min(size.Width, room.Width)), Math.Max(min.Height, Math.Min(size.Height, room.Height)));
        if (on == null) at = null;
        else if (fit != size) at = new Point(Math.Max(room.X, Math.Min(at!.Value.X, room.Right - fit.Width)), Math.Max(room.Y, Math.Min(at.Value.Y, room.Bottom - fit.Height))); // a smaller screen: all of it in view
        return (fit, at);
    }

    /// <summary>In a low window the cover gets smaller, so neither it nor the controls below it are cut off.</summary>
    void NowGrid_SizeChanged(object s, SizeChangedEventArgs e)
    {
        double rest = NowColumn.Children.Cast<UIElement>().Sum(c => c.DesiredSize.Height) - ArtBox.Height;
        ArtBox.Width = ArtBox.Height = Math.Clamp(Math.Floor(e.NewSize.Height - rest), 120, 250);
    }

    void SaveWindowPlacement()
    {
        if (!cfg.RememberWindow || TestMode.Background) return;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty) return;
        cfg.WinLeft = r.Left; cfg.WinTop = r.Top; cfg.WinWidth = r.Width; cfg.WinHeight = r.Height;
        cfg.WinMaximized = WindowState == WindowState.Maximized;
    }

    static bool IsStartupEnabled()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) != null; }
        catch { return false; }
    }

    static void SetStartup(bool on)
    {
        if (TestMode.Background) return; // a test run never changes Windows' own settings
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue(RunName, false);
        }
        catch { }
    }

    /// <summary>Handles the toggles added for window behaviour. Returns false if the key isn't one of them.</summary>
    bool ApplyWindowSetting(string key, bool on)
    {
        switch (key)
        {
            case "Topmost": cfg.Topmost = on; Topmost = on && !TestMode.Background; return true;
            case "Startup": SetStartup(on); return true;
            case "Tray": cfg.Tray = on; ShowTrayIcon(on && !TestMode.Background); return true;
            case "RememberWin": cfg.RememberWindow = on; return true;
            default: return false;
        }
    }

    // ---- tray ----
    void ShowTrayIcon(bool on)
    {
        if (!on) { if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; } return; }
        if (tray != null) return;
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Show Nocturne", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Play / pause", null, (_, _) => _ = pb.TogglePauseAsync());
        menu.Items.Add("Next song", null, (_, _) => _ = pb.NextAsync());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => { quitting = true; Close(); });
        tray = new WinForms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = TrayText(Title),
            Visible = true,
            ContextMenuStrip = menu,
        };
        tray.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) RestoreFromTray(); };
    }

    void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>True when the close button should hide to the tray instead of quitting.</summary>
    bool HideToTrayInsteadOfClosing()
    {
        if (!cfg.Tray || quitting || tray == null) return false;
        Hide();
        if (visOpen) ToggleVisualizer(false); // nothing to draw while hidden
        return true;
    }
}
