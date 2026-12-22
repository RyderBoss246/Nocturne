using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace GlassPlayer;

/// <summary>Cover image links at the size actually needed.</summary>
static class ArtUrls
{
    /// <summary>
    /// A small version of a cover, for list rows. Each service has its own way of asking for a smaller image;
    /// unknown links are returned unchanged.
    /// </summary>
    public static string? Small(string? url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        // YouTube Music / Google: "=w512-h512..." or "=s512" -> 120 px
        if (url.Contains("googleusercontent.com") || url.Contains("ggpht.com"))
            return Regex.IsMatch(url, @"=w\d+-h\d+") ? Regex.Replace(url, @"=w\d+-h\d+", "=w120-h120")
                 : Regex.IsMatch(url, @"=s\d+") ? Regex.Replace(url, @"=s\d+", "=s120") : url;
        // YouTube video thumbnails: the 320x180 version instead of the large ones
        if (url.Contains("i.ytimg.com/vi"))
            return Regex.Replace(url.Replace("/vi_webp/", "/vi/"), @"/[a-z0-9_]*default[^/]*$|/hq720[^/]*$", "/mqdefault.jpg");
        // SoundCloud: "-t500x500" -> "-large" (100 px)
        if (url.Contains("sndcdn.com")) return Regex.Replace(url, @"-(t\d+x\d+|crop|original)\.", "-large.");
        // Spotify: the size is coded in the file name: 640 px ("b273") -> 300 px ("1e02")
        if (url.Contains("i.scdn.co/image/ab67616d0000b273")) return url.Replace("ab67616d0000b273", "ab67616d00001e02");
        return url;
    }
}

/// <summary>
/// Cover images: downloaded once and kept on disk (%LocalAppData%\GlassPlayer\art), decoded at the size they are shown
/// (a 44 px row no longer holds a 640 px picture), and the most recent ones kept in memory.
/// At most 6 downloads run at a time; asking twice for the same cover shares one download.
/// </summary>
static class ArtCache
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "art");
    static readonly HttpClient Http = MakeHttp();
    static HttpClient MakeHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Nocturne");
        return h;
    }
    static readonly SemaphoreSlim downloads = new(6);
    static readonly object gate = new();
    static readonly Dictionary<string, Task<BitmapSource?>> loading = new();
    static readonly LinkedList<(string Key, BitmapSource Image)> recent = new(); // most recently used last
    static readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> byKey = new();
    const int MaxInMemory = 600; // ~600 small covers is about 20 MB

    static string Key(string url, int px) => px + "|" + url;
    static string FileFor(string url) => Path.Combine(Dir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))) + ".img");

    /// <summary>The cover if it is already decoded at this size (instant: no placeholder, no fade).</summary>
    public static BitmapSource? Peek(string url, int px)
    {
        lock (gate)
        {
            if (!byKey.TryGetValue(Key(url, px), out var node)) return null;
            recent.Remove(node);
            recent.AddLast(node);
            return node.Value.Image;
        }
    }

    public static Task<BitmapSource?> GetAsync(string url, int px)
    {
        var key = Key(url, px);
        lock (gate)
        {
            if (byKey.TryGetValue(key, out var node))
            {
                recent.Remove(node);
                recent.AddLast(node);
                return Task.FromResult<BitmapSource?>(node.Value.Image);
            }
            if (loading.TryGetValue(key, out var busy)) return busy;
            var task = Task.Run(() => LoadAsync(url, px, key));
            loading[key] = task;
            return task;
        }
    }

    static async Task<BitmapSource?> LoadAsync(string url, int px, string key)
    {
        try
        {
            byte[] bytes;
            var file = FileFor(url);
            if (File.Exists(file))
            {
                bytes = await File.ReadAllBytesAsync(file);
                try { File.SetLastAccessTimeUtc(file, DateTime.UtcNow); } catch { }
            }
            else
            {
                await downloads.WaitAsync();
                try { bytes = await Http.GetByteArrayAsync(url); }
                finally { downloads.Release(); }
                try
                {
                    Directory.CreateDirectory(Dir);
                    await File.WriteAllBytesAsync(file + ".tmp", bytes);
                    File.Move(file + ".tmp", file, true);
                }
                catch { } // a cover we can't save is still shown
            }
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (px > 0) img.DecodePixelHeight = px; // keeps the aspect ratio; covers are square, video thumbnails wide
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze(); // usable from the window's thread
            lock (gate)
            {
                byKey[key] = recent.AddLast((key, (BitmapSource)img));
                while (recent.Count > MaxInMemory) { byKey.Remove(recent.First!.Value.Key); recent.RemoveFirst(); }
            }
            return img;
        }
        catch { return null; } // missing or broken cover: the placeholder stays
        finally { lock (gate) loading.Remove(key); }
    }

    /// <summary>Keeps the disk cache small: above 200 MB, removes the covers not used for longest until it is under 150 MB.</summary>
    public static void Trim()
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            var files = new DirectoryInfo(Dir).GetFiles("*.img").OrderBy(f => f.LastAccessTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            if (total < 200L << 20) return;
            foreach (var f in files)
            {
                if (total < 150L << 20) break;
                total -= f.Length;
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }
}

/// <summary>
/// A rounded cover that loads in the background: a quiet placeholder until the picture arrives, then a short fade-in.
/// Covers seen before appear at once. Safe for list rows that get reused while scrolling.
/// </summary>
public sealed class Cover : Border
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(Cover), new PropertyMetadata(null, (d, _) => ((Cover)d).Reload()));
    public static readonly DependencyProperty PixelsProperty = DependencyProperty.Register(
        nameof(Pixels), typeof(int), typeof(Cover), new PropertyMetadata(96));

    public string? Url { get => (string?)GetValue(UrlProperty); set => SetValue(UrlProperty, value); }
    /// <summary>Decoded size in pixels: about twice the shown size, so it stays sharp on high-DPI screens.</summary>
    public int Pixels { get => (int)GetValue(PixelsProperty); set => SetValue(PixelsProperty, value); }

    /// <summary>Draw a small note where a song has no picture. Off where something else lies underneath.</summary>
    public bool Note { get; set; } = true;

    int gen;
    bool missing = true; // no picture: none given, or it didn't load

    async void Reload()
    {
        int g = ++gen;
        var url = Url;
        Missing(string.IsNullOrEmpty(url));
        if (missing) { Background = null; return; }
        if (ArtCache.Peek(url!, Pixels) is { } ready) { Show(ready, fade: false); return; }
        Background = null; // the placeholder underneath shows through
        var img = await ArtCache.GetAsync(url!, Pixels);
        if (g != gen) return; // the row now shows another song
        if (img == null) Missing(true); else Show(img, fade: true);
    }

    void Missing(bool on)
    {
        if (missing == on) return;
        missing = on;
        InvalidateVisual();
    }

    static readonly Typeface NoteFont = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Brush NoteBrush = FrozenNote();
    static Brush FrozenNote() { var b = new SolidColorBrush(Color.FromArgb(0x48, 255, 255, 255)); b.Freeze(); return b; }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (!missing || !Note || ActualHeight < 8) return;
        var t = new FormattedText("\uE8D6", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, NoteFont, ActualHeight * .38, NoteBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(t, new Point((ActualWidth - t.Width) / 2, (ActualHeight - t.Height) / 2));
    }

    void Show(BitmapSource img, bool fade)
    {
        var brush = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        Background = brush;
        if (fade) BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        else { BeginAnimation(OpacityProperty, null); Opacity = 1; }
    }
}
