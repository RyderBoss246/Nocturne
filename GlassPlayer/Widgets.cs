using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace GlassPlayer;

/// <summary>Small round badge showing which service a song comes from.</summary>
public sealed class SourceIcon : FrameworkElement
{
    public static readonly DependencyProperty ServiceProperty = DependencyProperty.Register(
        nameof(Service), typeof(string), typeof(SourceIcon), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public string Service { get => (string)GetValue(ServiceProperty); set => SetValue(ServiceProperty, value); }

    static Brush B(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
    static readonly Brush SpotifyGreen = B(0x1E, 0xD7, 0x60), YtRed = B(0xFF, 0x00, 0x33), ScOrange = B(0xFF, 0x55, 0x00), LocalGrey = B(0x55, 0x55, 0x60);

    protected override void OnRender(DrawingContext dc)
    {
        double s = Math.Min(ActualWidth, ActualHeight);
        if (s <= 0) return;
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        double r = s / 2;
        Point P(double x, double y) => new(c.X + (x - .5) * s, c.Y + (y - .5) * s);
        var white = Brushes.White;
        switch (Service)
        {
            case "Spotify":
            {
                dc.DrawEllipse(SpotifyGreen, null, c, r, r);
                var pen = new Pen(Brushes.Black, s * .085) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                double[] ys = { .38, .52, .65 };
                double[] ws = { .25, .21, .17 };
                for (int i = 0; i < 3; i++)
                {
                    var g = new StreamGeometry();
                    using (var x = g.Open())
                    {
                        x.BeginFigure(P(.5 - ws[i], ys[i]), false, false);
                        x.QuadraticBezierTo(P(.5, ys[i] - .09), P(.5 + ws[i], ys[i] + .03), true, true);
                    }
                    pen.Thickness = s * (.095 - i * .012);
                    dc.DrawGeometry(null, pen, g);
                }
                break;
            }
            case "YouTube Music":
            {
                dc.DrawEllipse(YtRed, null, c, r, r);
                dc.DrawEllipse(null, new Pen(white, s * .06), c, r * .58, r * .58);
                var g = new StreamGeometry();
                using (var x = g.Open()) { x.BeginFigure(P(.42, .35), true, true); x.LineTo(P(.66, .5), true, true); x.LineTo(P(.42, .65), true, true); }
                dc.DrawGeometry(white, null, g);
                break;
            }
            case "SoundCloud":
            {
                dc.DrawEllipse(ScOrange, null, c, r, r);
                dc.DrawEllipse(white, null, P(.6, .52), s * .15, s * .13);
                dc.DrawEllipse(white, null, P(.43, .56), s * .1, s * .09);
                dc.DrawRoundedRectangle(white, null, new Rect(P(.25, .55), P(.77, .66)), s * .05, s * .05);
                break;
            }
            default:
            {
                dc.DrawEllipse(LocalGrey, null, c, r, r);
                dc.DrawEllipse(white, null, P(.43, .64), s * .1, s * .08);
                dc.DrawRectangle(white, null, new Rect(P(.5, .3), P(.56, .64)));
                dc.DrawRectangle(white, null, new Rect(P(.5, .3), P(.67, .37)));
                break;
            }
        }
    }
}

/// <summary>
/// Signs in to YouTube in a small window and keeps only the youtube.com cookies (encrypted) so your
/// liked music and playlists can be read. Your password never touches Nocturne; you type it on Google's page.
/// </summary>
static class YtSignIn
{
    public static async Task<bool> RunAsync(Window owner)
    {
        var tcs = new TaskCompletionSource<bool>();
        var web = new WebView2();
        var w = new Window
        {
            Title = "Sign in to YouTube Music", Width = 500, Height = 700, Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.Black, Content = web
        };
        w.Loaded += async (_, _) =>
        {
            try
            {
                var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "webview-yt");
                var env = await CoreWebView2Environment.CreateAsync(null, root);
                await web.EnsureCoreWebView2Async(env);
                web.CoreWebView2.NavigationCompleted += async (_, _) =>
                {
                    if (tcs.Task.IsCompleted) return;
                    if (!web.Source.Host.EndsWith("youtube.com")) return;
                    var cm = web.CoreWebView2.CookieManager;
                    var all = (await cm.GetCookiesAsync("https://www.youtube.com")).Concat(await cm.GetCookiesAsync("https://music.youtube.com"))
                        .GroupBy(c => (c.Domain, c.Name, c.Path)).Select(g => g.First()).ToList();
                    if (!all.Any(c => c.Name.Contains("SAPISID"))) return; // not signed in yet
                    var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
                    foreach (var c in all)
                    {
                        long exp = c.IsSession ? 0 : (long)(c.Expires.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
                        sb.Append($"{c.Domain}\t{(c.Domain.StartsWith('.') ? "TRUE" : "FALSE")}\t{c.Path}\t{(c.IsSecure ? "TRUE" : "FALSE")}\t{exp}\t{c.Name}\t{c.Value}\n");
                    }
                    YtCookies.Save(sb.ToString());
                    tcs.TrySetResult(true);
                    w.Close();
                };
                web.CoreWebView2.Navigate("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fmusic.youtube.com%2F");
            }
            catch { tcs.TrySetResult(false); w.Close(); }
        };
        w.Closed += (_, _) => { tcs.TrySetResult(false); web.Dispose(); };
        w.Show();
        return await tcs.Task;
    }

    public static void SignOut()
    {
        YtCookies.Clear();
        try { Directory.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "webview-yt"), true); } catch { }
    }
}
