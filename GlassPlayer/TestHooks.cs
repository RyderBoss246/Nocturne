using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlassPlayer;

// Everything in this file is for background test runs only (see TestMode). A normal launch never uses any of it.

/// <summary>
/// NOCTURNE_FAKE=&lt;an audio file&gt;: YouTube Music and SoundCloud are replaced by made-up ones whose songs all play that
/// file, and which can be told to be slow or to fail. Tests then need no internet and ask no real service for anything.
/// </summary>
sealed class FakeProvider : IProvider
{
    public static readonly string? Audio = TestMode.Background && Environment.GetEnvironmentVariable("NOCTURNE_FAKE") is { Length: > 0 } f ? f : null;
    /// <summary>How long that file is, for the songs' durations.</summary>
    static readonly int LengthMs = int.TryParse(Environment.GetEnvironmentVariable("NOCTURNE_FAKE_MS"), out var ms) ? ms : 0;

    public FakeProvider(string name) => Name = name;
    public string Name { get; }
    public bool Enabled => true;
    public int DelayMs, LinkDelayMs = 20, Searches, Resolves;
    public bool SearchFails;
    /// <summary>What songs play instead of the file: a link ("{n}" becomes a new number each time), "none" for no link, "throw" for an error.</summary>
    public string? Stream;

    public Track Song(string words, int i) => new($"{Name}-{words}-{i}", $"{words} {i}", $"{Name} artist {i % 7}", null, null, Name, null, LengthMs);

    public async Task<List<Track>> SearchAsync(string query)
    {
        Searches++;
        await Task.Delay(DelayMs);
        if (SearchFails) throw new HttpRequestException("No such host is known. (made up for this test)");
        return Enumerable.Range(1, 30).Select(i => Song(query, i)).ToList();
    }

    public async Task<string?> ResolveAsync(Track t)
    {
        Resolves++;
        await Task.Delay(LinkDelayMs);
        return Stream switch
        {
            null => Audio,
            "none" => null,
            "throw" => throw new HttpRequestException("No such host is known. (made up for this test)"),
            _ => Stream.Replace("{n}", Resolves.ToString()),
        };
    }
}

/// <summary>A pretend Spotify for the same runs: a clock, a play state and a volume of its own. It is "signed in" only when a test says so.</summary>
sealed class FakeSpotify(string? clientId) : Spotify(clientId)
{
    const int Length = 26000;
    public bool In, Deaf;      // signed in; its player no longer reacts to "resume"
    public string? Refuse;     // why songs won't start
    public int DelayMs = 200;
    public readonly List<string> Calls = new();
    string? uri;
    bool playing;
    long from;
    DateTime at;

    long Now => playing ? Math.Min(Length, from + (long)(DateTime.UtcNow - at).TotalMilliseconds) : from;
    void Set(bool play, long ms) => (from, at, playing) = (ms, DateTime.UtcNow, play);

    public static Track Song(int i) => new($"sp{i}", $"Spot {i}", "Spotify artist", null, null, "Spotify", $"spotify:track:{i}", Length);

    public override bool SignedIn => In;
    public override bool UsingWebPlayer => true;
    public override async Task<string> PlayAsync(string u, long startMs = 0)
    {
        Calls.Add(FormattableString.Invariant($"play {u[14..]} from {startMs} at {TargetVolume:0.00}"));
        await Task.Delay(DelayMs);
        if (Refuse != null) throw new PlayProblem(TroubleKind.Blocked, Refuse);
        uri = u;
        Set(true, startMs);
        return "Nocturne";
    }
    public override Task PauseAsync() { Calls.Add("pause"); Set(false, Now); return Task.CompletedTask; }
    public override Task ResumeAsync() { Calls.Add("resume"); if (!Deaf) Set(true, Now); return Task.CompletedTask; }
    public override Task SeekAsync(int ms) { Calls.Add("seek " + ms); Set(playing, ms); return Task.CompletedTask; }
    public override Task VolumeAsync(double v) { Calls.Add(FormattableString.Invariant($"volume {v:0.00}")); return Task.CompletedTask; }
    public override Task<(bool Playing, int Progress, int Duration, string? Uri)?> StateAsync()
    {
        if (playing && Now >= Length) Set(false, 0); // like the real one with nothing after the song
        return Task.FromResult<(bool Playing, int Progress, int Duration, string? Uri)?>((playing, (int)Now, Length, uri));
    }
}

