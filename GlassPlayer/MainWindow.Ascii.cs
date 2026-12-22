using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GlassPlayer;

/// <summary>Settings for the ASCII background: its style, characters, colour, size, light, speed, and how much shows through the panels.</summary>
public partial class MainWindow
{
    DispatcherTimer? asciiSave;

    void InitAscii()
    {
        void Pills(WrapPanel to, string group, string[] names, string now, Action<string> pick)
        {
            foreach (var name in names)
            {
                var b = new RadioButton { GroupName = group, Content = name, Tag = name, IsChecked = name == now, Style = (Style)FindResource("Pill") };
                System.Windows.Automation.AutomationProperties.SetAutomationId(b, group + name);
                b.Checked += (_, _) => { pick(name); AsciiChanged(); };
                to.Children.Add(b);
            }
        }
        string Known(string v, string[] all) => all.Contains(v) ? v : all[0]; // an unknown name in the settings file
        var styles = AsciiArt.Styles.Select(s => s.Name).ToArray();
        string[] colours = { "Accent", "Grey", "Cover", "Rainbow" };
        cfg.AsciiStyle = Known(cfg.AsciiStyle, styles);
        cfg.AsciiChars = Known(cfg.AsciiChars, AsciiGlyphs.Sets);
        cfg.AsciiColour = Known(cfg.AsciiColour, colours);
        Pills(AsciiStyles, "AsciiStyle", styles, cfg.AsciiStyle, v => cfg.AsciiStyle = v);
        Pills(AsciiCharSets, "AsciiChars", AsciiGlyphs.Sets, cfg.AsciiChars, v => cfg.AsciiChars = v);
        Pills(AsciiColours, "AsciiColour", colours, cfg.AsciiColour, v => cfg.AsciiColour = v);
        AsciiMusicToggle.IsChecked = cfg.AsciiMusic;
        ShowAsciiSliders();
        foreach (var s in new[] { AsciiSizeSlider, AsciiLightSlider, AsciiSpeedSlider, SeeThroughSlider })
            s.ValueChanged += (_, _) =>
            {
                if (!ready) return;
                (cfg.AsciiSize, cfg.AsciiLight, cfg.AsciiSpeed, cfg.SeeThrough) = (AsciiSizeSlider.Value, AsciiLightSlider.Value / 100, AsciiSpeedSlider.Value / 100, SeeThroughSlider.Value / 100);
                AsciiChanged();
            };
        ApplyAsciiLook();
    }

    void ShowAsciiSliders()
    {
        AsciiSizeSlider.Value = cfg.AsciiSize;
        AsciiLightSlider.Value = cfg.AsciiLight * 100;
        AsciiSpeedSlider.Value = cfg.AsciiSpeed * 100;
        SeeThroughSlider.Value = cfg.SeeThrough * 100;
    }

    void AsciiChanged()
    {
        ApplyAsciiLook();
        if (asciiSave == null)
        {
            asciiSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) }; // not for every step of a slider
            asciiSave.Tick += (_, _) => { asciiSave.Stop(); cfg.Save(); };
        }
        asciiSave.Stop();
        asciiSave.Start();
    }

    void ApplyAsciiLook()
    {
        var l = AsciiCanvas.Look;
        (l.Style, l.Chars, l.Colour, l.Size, l.Light, l.Speed, l.Music) = (cfg.AsciiStyle, cfg.AsciiChars, cfg.AsciiColour,
            Math.Clamp(cfg.AsciiSize, 5, 16), Math.Clamp(cfg.AsciiLight, .1, 1), Math.Clamp(cfg.AsciiSpeed, .2, 2), cfg.AsciiMusic);
        AsciiWhat.Text = AsciiArt.Styles.First(s => s.Name == cfg.AsciiStyle).What + ".";
        AsciiSizeText.Text = $"{l.Size:0}";
        AsciiLightText.Text = $"{l.Light * 100:0}%";
        AsciiSpeedText.Text = $"{l.Speed * 100:0}%";
        double through = Math.Clamp(cfg.SeeThrough, 0, .5);
        SeeThroughText.Text = $"{through * 100:0}%";
        AsciiOptions.Visibility = cfg.AmbientGlow ? Visibility.Visible : Visibility.Collapsed;

        byte a = (byte)Math.Round(255 * (1 - through));
        var glass = new LinearGradientBrush(Color.FromArgb(a, 0x14, 0x14, 0x17), Color.FromArgb(a, 0x0D, 0x0D, 0x10), new Point(0, 0), new Point(1, 1));
        glass.Freeze();
        Resources["GlassFill"] = glass;
    }

    void AsciiReset_Click(object s, RoutedEventArgs e)
    {
        var d = new AppSettings();
        (cfg.AsciiSize, cfg.AsciiLight, cfg.AsciiSpeed, cfg.SeeThrough) = (d.AsciiSize, d.AsciiLight, d.AsciiSpeed, d.SeeThrough);
        bool was = ready;
        ready = false;
        ShowAsciiSliders();
        ready = was;
        foreach (var (panel, name) in new[] { (AsciiStyles, d.AsciiStyle), (AsciiCharSets, d.AsciiChars), (AsciiColours, d.AsciiColour) })
            panel.Children.OfType<RadioButton>().First(b => (string)b.Tag == name).IsChecked = true;
        AsciiMusicToggle.IsChecked = d.AsciiMusic;
        AsciiChanged();
    }

    /// <summary>Hands the song's cover to the ASCII scenes, as 64 x 64 dots.</summary>
    static void SetAsciiCover(BitmapSource? img)
    {
        if (img == null) { AsciiArt.SetCover(null); return; }
        const int n = AsciiArt.CoverSize;
        double side = Math.Min(img.PixelWidth, img.PixelHeight); // the middle square
        var square = new CroppedBitmap(img, new Int32Rect((int)(img.PixelWidth - side) / 2, (int)(img.PixelHeight - side) / 2, (int)side, (int)side));
        var small = new FormatConvertedBitmap(new TransformedBitmap(square, new ScaleTransform(n / side, n / side)), PixelFormats.Bgr32, null, 0);
        var dots = new byte[n * n * 4];
        small.CopyPixels(new Int32Rect(0, 0, Math.Min(n, small.PixelWidth), Math.Min(n, small.PixelHeight)), dots, n * 4, 0);
        AsciiArt.SetCover(dots);
    }
}