/// <summary>
/// A pretend mouse: moves and presses handed to WPF's own input handling inside the test copy. Windows' real pointer,
/// and whatever you are doing with it, is never touched.
/// </summary>
static class TestMouse
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    /// <param name="spec">"move|down|up|rdown|rup ElementName x y" (from that element's top left corner)</param>
    public static string Send(Window w, string spec)
    {
        var a = spec.Split(' ');
        var source = (HwndSource)PresentationSource.FromVisual(w);
        var at = ((FrameworkElement)w.FindName(a[1])).TranslatePoint(new Point(double.Parse(a[2], CultureInfo.InvariantCulture), double.Parse(a[3], CultureInfo.InvariantCulture)), w);
        var px = source.CompositionTarget.TransformToDevice.Transform(at);
        // WPF asks Windows where the pointer is when something captures the mouse, and Windows won't say on a desktop that isn't
        // shown, so a drag would end as it starts. It doesn't ask once it believes the mouse is over the window: say so.
        var provider = typeof(PresentationSource).GetMethod("GetInputProvider", Any)!.Invoke(source, new object[] { typeof(MouseDevice) })!;
        provider.GetType().GetField("_active", Any)!.SetValue(provider, true);
        if (a[0] == "down") TestMode.MouseHeld = true;
        string press = a[0] switch { "down" => ", Button1Press", "up" => ", Button1Release", "rdown" => ", Button2Press", "rup" => ", Button2Release", _ => "" };
        var core = typeof(InputManager).Assembly;
        void Report(string actions)
        {
            var report = Activator.CreateInstance(core.GetType("System.Windows.Input.RawMouseInputReport")!, Any, null, new object[]
            {
                InputMode.Foreground, Environment.TickCount, source, Enum.Parse(core.GetType("System.Windows.Input.RawMouseActions")!, actions), (int)px.X, (int)px.Y, 0, IntPtr.Zero,
            }, null)!;
            var args = (InputEventArgs)Activator.CreateInstance(core.GetType("System.Windows.Input.InputReportEventArgs")!, Any, null, new object[] { Mouse.PrimaryDevice, report }, null)!;
            args.RoutedEvent = (RoutedEvent)typeof(InputManager).GetField("PreviewInputReportEvent", Any)!.GetValue(null)!;
            InputManager.Current.ProcessInput(args);
        }
        Report("Activate, AbsoluteMove");
        if (press.Length > 0) Report("AbsoluteMove" + press);
        if (a[0] == "up") TestMode.MouseHeld = false; // only now: a real mouse also moves to the spot with its button still down
        return $"over {(Mouse.DirectlyOver as FrameworkElement)?.GetType().Name}, held by {(Mouse.Captured as FrameworkElement)?.Name}";
    }
}

public partial class MainWindow
{
    /// <summary>The right-click menu that is open, for a picture of it (it is a little window of its own).</summary>
    internal FrameworkElement? TestOpenMenu => QueueList.ContextMenu is { IsOpen: true } q ? q : List.ContextMenu is { IsOpen: true } l ? l : null;

    FakeProvider? Fake(string name) => providers.TryGetValue(name, out var p) ? p as FakeProvider : null;

    /// <summary>A question or an action from a test, as "what|argument|argument"; the answer is plain text.</summary>
    internal string TestCommand(string cmd)
    {
        var a = cmd.Split('|');
        ListBox Of(string n) => n == "queue" ? QueueList : List;
        switch (a[0])
        {
            case "queue": // the whole queue: index | * for the current song | part | title | section title
                return string.Join("\n", pb.Queue.Select((q, i) => $"{i}|{(i == pb.Index ? "*" : "")}|{q.Origin}|{q.Title}|{q.Header}"));
            case "rows": // where the queue's rows are on screen: index | top | where the song starts | bottom
                return string.Join("\n", QueueRows().Select(r => FormattableString.Invariant($"{r.I}|{r.Top:0}|{r.Song:0}|{r.Bottom:0}")));
            case "drag": // the song being dragged | where it would land | drop line shown at | cursor label shown
                return FormattableString.Invariant($"{dragged?.Title}|{dragTo}|{(QueueDropLine.IsVisible ? Canvas.GetTop(QueueDropLine) : -1):0}|{QueueGhost.IsVisible}");
            case "listkey": // listkey|queue|3|Alt+Up
            {
                var parts = a[3].Split('+');
                var mods = ModifierKeys.None;
                foreach (var m in parts[..^1]) mods |= Enum.Parse<ModifierKeys>(m == "Ctrl" ? "Control" : m, true);
                return HandleListKey(Of(a[1]), int.Parse(a[2]), Enum.Parse<Key>(parts[^1], true), mods) ? "handled" : "ignored";
            }
            case "focusrow": // which row has the focus: its text
                return (FocusManager.GetFocusedElement(this) as ListBoxItem)?.DataContext?.ToString() ?? "";
            case "menu": // menu|queue|3 lists a row's right-click menu; menu|queue|3|Move up presses that entry
            {
                var list = Of(a[1]);
                if (!FillMenu(list, list.Items[int.Parse(a[2])])) return "";
                var rows = list.ContextMenu.Items.OfType<MenuItem>().ToList();
                if (a.Length > 3) rows.First(r => (string)r.Header == a[3]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                return string.Join("; ", rows.Select(r => r.Header + (r.IsEnabled ? "" : " (off)")));
            }
            case "openmenu": // openmenu|queue|3 really shows it (openmenu|queue| closes it again)
            {
                var list = Of(a[1]);
                bool open = a[2].Length > 0 && FillMenu(list, list.Items[int.Parse(a[2])]);
                list.ContextMenu.PlacementTarget = list;
                list.ContextMenu.IsOpen = open;
                return open ? "open" : "closed";
            }
            case "notice":
                return noticeOpen ? $"{NoticeText.Text}|{(NoticeBtn.IsVisible ? NoticeBtn.Content : "")}" : "";
            case "scroll": // scroll|list, or scroll|list|400 to go there
            {
                var sv = FindScroll(Of(a[1]))!;
                if (a.Length > 2) { sv.ScrollToVerticalOffset(double.Parse(a[2], CultureInfo.InvariantCulture)); sv.UpdateLayout(); }
                return sv.VerticalOffset.ToString("0", CultureInfo.InvariantCulture);
            }
            case "type": // types words into the search box, letter by letter, with no pause
                for (int n = 1; n <= a[1].Length; n++) SearchBox.Text = a[1][..n];
                return "ok";
            case "enter":
                Search_KeyDown(SearchBox, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                return "ok";
            case "gliding": // how many lists are still scrolling smoothly
                return scrollTargets.Count.ToString();
            case "height": // of a list, in its own units
                return Of(a[1]).ActualHeight.ToString("0", CultureInfo.InvariantCulture);
            case "tab": // tab|SoundCloud
                foreach (var b in new[] { AllBtn, YouTubeMusicBtn, SoundCloudBtn, SpotifyBtn, LibraryBtn }) if ((string)b.Tag == a[1]) b.IsChecked = true;
                return "ok";
            case "view": // what the left list shows
                return $"{viewKey}|{List.Items.Count}|{LoadBar.IsVisible}|{Status.Text}";
            case "items": // its rows
                return string.Join("\n", List.Items.Cast<object>().Select(x => x is Track t ? $"{t.Source}|{t.Title}" : x.ToString()));
            case "fake": // fake|SoundCloud|delay|3000, |fail|on, |stream|none, |slow|3000 (links), |count
            {
                if (Fake(a[1]) is not { } f) return "not a made-up service";
                if (a[2] == "delay") f.DelayMs = int.Parse(a[3]);
                if (a[2] == "fail") f.SearchFails = a[3] == "on";
                if (a[2] == "stream") f.Stream = a[3].Length > 0 ? a[3] : null;
                if (a[2] == "slow") f.LinkDelayMs = int.Parse(a[3]);
                return $"{f.Searches} searches, {f.Resolves} links";
            }
            case "context": // context|first|count: plays a made-up playlist of SoundCloud and YouTube Music songs from song "first"
            {
                var songs = Enumerable.Range(1, int.Parse(a[2])).Select(i => Fake(i % 2 == 0 ? "SoundCloud" : "YouTube Music")!.Song("List", i)).ToList();
                _ = pb.PlayContext(songs, int.Parse(a[1]), "Test list");
                return "ok";
            }
            case "playlist": // playlist|SoundCloud|<id> opens a public playlist in the list on the left
                _ = OpenPlaylistAsync(new PlaylistRef("Test list", a[1], a[2], null, ""));
                return "ok";
            case "enqueue": // enqueue|words|number
                pb.Enqueue(Fake("SoundCloud")!.Song(a[1], int.Parse(a[2])));
                return "ok";
            case "mix": // mix|first|YSLP: plays a list with a song from YouTube Music, SoundCloud, a file on this PC and Spotify
            {
                var songs = a[2].Select((c, i) => c switch
                {
                    'P' => FakeSpotify.Song(i + 1),
                    'L' => new Track("l" + i, $"File {i + 1}", "On this PC", null, null, "Local", FakeProvider.Audio),
                    'X' => new Track("x" + i, $"Gone {i + 1}", "On this PC", null, null, "Local", FakeProvider.Audio + ".gone"),
                    _ => Fake(c == 'S' ? "SoundCloud" : "YouTube Music")!.Song("Mix", i + 1),
                }).ToList();
                _ = pb.PlayContext(songs, int.Parse(a[1]), "Test mix");
                return "ok";
            }
            case "state": // playing | held | loading | position | song | sleep level | the note between the times | the times
                return $"{pb.TestState()}|{LoadNote.Text}|{Cur.Text}/{Dur.Text}";
            case "mods": // the modifier keys as this copy sees them
                return System.Windows.Input.Keyboard.Modifiers.ToString();
            case "songid":
                return $"{pb.Current?.Source}|{pb.Current?.T.Id}";
            case "seek":
                CommitSeek(long.Parse(a[1]));
                return "ok";
            case "play":
                _ = pb.PlayAt(int.Parse(a[1]));
                return "ok";
            case "press": // a click on a button, by its name
                ((ButtonBase)FindName(a[1])).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                return "ok";
            case "online": // online|off, online|on, online| for the truth
                Trouble.FakeOnline = a[1] switch { "on" => true, "off" => false, _ => null };
                return "ok";
            case "spotify": // spotify|in|on, |deaf|on, |refuse|why, |calls (and forgets them)
            {
                var f = (FakeSpotify)spotify;
                if (a[1] == "in") f.In = a[2] == "on";
                if (a[1] == "deaf") f.Deaf = a[2] == "on";
                if (a[1] == "refuse") f.Refuse = a[2].Length > 0 ? a[2] : null;
                var calls = string.Join("; ", f.Calls);
                if (a[1] == "calls") f.Calls.Clear();
                return calls;
            }
            case "eq": // eq|on, eq|off, eq|Rock, eq|band|3|6.5; tells what is set
            {
                if (a.Length > 3) MoveBand(int.Parse(a[2]), double.Parse(a[3], CultureInfo.InvariantCulture), true);
                else if (a.Length > 1) SetEq(a[1] != "off", a[1] is "on" or "off" ? null : a[1]);
                return $"{cfg.EqOn}|{cfg.EqPreset}|{string.Join(" ", EqCurve.Select(v => v.ToString(CultureInfo.InvariantCulture)))}|{EqBtn.Tag}";
            }
            case "eqfocus": // gives a band the keyboard focus
                FocusManager.SetFocusedElement(this, eqBands[int.Parse(a[1])]);
                return "ok";
            case "sleep": // sleep|12 seconds, sleep|song, sleep|off; tells what the panel shows and what is on the button
                if (a.Length > 1) SetSleep(a[1] switch { "off" => null, "song" => 0, var x => double.Parse(x, CultureInfo.InvariantCulture) / 60 });
                return $"{SleepValue.Text}|{SleepBtnText.Text}|{SleepBtn.Tag}";
            case "place": // place|left|top|width|height|screens as x,y,w,h;x,y,w,h
            {
                double N(string x) => double.Parse(x, CultureInfo.InvariantCulture);
                var screens = a[5].Split(';').Select(x => x.Split(',').Select(N).ToArray()).Select(r => new Rect(r[0], r[1], r[2], r[3])).ToArray();
                var (size, at) = PlaceWindow(a[1].Length > 0 ? new Point(N(a[1]), N(a[2])) : null, new Size(N(a[3]), N(a[4])), new Size(MinWidth, MinHeight), screens);
                return FormattableString.Invariant($"{size.Width}x{size.Height} {(at is { } p ? $"at {p.X},{p.Y}" : "centred")}");
            }
            case "status":
                return Status.Text;
            case "setting": // setting|Session|off flips a switch in Settings by its tag
            {
                static IEnumerable<ToggleButton> All(DependencyObject d) => LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>().SelectMany(c => c is ToggleButton t ? new[] { t } : All(c));
                All(Sheet).First(t => (string?)t.Tag == a[1]).IsChecked = a[2] == "on";
                return "ok";
            }
            case "bench": // bench|start, then bench|stop: how smoothly it draws; bench|graphics; bench|memory, bench|tidy
                switch (a[1])
                {
                    case "start": TestBench.Start(); return "ok";
                    case "stop": return TestBench.Stop();
                    case "graphics": return TestBench.Graphics();
                    default: return TestBench.Memory(a[1] == "tidy");
                }
            case "vis": // vis|Liquid or vis|Waves opens that visualizer, vis|off closes it
                switch (a[1])
                {
                    case "off": ToggleVisualizer(false); return "ok";
                    case "frames": return $"{Liquid.Frames}|{Vis.Frames}|{Root.Visibility}|{Ambient.Visibility}|{Liquid.Effect != null}|{Vis.Effect != null}"; // drawn so far by each, what is underneath, who uses the graphics card
                    case "plain": Scene.ForcePlain = a[2] == "on"; return "ok"; // the look without a graphics card, which a snapshot can show
                }
                cfg.VisStyle = a[1];
                if (visOpen) ApplyVisStyle(); else ToggleVisualizer(true);
                return "ok";
            case "updates": // updates|now looks for a newer version as if you pressed the button; then: what Settings says | the button | pages opened
                if (a[1] == "now") Update_Click(this, new RoutedEventArgs());
                return string.Join("|", UpdateDetail.Text, UpdateBtn.Content, updatePagesOpened, VersionText.Text, updateOpen ? "open" : "closed", UpdateTitle.Text, UpdateNote.Text, UpdateGo.Content, string.Join(" / ", ChangeList.Children.OfType<TextBlock>().Select(t => t.Text)));
            case "spotifyid": // spotifyid|<text> pastes that and presses Save; then: the note | the ID in use
                SpotifySetup.IsExpanded = true;
                if (a[1] != "?") { SpotifyIdBox.Text = a[1]; SpotifyIdSave_Click(this, new RoutedEventArgs()); }
                return $"{SpotifyIdNote.Text}|{spotify.ClientId}";
            case "names": // the taskbar's text | the tray icon's
                return $"{Title}|{TrayText(Title)}";
            case "traytext":
                return TrayText(a[1]);
            case "card": // card| what the corner card shows; card|C:\\x.png also saves its picture
                if (card != null && a[1].Length > 0)
                {
                    var el = (FrameworkElement)card.Content;
                    var pic = new System.Windows.Media.Imaging.RenderTargetBitmap((int)el.ActualWidth * 2, (int)el.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
                    pic.Render(el);
                    var png = new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(pic) } };
                    using var f = System.IO.File.Create(a[1]);
                    png.Save(f);
                }
                return card?.Now ?? "none";
            case "link": // link|service|id|address: what "Copy song link" would copy
                return SongLink(new Track(a[2], "", "", null, null, a[1], a[3])) ?? "none";
            case "copied":
                return copied ?? "";
            case "webview": // the version of the browser part that Spotify and the YouTube sign-in use (opens nothing)
                return Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString();
            case "lyricsfile": // lyricsfile|<path>: how many lines with word timing it finds in that file
                return Lyrics.ParseLyricsfile(System.IO.File.ReadAllText(a[1]))?.Count.ToString(CultureInfo.InvariantCulture) ?? "refused";
            case "sheet": // sheet|AsciiStyles opens Settings and scrolls to that part, sheet|off closes it
                ToggleSettings(a[1] != "off");
                if (a[1] != "off") Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => ((FrameworkElement)FindName(a[1])).BringIntoView());
                return "ok";
            case "ascii": // ascii|Style|Rain, ascii|Chars|Blocks, ascii|Colour|Cover picks that in Settings; ascii|size, light, speed or see|number moves the slider; ascii alone tells how the background is drawn
                if (a.Length < 3) return $"{cfg.AsciiStyle}|{cfg.AsciiChars}|{cfg.AsciiColour}|{AsciiBg.Frames}|{AsciiBg.Describe()}|{(Resources["GlassFill"] as LinearGradientBrush)!.GradientStops[0].Color.A}|{AsciiPreview.Frames}";
                if (a[1] == "cover") { SetAsciiCover(new BitmapImage(new Uri(a[2]))); return "ok"; }
                if (a[1] is "Style" or "Chars" or "Colour") (a[1] == "Style" ? AsciiStyles : a[1] == "Chars" ? AsciiCharSets : AsciiColours).Children.OfType<System.Windows.Controls.RadioButton>().First(b => (string)b.Tag == a[2]).IsChecked = true;
                else (a[1] switch { "size" => AsciiSizeSlider, "light" => AsciiLightSlider, "speed" => AsciiSpeedSlider, _ => SeeThroughSlider }).Value = double.Parse(a[2], CultureInfo.InvariantCulture);
                return "ok";
            case "sound": // sound|-20: made-up music that loud (dB) for everything that moves with it; sound|off
                if (a[1] == "off") { AudioAnalyzer.Shared.TestSound = null; return "ok"; }
                float gain = (float)Math.Pow(10, double.Parse(a[1], CultureInfo.InvariantCulture) / 20);
                AudioAnalyzer.Shared.TestSound = t => TestMusic.At(t, gain);
                return "ok";
            case "size": // size|2560|1440, or size|2560|1440|0|0 to also put it there (only drawn for real where a screen would be)
                (Width, Height) = (double.Parse(a[1], CultureInfo.InvariantCulture), double.Parse(a[2], CultureInfo.InvariantCulture));
                if (a.Length > 4) (Left, Top) = (double.Parse(a[3], CultureInfo.InvariantCulture), double.Parse(a[4], CultureInfo.InvariantCulture));
                return $"{ActualWidth}x{ActualHeight} at {Left},{Top}, dpi {VisualTreeHelper.GetDpi(this).DpiScaleX}";
            case "close": // the real thing: exit animation, saving and all
                Dispatcher.BeginInvoke(Close);
                return "ok";
            case "enqueueauto": // autoplay songs, without asking anybody for them
                foreach (var i in Enumerable.Range(1, int.Parse(a[1]))) pb.Queue.Add(new QueueItem(Fake("SoundCloud")!.Song("Auto", i), QueueOrigin.Radio));
                return "ok";
            default: return "unknown";
        }
    }
}
