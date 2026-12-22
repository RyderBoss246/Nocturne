using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GlassPlayer;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    static Brush Freeze(Brush b) { b.Freeze(); return b; }

    readonly AppSettings cfg = AppSettings.Load();
    readonly Dictionary<string, IProvider> providers = new();
    readonly Spotify spotify;
    readonly SoundCloud soundCloud;
    readonly Playback pb;
    readonly Library lib;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer volDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    string? lastSearch; // what the list shows (or is fetching): "mode|words"

    string mode = "All";
    int searchGen;
    bool settingsOpen, importOpen, visOpen, tickBusy, ready;
    List<PlaylistRef> libraryItems = new();
    List<Track> shownTracks = new();

    public MainWindow()
    {
        InitializeComponent();

        _ = System.Threading.Tasks.Task.Run(Cache.Cleanup); // remove songs older versions downloaded
        _ = Task.Run(ArtCache.Trim);                          // keep the cover cache on disk small
        _ = Task.Run(Lyrics.Trim);                            // and the saved lyrics
        _ = Task.Run(async () => { try { await Dlp.EnsureAsync(); } catch { } }); // get yt-dlp ready before the first song is clicked
        cfg.SpotifyClientId ??= Config.Get("SPOTIFY_CLIENT_ID"); // from config.json, once
        soundCloud = new SoundCloud();
        spotify = FakeProvider.Audio != null ? new FakeSpotify() : new Spotify { PreferApp = cfg.SpotifyApp, ClientId = cfg.SpotifyClientId };
        foreach (IProvider p in new IProvider[] { new YouTubeMusic(), soundCloud, spotify, new LocalFiles() })
            providers[p.Name] = FakeProvider.Audio != null && p is (YouTubeMusic or SoundCloud) ? new FakeProvider(p.Name) : p; // (made-up services: test runs only)
        Spotify.AutoLaunch = cfg.LaunchSpotify && !TestMode.Background;
        spotify.Web = TestMode.Background ? null : new WebPlayer(Web, spotify);
        lib = new Library(spotify, soundCloud) { ScProfile = cfg.SoundCloudProfile };

        if (cfg.RememberVolume) Volume.Value = cfg.Volume;
        pb = new Playback(Dispatcher, providers, spotify)
        {
            CrossfadeMs = cfg.CrossfadeSec * 1000,
            AutoAdvance = cfg.Autoplay,
            RadioEnabled = cfg.Radio,
            Volume = Volume.Value,
            Rate = cfg.Speed,
            KeepPitch = cfg.KeepPitch,
        };
        pb.Warm();
        pb.TrackChanged += OnTrackChanged;
        pb.PlayingChanged += SetPlaying;
        InitSpeed();
        InitEq();
        InitSleep();
        InitPopovers();
        pb.Status += m => Status.Text = m;
        QueueList.ItemsSource = pb.Queue;

        AutoplayToggle.IsChecked = cfg.Autoplay;
        RadioToggle.IsChecked = cfg.Radio;
        pb.SetShuffle(cfg.Shuffle);
        ShuffleBtn.IsChecked = cfg.Shuffle;
        ReshuffleBtn.Visibility = cfg.Shuffle ? Visibility.Visible : Visibility.Collapsed;
        LaunchToggle.IsChecked = cfg.LaunchSpotify;
        VolumeToggle.IsChecked = cfg.RememberVolume;
        SessionToggle.IsChecked = cfg.RememberSession;
        GlowToggle.IsChecked = cfg.AmbientGlow;
        AutoVisToggle.IsChecked = cfg.AutoVisualizer;
        SpotifyAppToggle.IsChecked = cfg.SpotifyApp;
        CrossfadeSlider.Value = cfg.CrossfadeSec;
        if (cfg.VisStyle == "Waves") StyleWaves.IsChecked = true; else StyleLiquid.IsChecked = true;
        ApplyVisStyle();
        CrossfadeText.Text = cfg.CrossfadeSec == 0 ? "off" : $"{cfg.CrossfadeSec} s";
        ScProfileBox.Text = cfg.SoundCloudProfile ?? "";
        AsciiBg.AutoStart = cfg.AmbientGlow;
        if (!cfg.AmbientGlow) Ambient.Opacity = 0;

        InitAscii();
        InitWindowOptions();
        InitUpdates(); // is there a newer Nocturne? (MainWindow.Updates.cs)
        ready = true;
        AllBtn.IsChecked = true;

        StateChanged += (_, _) =>
        {
            Shell.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0); // borderless windows overhang the screen when maximised
            MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
            System.Windows.Automation.AutomationProperties.SetName(MaxBtn, WindowState == WindowState.Maximized ? "Restore" : "Maximize");
            MaxBtn.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
        };

        foreach (var v in new[] { SideLyrics, BigLyrics })
        {
            v.SeekRequested += CommitSeek;                            // click a line: the song jumps there
            v.RetryRequested += () => { if (pb.Current is { } q) _ = LoadLyricsAsync(q.T); };
        }
        Seek.UserChanged += v => Cur.Text = Fmt((long)(v * 1000));   // preview the time while dragging
        Seek.UserCommitted += v => CommitSeek((long)(v * 1000));     // seek once, when you let go
        Volume.UserChanged += OnVolumeChanged;                        // volume follows the drag live
        volDebounce.Tick += async (_, _) => { volDebounce.Stop(); await pb.SpotifyVolumeAsync(); };
        // search as you type, once you pause for a moment (each search asks every service, so not on every key)
        searchDebounce.Tick += (_, _) => { searchDebounce.Stop(); AutoSearch(); };
        SearchBox.TextChanged += (_, _) => { searchDebounce.Stop(); searchDebounce.Start(); };

        timer.Tick += async (_, _) =>
        {
            if (visOpen) { VisClock.Text = DateTime.Now.ToString("HH:mm"); VisDate.Text = DateTime.Now.ToString("ddd d MMM"); }
            SleepTick();
            if (tickBusy) return;
            tickBusy = true;
            try
            {
                var (pos, len) = await pb.TickAsync();
                pos = HeldSeekPosition(pos);
                if (len > 0)
                {
                    Seek.Maximum = len / 1000.0;
                    if (!Seek.IsDragging) { Seek.Value = pos / 1000.0; Cur.Text = Fmt(pos); } // never fight the user's drag
                    Dur.Text = Fmt(len);
                    VisTime.Text = $"{Fmt(pos)} / {Fmt(len)}";
                    if (lyricsFullOpen) { BigCur.Text = Cur.Text; BigDur.Text = Dur.Text; BigProgress.Width = 300 * Math.Clamp((Seek.IsDragging ? Seek.Value * 1000 : pos) / (double)len, 0, 1); }
                    if (len - pos < 40000) LyricsAhead();
                }
                UpdateLyrics(pos);
                SessionTick(len);
            }
            finally { tickBusy = false; }
        };
        timer.Start();

        InitKeys(); // keyboard shortcuts (MainWindow.Keys.cs) and the repeat button
        InitQueue(); // right-click menus, list keys and drag to reorder (MainWindow.Queue.cs)
        InitNotice(); // short messages at the bottom (MainWindow.Notice.cs)
        InitSession(); // the queue and song you left, and songs that won't play (MainWindow.Session.cs)
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int dark = 1, round = 2;
        DwmSetWindowAttribute(hwnd, 20, ref dark, 4);    // dark title bar / borders
        DwmSetWindowAttribute(hwnd, 33, ref round, 4);   // rounded window corners (Windows 11)
        // a background test run is never activated by Windows (when another window closes or minimises, say)
        if (TestMode.Background) SetWindowLongPtr(hwnd, -20, (IntPtr)((long)GetWindowLongPtr(hwnd, -20) | 0x08000000)); // GWL_EXSTYLE |= WS_EX_NOACTIVATE
        TestSnapshots.Enable(this); // test runs only
    }

    bool closing;
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!closing && HideToTrayInsteadOfClosing()) { e.Cancel = true; return; }
        if (!closing)
        {
            SaveWindowPlacement();
            e.Cancel = true; // play the exit animation first, then close for real
            closing = true;
            Anim(Root, OpacityProperty, 0, 220);
            Anim(Ambient, OpacityProperty, 0, 220);
            Anim(VisOverlay, OpacityProperty, 0, 220);
            Anim(RootScale, ScaleTransform.ScaleXProperty, .96, 240);
            Anim(RootScale, ScaleTransform.ScaleYProperty, .96, 240);
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            t.Tick += (_, _) => { t.Stop(); Close(); };
            t.Start();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        cfg.Volume = Volume.Value;
        cfg.Save();
        SaveSession(now: true);
        ShowTrayIcon(false);
        base.OnClosed(e);
        Environment.Exit(0); // make sure no background audio/web processes keep Nocturne alive
    }

    static string Fmt(long ms) { var t = TimeSpan.FromMilliseconds(ms); return $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }

    // ---- animation helpers ----
    internal static void Anim(IAnimatable target, DependencyProperty prop, double to, int ms = 350, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (done != null) a.Completed += (_, _) => done();
        target.BeginAnimation(prop, a);
    }

    static void Fade(UIElement el, double from, double to, int ms)
        => el.BeginAnimation(OpacityProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    async Task AnimateResultsAsync()
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        for (int i = 0; i < Math.Min(List.Items.Count, 14); i++)
        {
            if (List.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem c) continue;
            var tt = new TranslateTransform(0, 14);
            c.RenderTransform = tt;
            var begin = TimeSpan.FromMilliseconds(i * 14);
            // a row waits for its turn unseen (with a plain start delay it would already show, then vanish and come in)
            DoubleAnimationUsingKeyFrames Come(double from, double to, int ms) => new()
            {
                KeyFrames =
                {
                    new DiscreteDoubleKeyFrame(from, TimeSpan.Zero),
                    new DiscreteDoubleKeyFrame(from, begin),
                    new EasingDoubleKeyFrame(to, begin + TimeSpan.FromMilliseconds(ms), ease),
                },
            };
            c.BeginAnimation(OpacityProperty, Come(0, 1, 200));
            tt.BeginAnimation(TranslateTransform.YProperty, Come(14, 0, 260));
        }
    }

    static BitmapImage? Img(string? url, int decodeWidth = 0)
    {
        if (string.IsNullOrEmpty(url)) return null;
        try
        {
            var b = new BitmapImage();
            b.BeginInit();
            b.UriSource = new Uri(url);
            if (decodeWidth > 0) b.DecodePixelWidth = decodeWidth;
            b.EndInit();
            return b;
        }
        catch { return null; }
    }

    // ---- smooth scrolling (song list and lyrics) ----
    ScrollViewer? listScroll;
    readonly Dictionary<ScrollViewer, double> scrollTargets = new();
    readonly System.Diagnostics.Stopwatch glideClock = new(); // since the last request to scroll

    static ScrollViewer? FindScroll(DependencyObject d)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is ScrollViewer sv) return sv;
            var r = FindScroll(c);
            if (r != null) return r;
        }
        return null;
    }

    void SmoothScroll(ScrollViewer sv, double target)
    {
        bool idle = scrollTargets.Count == 0;
        scrollTargets[sv] = Math.Clamp(target, 0, sv.ScrollableHeight);
        glideClock.Restart();
        if (idle) CompositionTarget.Rendering += ScrollStep;
    }

    void ScrollStep(object? s, EventArgs e)
    {
        bool late = glideClock.ElapsedMilliseconds > 2000; // a glide takes under a second: never let one go on for good
        foreach (var (sv, target) in scrollTargets.ToList())
        {
            double goal = Math.Clamp(target, 0, sv.ScrollableHeight); // the list may be shorter by now, with the old target out of reach
            double diff = goal - sv.VerticalOffset;
            if (Math.Abs(diff) < 0.5 || late || !sv.IsVisible) { sv.ScrollToVerticalOffset(goal); scrollTargets.Remove(sv); }
            else sv.ScrollToVerticalOffset(sv.VerticalOffset + diff * 0.16);
        }
        if (scrollTargets.Count == 0) CompositionTarget.Rendering -= ScrollStep;
    }

    void List_PreviewMouseWheel(object s, MouseWheelEventArgs e)
    {
        var sv = s == List ? listScroll ??= FindScroll(List) : queueScroll ??= FindScroll(QueueList); // (or the layer over the queue while you drag a song)
        if (sv == null) return;
        e.Handled = true;
        double from = scrollTargets.TryGetValue(sv, out var t) ? t : sv.VerticalOffset;
        SmoothScroll(sv, from - e.Delta * 0.9);
    }

    // ---- browse: search and library ----
    void Provider_Checked(object s, RoutedEventArgs e)
    {
        if (!ready || s is not RadioButton { Tag: string name }) return;
        mode = name;
        if (mode == "Library") _ = openPlaylist != null ? OpenPlaylistAsync(openPlaylist) : ShowLibraryAsync(); // back to where you were
        else if (SearchBox.Text.Trim().Length > 0) _ = SearchAsync();
        else ShowItems(new List<object>(), "Search for a song or artist.", false);
    }

    void Search_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        searchDebounce.Stop();
        if (mode == "Library") AllBtn.IsChecked = true; // searching from Library searches everything
        else _ = SearchAsync(refresh: true);            // Enter on the same words asks the services again
    }

    /// <summary>The search a pause in typing starts: not for one letter, not the same words again, never a sign-in.</summary>
    void AutoSearch()
    {
        var q = SearchBox.Text.Trim();
        if (mode == "Library")                              // the Library stays put; Enter searches everything
        {
            if (q.Length > 1) Status.Text = "Press Enter to search every service.";
            return;
        }
        if (mode == "Spotify" && !spotify.SignedIn) return; // would open a browser to sign in: only when you press Enter
        if (q.Length == 0)
        {
            if (listContext == null) { searchGen++; lastSearch = null; ShowLoading(false); ShowItems(new List<object>(), "Search for a song or artist.", false); }
            return;
        }
        if (q.Length < 2 || $"{mode}|{q}" == lastSearch) return;
        _ = SearchAsync();
    }

    // The list on screen: search results (null) or a playlist/import (its name), which decides what a click does.
    string? listContext;

    // What the list shows ("search|All|fox", "library", "pl:Spotify:liked"), and how far each of those was scrolled, so
    // coming back to a search or a playlist finds it where you left it.
    string viewKey = "";
    readonly Dictionary<string, double> scrolledTo = new();
    // searches made since Nocturne opened: going back to one shows it at once, without asking the services again
    readonly Dictionary<string, (List<object> Items, string Note, DateTime At)> searches = new();
    static readonly TimeSpan SearchKept = TimeSpan.FromMinutes(20), ListFresh = TimeSpan.FromMinutes(5);

    /// <param name="calm">Shows the rows at once, without the entrance animation (for lists you have already seen).</param>
    void ShowItems(List<object> items, string message, bool playlistBar, string? context = null, string view = "", bool calm = false)
    {
        listScroll ??= FindScroll(List);
        if (listScroll != null && viewKey.Length > 0) scrolledTo[viewKey] = listScroll.VerticalOffset;
        viewKey = view;
        listContext = context;
        List.ItemsSource = new ObservableCollection<object>(items); // can grow while a playlist is still loading
        Status.Text = message;
        ListBar.Visibility = playlistBar ? Visibility.Visible : Visibility.Collapsed;
        BackBtn.Visibility = libraryItems.Count > 0 && mode == "Library" ? Visibility.Visible : Visibility.Hidden;
        shownTracks = items.OfType<Track>().ToList();
        double back = view.Length > 0 && scrolledTo.TryGetValue(view, out var y) ? y : 0;
        if (listScroll != null)
        {
            scrollTargets.Remove(listScroll); // a scroll still gliding belonged to the old list
            if (back > 0) List.UpdateLayout(); // the new rows must exist before the list can scroll to them
            listScroll.ScrollToVerticalOffset(back);
        }
        if (!calm && back == 0) _ = AnimateResultsAsync();
    }

    /// <summary>Adds the songs that arrived since the last update to the end of the list (no jump back to the top).</summary>
    void AppendItems(List<Track> soFar, string message)
    {
        Status.Text = message;
        if (List.ItemsSource is not ObservableCollection<object> items) return;
        for (int i = shownTracks.Count; i < soFar.Count; i++) { items.Add(soFar[i]); shownTracks.Add(soFar[i]); }
    }

    /// <summary>The thin loading line along the top of the list.</summary>
    void ShowLoading(bool on)
    {
        if (on)
        {
            LoadBar.Visibility = Visibility.Visible;
            double w = Math.Max(200, List.ActualWidth);
            LoadBarX.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-90, w, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            LoadBarX.BeginAnimation(TranslateTransform.XProperty, null); // stop: no animation runs when nothing loads
            LoadBar.Visibility = Visibility.Collapsed;
        }
    }

    static string SearchKey(string mode, string words) => $"search|{mode}|{words.ToLowerInvariant()}";

    /// <summary>
    /// Searches the chosen service, or all of them at once. Words searched before show their results at once, scrolled
    /// where you left them. One slow or broken service never holds up the others.
    /// </summary>
    const string NoResults = "No results. Try different words.";

    void KeepSearch(string key, List<object> items, string note)
    {
        if (searches.Count >= 80) searches.Remove(searches.MinBy(x => x.Value.At).Key);
        searches[key] = (items, note, DateTime.UtcNow);
    }

    async Task SearchAsync(bool refresh = false)
    {
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        int g = ++searchGen;
        lastSearch = $"{mode}|{q}";
        string key = SearchKey(mode, q);
        if (!refresh && searches.TryGetValue(key, out var was) && DateTime.UtcNow - was.At < SearchKept)
        {
            ShowLoading(false);
            ShowItems(was.Items, was.Note, false, view: key, calm: true);
            return;
        }
        string[] names = mode == "All" ? new[] { "YouTube Music", "SoundCloud", "Spotify" } : new[] { mode };
        if (mode == "All" && !(spotify.Enabled && spotify.SignedIn)) names = names.Where(n => n != "Spotify").ToArray();
        Status.Text = mode == "Spotify" && !spotify.SignedIn ? "Approve Nocturne in your browser to connect Spotify…" : "Searching…";
        ShowLoading(true);

        var found = new List<Track>?[names.Length]; // null = no answer yet
        var failed = new List<string>();
        Exception? why = null;
        async Task Ask(int i)
        {
            try
            {
                if (names[i] == "Spotify" && !spotify.SignedIn) { await spotify.ConnectAsync(); Status.Text = "Searching…"; } // (this may take you a while)
                found[i] = await providers[names[i]].SearchAsync(q).WaitAsync(TimeSpan.FromSeconds(12));
            }
            catch (Exception ex) { found[i] = new(); failed.Add(names[i]); why = ex; }
        }
        var jobs = Enumerable.Range(0, names.Length).Select(Ask).ToList();
        var everyone = Task.WhenAll(jobs);
        // the services usually answer within moments of each other: wait that long, not for the slowest one
        while (!found.Any(f => f is { Count: > 0 }) && jobs.Where(j => !j.IsCompleted).ToList() is { Count: > 0 } open) await Task.WhenAny(open);
        if (!everyone.IsCompleted) await Task.WhenAny(everyone, Task.Delay(700));
        if (g != searchGen) return;

        // best result from each service, then the next best, ... (All shows the 10 best of each; a service's own tab shows the rest)
        int most = names.Length > 1 ? 10 : 100;
        List<object> Mix(IEnumerable<List<Track>?> lists)
        {
            var here = lists.OfType<List<Track>>().ToList();
            var mixed = new List<object>();
            for (int i = 0; i < most; i++)
                foreach (var l in here)
                    if (i < l.Count) mixed.Add(l[i]);
            return mixed;
        }
        var shown = found.ToList();
        var items = Mix(shown);
        if (items.Count > 0 || everyone.IsCompleted) ShowItems(items, "", false, view: key);
        if (!everyone.IsCompleted)
        {
            // a late service's songs go at the end, so nothing moves under your cursor
            Status.Text = "Still waiting for " + string.Join(" and ", names.Where((_, i) => found[i] == null)) + "…";
            await everyone;
            if (g != searchGen) return;
            items.AddRange(Mix(found.Where((_, i) => shown[i] == null)));
            AppendItems(items.Cast<Track>().ToList(), "");
        }
        string note = failed.Count == 0 ? (items.Count == 0 ? NoResults : "")
                    : failed.Count < names.Length ? $"{string.Join(" and ", failed)} didn't answer, so {(failed.Count == 1 ? "its" : "their")} songs are missing here. Press Enter to try again."
                    : names.Length > 1 && await Trouble.OnlineAsync() ? "None of the services answered. Press Enter to try again."
                    : await Trouble.SayAsync(why!, names[0]) + " Press Enter to try again.";
        if (g != searchGen) return;
        ShowLoading(false);
        Status.Text = note;
        // each service's full list is kept too, so its own tab shows it at once instead of asking for the same songs again
        for (int i = 0; names.Length > 1 && i < names.Length; i++)
            if (!failed.Contains(names[i])) KeepSearch(SearchKey(names[i], q), found[i]!.Take(100).ToList<object>(), found[i]!.Count == 0 ? NoResults : "");
        if (failed.Count > 0) { lastSearch = null; searches.Remove(key); return; } // incomplete: ask again next time
        KeepSearch(key, items, note);
    }

    /// <summary>Shows the saved copy of each service's library instantly, then swaps in fresh lists as they arrive.</summary>
    async Task ShowLibraryAsync(bool refresh = false)
    {
        int g = ++searchGen;
        openPlaylist = null;
        if (!refresh && libraryItems.Count > 0 && DateTime.UtcNow - libraryAt < ListFresh)
        {
            ShowLoading(false);
            ShowItems(libraryItems.Cast<object>().ToList(), "", false, view: "library", calm: true);
            return;
        }
        var jobs = new (string Key, bool On, Func<Task<List<PlaylistRef>>> Load)[]
        {
            ("lib:Spotify", spotify.Enabled && spotify.SignedIn, lib.SpotifyAsync),
            ("lib:YouTube Music", YtCookies.Exists, lib.YouTubeAsync),
            ("lib:SoundCloud:" + cfg.SoundCloudProfile, !string.IsNullOrWhiteSpace(cfg.SoundCloudProfile), lib.SoundCloudAsync),
        };
        var parts = jobs.Select(j => j.On ? ListCache.Get<List<PlaylistRef>>(j.Key) ?? new() : new List<PlaylistRef>()).ToArray();
        void Render(string msg)
        {
            libraryItems = parts.SelectMany(x => x).ToList();
            if (List.ItemsSource is IEnumerable<object> cur && cur.SequenceEqual(libraryItems)) { Status.Text = msg; return; } // nothing changed: don't flicker
            ShowItems(libraryItems.Cast<object>().ToList(), msg, false, view: "library", calm: viewKey == "library");
        }
        bool any = parts.Any(p => p.Count > 0);
        Render(any ? "Refreshing…" : "Loading your library…");
        ShowLoading(true);

        var errors = new List<string>();
        await Task.WhenAll(jobs.Select(async (j, i) =>
        {
            if (!j.On) return;
            try
            {
                var fresh = await j.Load();
                ListCache.Set(j.Key, fresh);
                if (g != searchGen) return;
                parts[i] = fresh;
                Render("Refreshing…");
            }
            catch (Exception ex) { errors.Add(await SayForAsync(ex, j.Key[4..].Split(':')[0])); }
        }));
        if (g != searchGen) return;
        ShowLoading(false);
        if (errors.Count == 0) libraryAt = DateTime.UtcNow;
        Render(libraryItems.Count == 0 && errors.Count == 0
            ? "Nothing here yet. In Settings, connect Spotify, sign in to YouTube Music or add your SoundCloud profile."
            : string.Join("\n", errors.Distinct()));
    }

    PlaylistRef? openPlaylist;      // the one open in the Library, so coming back to the Library shows it again
    DateTime libraryAt;             // when the library list was last loaded in full
    readonly Dictionary<string, DateTime> playlistAt = new(); // and each playlist

    /// <summary>F5: loads what the list shows again (a search, the library or a playlist).</summary>
    void RefreshList()
    {
        if (mode == "Library") _ = openPlaylist != null ? OpenPlaylistAsync(openPlaylist, refresh: true) : ShowLibraryAsync(refresh: true);
        else _ = SearchAsync(refresh: true);
    }

    /// <summary>An account was connected or removed: lists and searches loaded before may be out of date.</summary>
    void ForgetLists()
    {
        searches.Clear();
        playlistAt.Clear();
        libraryAt = default;
        lastSearch = null;
        openPlaylist = null; // it may belong to the account that just changed
    }

    // playlists being loaded right now: opening the same one again shares the download instead of starting another
    readonly Dictionary<string, Task<List<Track>>> loadingLists = new();

    /// <summary>
    /// Opens a playlist: a saved copy shows at once (then quietly refreshes); otherwise the first songs show
    /// while the rest load, so a big playlist never feels frozen.
    /// </summary>
    async Task OpenPlaylistAsync(PlaylistRef p, bool refresh = false)
    {
        int g = ++searchGen;
        openPlaylist = p;
        var key = $"pl:{p.Source}:{p.Key}";
        var cached = ListCache.Get<List<Track>>(key);
        bool fromCache = cached is { Count: > 0 };
        bool fresh = fromCache && !refresh && playlistAt.TryGetValue(key, out var at) && DateTime.UtcNow - at < ListFresh;
        if (fromCache) ShowItems(cached!.Cast<object>().ToList(), CountText(p, cached!.Count) + (fresh ? "" : " · refreshing…"), true, p.Name, key, calm: refresh || scrolledTo.ContainsKey(key));
        else ShowItems(new List<object>(), $"Loading {p.Name}…", true, p.Name, key);
        if (fresh) { ShowLoading(false); return; } // loaded moments ago
        ShowLoading(true);
        try
        {
            Action<List<Track>>? partial = fromCache ? null : soFar => Dispatcher.InvokeAsync(() =>
            {
                if (g == searchGen) AppendItems(soFar, $"{p.Name} · {soFar.Count} songs so far, loading the rest…");
            });
            if (!loadingLists.TryGetValue(key, out var load)) loadingLists[key] = load = lib.TracksAsync(p, partial);
            List<Track> tracks;
            try { tracks = await load; }
            finally { loadingLists.Remove(key); }
            ListCache.Set(key, tracks);
            playlistAt[key] = DateTime.UtcNow;
            if (g != searchGen) return;
            string msg = CountText(p, tracks.Count);
            if (!fromCache) AppendItems(tracks, msg);                                // add whatever came after the last update
            else if (cached!.SequenceEqual(tracks)) Status.Text = msg;               // saved copy was right: keep your scroll position
            else ShowItems(tracks.Cast<object>().ToList(), msg, true, p.Name, key, calm: true); // the playlist changed since last time
        }
        catch (Exception ex)
        {
            var why = await SayForAsync(ex, p.Source);
            if (g != searchGen) return;
            Status.Text = fromCache ? $"{p.Name} · {cached!.Count} songs, as saved last time. {why}" : why;
        }
        finally { if (g == searchGen) ShowLoading(false); }
    }

    /// <summary>"Likes · 212 songs", and how many more of them SoundCloud keeps to itself.</summary>
    string CountText(PlaylistRef p, int songs) => lib.OnlyOnSoundCloud(p) switch
    {
        0 => $"{p.Name} · {songs} songs",
        var n when songs == 0 => $"{p.Name} · {n} songs, which only play on SoundCloud itself",
        var n => $"{p.Name} · {songs} songs, and {n} more that only play on SoundCloud itself",
    };

    void Back_Click(object s, RoutedEventArgs e) => _ = ShowLibraryAsync();
    void PlayAll_Click(object s, RoutedEventArgs e)
    {
        // with shuffle on, start anywhere in the list (the rest follows in random order)
        if (shownTracks.Count > 0) _ = pb.PlayContext(shownTracks, pb.Shuffle ? Random.Shared.Next(shownTracks.Count) : 0, listContext ?? "this list");
    }

    // ---- shuffle ----
    // reacts to the button's state, so mouse, keyboard and accessibility tools all work
    void Shuffle_Changed(object s, RoutedEventArgs e)
    {
        if (!ready) return;
        bool on = ShuffleBtn.IsChecked == true;
        if (on == pb.Shuffle && on == cfg.Shuffle) return;
        pb.SetShuffle(on);
        cfg.Shuffle = on;
        cfg.Save();
        ReshuffleBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Status.Text = on ? "Shuffle on: upcoming songs play in random order." : "Shuffle off: back to the original order.";
    }

    void Reshuffle_Click(object s, RoutedEventArgs e)
    {
        int n = pb.Reshuffle();
        ShuffleBtn.IsChecked = true;
        if (!cfg.Shuffle) { cfg.Shuffle = true; cfg.Save(); }
        Status.Text = n > 0 ? $"Reshuffled {n} upcoming songs." : "Nothing to reshuffle yet.";
    }

    void List_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        var sel = List.SelectedItem;
        if (sel == null) return;
        List.SelectedItem = null; // so the same row can be clicked again
        ActivateRow(sel);
    }

    /// <summary>Plays a song from the list on the left, or opens a playlist.</summary>
    void ActivateRow(object row)
    {
        if (row is Track t)
        {
            // In a playlist or import: play from this song through the rest of the list (autoplay continues after).
            // In search results: play this song, then endless similar songs from the same service.
            int idx = shownTracks.FindIndex(x => ReferenceEquals(x, t)); // its place in the list, whatever the selection state
            if (listContext != null && idx >= 0) _ = pb.PlayContext(shownTracks, idx, listContext);
            else _ = pb.StartRadio(t);
        }
        else if (row is PlaylistRef p) _ = OpenPlaylistAsync(p);
    }

    void AddQueue_Click(object s, RoutedEventArgs e)
    {
        if (s is not FrameworkElement { DataContext: Track t }) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { pb.PlayNext(t); Status.Text = $"Playing next: {t.Title}"; }
        else { pb.Enqueue(t); Status.Text = $"Added to queue: {t.Title}"; }
    }

    // ---- now playing ----
    void OnTrackChanged(QueueItem it)
    {
        var t = it.T;
        TitleText.Text = t.Title;
        ArtistText.Text = t.Artist;
        NowIcon.Service = t.Source;
        NowSource.Text = t.Source.ToLowerInvariant();
        Fade(TitleText, 0, 1, 450); Fade(ArtistText, 0, 1, 600); Fade(ArtBox, .25, 1, 550); Fade(SourceRow, 0, 1, 700);
        ArtLow.Url = t.Thumb;  // instant when the row's cover is cached; soft until the sharp one arrives
        ArtHigh.Url = t.Art;
        VisArt.Url = t.Art;
        BigArtLow.Url = t.Thumb; BigArt.Url = t.Art; BigTitle.Text = t.Title; BigArtist.Text = t.Artist;
        _ = LoadGlowAsync(t);
        VisTitle.Text = t.Title;
        VisArtist.Text = t.Artist;
        VisIcon.Service = t.Source;
        VisInfo.Opacity = 1;
        VisLyric.Text = "";
        Liquid.NewColor(); // and a new colour for every song
        Seek.CancelDrag(); seekHold = null; // a drag on the old song must not seek the new one
        Seek.Maximum = 1; Seek.Value = 0; Cur.Text = "0:00"; Dur.Text = t.DurationMs > 0 ? Fmt(t.DurationMs) : "0:00";
        ShowCurrentInQueue();
        UpdateSpeedUi(); // a Spotify song plays at 1×, whatever speed you picked
        UpdateEqUi();    // and without the equalizer
        songLength = t.DurationMs;
        _ = LoadLyricsAsync(t);
        visWhenPlaying = pb.Held; // a song that only waits for you opens it once you press play
        if (cfg.AutoVisualizer && !visOpen && !pb.Held && !TestMode.Background) ToggleVisualizer(true);
    }

    int glowGen;
    async Task LoadGlowAsync(Track t)
    {
        int g = ++glowGen;
        // a 12-pixel copy stretched over the window looks like a heavy blur, for free
        var img = t.Thumb != null ? await ArtCache.GetAsync(t.Thumb, 12) : null;
        if (g != glowGen) return;
        Glow.Source = img;
        BigGlow.Source = img;
        if (img != null) Fade(Glow, 0, .45, 1000);
        var cover = t.Thumb != null ? await ArtCache.GetAsync(t.Thumb, AsciiArt.CoverSize) : null;
        if (g == glowGen) SetAsciiCover(cover as BitmapSource);
    }

    void SetPlaying(bool on)
    {
        PlayBtn.Content = on ? "" : "";
        BigPlayBtn.Content = PlayBtn.Content;
        System.Windows.Automation.AutomationProperties.SetName(PlayBtn, on ? "Pause" : "Play"); // what pressing it does
        PlayBtn.ToolTip = on ? "Pause (Space)" : "Play (Space)";
        double scale = on ? 1.0 : 0.9; // cover art swells while playing, settles when paused
        Anim(ArtScale, ScaleTransform.ScaleXProperty, scale, 500);
        Anim(ArtScale, ScaleTransform.ScaleYProperty, scale, 500);
    }

    void PlayPause_Click(object s, RoutedEventArgs e) => _ = pb.TogglePauseAsync();
    void Next_Click(object s, RoutedEventArgs e) => _ = pb.NextAsync();
    void Prev_Click(object s, RoutedEventArgs e) => _ = pb.PrevAsync();

    // ---- seeking: the bar previews while you drag and seeks once when you let go (like Spotify) ----
    (long Ms, DateTime Until)? seekHold;

    void CommitSeek(long ms)
    {
        if (pb.Current == null) return;
        // Streams can take a few seconds to land a seek (a new network request). Keep showing the target until the
        // player reports a position near it, so the dot doesn't snap back and then jump forward.
        seekHold = (ms, DateTime.UtcNow.AddSeconds(5));
        Cur.Text = Fmt(ms);
        UpdateLyrics(ms);
        _ = pb.SeekAsync(ms);
    }

    long HeldSeekPosition(long pos)
    {
        if (seekHold is not { } h) return pos;
        if (DateTime.UtcNow < h.Until && Math.Abs(pos - h.Ms) > 1500) return h.Ms;
        seekHold = null; // the player has caught up (or it took too long): show the real position again
        return pos;
    }

    void OnVolumeChanged(double v)
    {
        pb.Volume = v;
        if (!pb.IsSpotify) return;
        if (spotify.UsingWebPlayer) _ = pb.SpotifyVolumeAsync();      // in-app player: instant, follow the drag
        else { volDebounce.Stop(); volDebounce.Start(); }             // Spotify app: a web call, send it once the drag settles
    }

    // ---- lyrics: shown in the side panel and full screen; both follow the song ----
    int lyrGen;
    QueueItem? lyricsAheadFor;
    bool lyricsFullOpen;

    void ForLyrics(Action<LyricsView> a) { a(SideLyrics); a(BigLyrics); }

    async Task LoadLyricsAsync(Track t)
    {
        int g = ++lyrGen;
        VisLyric.Text = "";
        ForLyrics(v => v.ShowMessage("Looking for lyrics\u2026"));
        try
        {
            var r = await Lyrics.GetAsync(t);
            if (g != lyrGen) return;
            switch (r.Kind)
            {
                case LyricsKind.NotFound:
                    ForLyrics(v => v.ShowMessage("No lyrics for this song", "lrclib.net, the free lyrics library Nocturne uses, doesn't have them yet."));
                    break;
                case LyricsKind.Instrumental:
                    ForLyrics(v => v.ShowMessage("\u266A  Instrumental", "This song has no lyrics."));
                    break;
                default:
                    ForLyrics(v => v.SetLyrics(r));
                    break;
            }
        }
        catch (LyricsUnavailableException ex)
        {
            if (g == lyrGen) ForLyrics(v => v.ShowMessage("Lyrics didn't load", ex.Message, canRetry: true));
        }
        catch (Exception)
        {
            if (g == lyrGen) ForLyrics(v => v.ShowMessage("Lyrics didn't load", "Something went wrong while reading them.", canRetry: true));
        }
    }

    void UpdateLyrics(long pos)
    {
        bool playing = pb.Playing;
        SideLyrics.Update(pos, playing);
        BigLyrics.Update(pos, playing);
        if (visOpen) VisLyric.Text = SideLyrics.CurrentText ?? "";
    }

    /// <summary>Near the end of a song, fetch the next song's lyrics so they're there the moment it starts.</summary>
    void LyricsAhead()
    {
        int i = pb.Index + 1;
        if (i <= 0 || i >= pb.Queue.Count || pb.Queue[i] == lyricsAheadFor) return;
        lyricsAheadFor = pb.Queue[i];
        Lyrics.Prefetch(lyricsAheadFor.T);
    }

    void LyricsFull_Click(object s, RoutedEventArgs e) => ToggleLyricsFull(true);
    void LyricsFullClose_Click(object s, RoutedEventArgs e) => ToggleLyricsFull(false);

    void ToggleLyricsFull(bool open)
    {
        if (open == lyricsFullOpen) return;
        lyricsFullOpen = open;
        if (open)
        {
            BigCur.Text = Cur.Text; BigDur.Text = Dur.Text;
            BigProgress.Width = Seek.Maximum > 0 ? 300 * Math.Clamp(Seek.Value / Seek.Maximum, 0, 1) : 0;
            LyricsOverlay.Visibility = Visibility.Visible;
            // once it covers the window, stop drawing what's underneath
            Anim(LyricsOverlay, OpacityProperty, 1, 280, () => { if (lyricsFullOpen) Panels.Visibility = Visibility.Hidden; });
        }
        else
        {
            Panels.Visibility = Visibility.Visible;
            Anim(LyricsOverlay, OpacityProperty, 0, 220, () => { if (!lyricsFullOpen) LyricsOverlay.Visibility = Visibility.Collapsed; });
        }
    }

    // ---- visualizer ----
    void Visualizer_Click(object s, RoutedEventArgs e) => ToggleVisualizer(!visOpen);
    void VisOverlay_Click(object s, MouseButtonEventArgs e) { if (e.OriginalSource is DependencyObject d && IsInside(d, VisStyleBtn)) return; ToggleVisualizer(false); }

    static bool IsInside(DependencyObject d, DependencyObject parent)
    {
        for (var x = d; x != null; x = x is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x == parent) return true;
        return false;
    }

    void ToggleVisualizer(bool on)
    {
        visOpen = on;
        if (on)
        {
            VisClock.Text = DateTime.Now.ToString("HH:mm");
            VisDate.Text = DateTime.Now.ToString("ddd d MMM");
            VisOverlay.Visibility = Visibility.Visible;
            Liquid.NewColor(); // a fresh random colour each time it opens
            ApplyVisStyle();
            Anim(VisOverlay, OpacityProperty, 1, 600, () => { if (visOpen) HideUnderVisualizer(true); });
        }
        else
        {
            HideUnderVisualizer(false);
            Anim(VisOverlay, OpacityProperty, 0, 350, () => { if (!visOpen) { VisOverlay.Visibility = Visibility.Collapsed; Vis.Stop(); Liquid.Stop(); Vis.Release(); Liquid.Release(); } });
        }
    }

    /// <summary>Once the visualizer covers the window, nothing underneath has to be drawn or kept moving.</summary>
    void HideUnderVisualizer(bool hide)
    {
        if (hide == (Root.Visibility == Visibility.Hidden)) return;
        if (hide) focusUnderVis = Root.IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
        Root.Visibility = Ambient.Visibility = hide ? Visibility.Hidden : Visibility.Visible;
        if (!hide && IsActive) focusUnderVis?.Focus();
    }
    IInputElement? focusUnderVis;

    /// <summary>Shows and runs only the chosen visualizer (the hidden one stays idle).</summary>
    void ApplyVisStyle()
    {
        bool liquid = cfg.VisStyle != "Waves";
        Liquid.Visibility = liquid ? Visibility.Visible : Visibility.Collapsed;
        Vis.Visibility = liquid ? Visibility.Collapsed : Visibility.Visible;
        VisStyleBtn.Content = liquid ? "Valley  ⇄" : "Waves  ⇄";
        if (!visOpen) return;
        if (liquid) { Vis.Stop(); Liquid.Start(); } else { Liquid.Stop(); Vis.Start(); }
    }

    void SetVisStyle(string style)
    {
        cfg.VisStyle = style;
        cfg.Save();
        if (style == "Waves") StyleWaves.IsChecked = true; else StyleLiquid.IsChecked = true;
        ApplyVisStyle();
    }

    void VisStyle_Click(object s, RoutedEventArgs e) => SetVisStyle(cfg.VisStyle == "Waves" ? "Liquid" : "Waves");

    void VisStyleRadio_Checked(object s, RoutedEventArgs e)
    {
        if (ready && s is RadioButton { Tag: string style } && style != cfg.VisStyle) SetVisStyle(style);
    }

    // ---- import ----
    void Import_Click(object s, RoutedEventArgs e) => ToggleImport(true);
    void ImportDim_Click(object s, MouseButtonEventArgs e) => ToggleImport(false);
    void Import_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) ImportGo_Click(s, e); }

    void ToggleImport(bool open)
    {
        importOpen = open;
        if (open)
        {
            ImportOverlay.Visibility = Visibility.Visible;
            ImportStatus.Text = "";
            Anim(ImportCard, OpacityProperty, 1, 300);
            Anim(ImportScale, ScaleTransform.ScaleXProperty, 1, 380);
            Anim(ImportScale, ScaleTransform.ScaleYProperty, 1, 380);
            ImportBox.Focus();
        }
        else
        {
            Anim(ImportCard, OpacityProperty, 0, 200);
            Anim(ImportScale, ScaleTransform.ScaleXProperty, .94, 220);
            Anim(ImportScale, ScaleTransform.ScaleYProperty, .94, 220, () => { if (!importOpen) ImportOverlay.Visibility = Visibility.Collapsed; });
        }
    }

    void ImportFiles_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Filter = "Audio files|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.ogg;*.opus;*.wma|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var tracks = dlg.FileNames.Select(LocalFiles.ToTrack).ToList();
        ShowItems(tracks.Cast<object>().ToList(), $"Imported {tracks.Count} file{(tracks.Count == 1 ? "" : "s")}", true, "files on this PC");
        ToggleImport(false);
    }

    async void ImportGo_Click(object s, RoutedEventArgs e)
    {
        var link = ImportBox.Text.Trim();
        if (link.Length == 0) return;
        ImportGo.IsEnabled = false;
        ImportStatus.Text = "Importing…";
        int g = ++searchGen;
        bool shown = false;
        // As soon as the first songs are read, close this box and show them; the rest keep arriving in the list.
        void Show(List<Track> soFar, string message)
        {
            if (g != searchGen) return;
            if (!shown)
            {
                shown = true;
                ShowItems(soFar.Cast<object>().ToList(), message, true, "imported songs");
                ImportBox.Text = "";
                ToggleImport(false);
                ShowLoading(true);
            }
            else AppendItems(soFar, message);
        }
        Action<List<Track>> partial = soFar => Dispatcher.InvokeAsync(() => Show(soFar, $"Importing… {soFar.Count} songs so far"));
        try
        {
            List<Track> tracks;
            var sp = Regex.Match(link, "playlist[/:]([A-Za-z0-9]+)");
            if (link.Contains("spotify", StringComparison.OrdinalIgnoreCase))
            {
                if (!sp.Success) throw new Exception("For Spotify, paste a playlist link.");
                if (!spotify.Enabled) throw new Exception("Spotify needs a Client ID first (see Settings).");
                tracks = await spotify.PlaylistAsync(sp.Groups[1].Value, partial);
            }
            else if (Regex.IsMatch(link, "youtube\\.com|youtu\\.be|soundcloud\\.com", RegexOptions.IgnoreCase))
                tracks = await Importer.FromLinkAsync(link, cookies: YtCookies.Exists && !link.Contains("soundcloud", StringComparison.OrdinalIgnoreCase), partial);
            else
                throw new Exception("Paste a link from YouTube, YouTube Music, SoundCloud or Spotify.");

            if (tracks.Count == 0 && !shown) ImportStatus.Text = "Nothing found at that link.";
            else Show(tracks, $"Imported {tracks.Count} song{(tracks.Count == 1 ? "" : "s")}");
        }
        catch (Exception ex)
        {
            var why = await Trouble.SayAsync(ex, link.Contains("spotify", StringComparison.OrdinalIgnoreCase) ? "Spotify" : link.Contains("soundcloud", StringComparison.OrdinalIgnoreCase) ? "SoundCloud" : "YouTube");
            if (shown) Status.Text = why; else ImportStatus.Text = why;
        }
        finally { if (shown && g == searchGen) ShowLoading(false); }
        ImportGo.IsEnabled = true;
    }

    // ---- settings ----
    void Settings_Click(object s, RoutedEventArgs e) => ToggleSettings(!settingsOpen);
    void CloseSettings_Click(object s, RoutedEventArgs e) => ToggleSettings(false);
    void Dim_Click(object s, MouseButtonEventArgs e) => ToggleSettings(false);

    async void ToggleSettings(bool open)
    {
        settingsOpen = open;
        if (open)
        {
            Overlay.Visibility = Visibility.Visible;
            Anim(Dim, OpacityProperty, 1, 300);
            Anim(Sheet, OpacityProperty, 1, 350);
            Anim(SheetScale, ScaleTransform.ScaleXProperty, 1, 450);
            Anim(SheetScale, ScaleTransform.ScaleYProperty, 1, 450);
            await RefreshAccountsAsync();
        }
        else
        {
            Anim(Dim, OpacityProperty, 0, 250);
            Anim(Sheet, OpacityProperty, 0, 250);
            Anim(SheetScale, ScaleTransform.ScaleXProperty, .94, 280);
            Anim(SheetScale, ScaleTransform.ScaleYProperty, .94, 280, () => { if (!settingsOpen) Overlay.Visibility = Visibility.Collapsed; });
        }
    }

    void SetAvatar(string? url, string initial)
    {
        AvatarInitial.Text = initial;
        var img = Img(url);
        AvatarBrush.ImageSource = img;
        AvatarInitial.Visibility = img == null ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task RefreshAccountsAsync()
    {
        ScDetail.Text = string.IsNullOrWhiteSpace(cfg.SoundCloudProfile)
            ? "Search works without an account. Add your profile link to see your public likes and playlists in Library."
            : "Your public likes and playlists show in Library.";
        YtDetail.Text = YtCookies.Exists
            ? "Signed in. Your liked music and playlists show in Library."
            : "Search works without an account. Sign in to see your liked music and playlists in Library.";
        YtAction.Content = YtCookies.Exists ? "Sign out" : "Sign in";

        SpotifySetup.Visibility = spotify.Enabled && spotify.SignedIn ? Visibility.Collapsed : Visibility.Visible;
        if (!SpotifyIdBox.IsKeyboardFocusWithin) SpotifyIdBox.Text = cfg.SpotifyClientId ?? "";
        if (!spotify.Enabled)
        {
            SpotifyName.Text = "Spotify";
            SpotifyDetail.Text = "Needs Spotify Premium and your own free Spotify app. Setting that up takes a few minutes, once.";
            SpotifyAction.Visibility = Visibility.Collapsed;
            SetAvatar(null, "S");
            return;
        }
        SpotifyAction.Visibility = Visibility.Visible;
        if (!spotify.SignedIn)
        {
            SpotifyName.Text = "Spotify";
            SpotifyDetail.Text = "Connect your Premium account to play songs and load your playlists, liked songs and top tracks.";
            SpotifyAction.Content = "Connect";
            SetAvatar(null, "S");
            return;
        }

        SpotifyAction.Content = "Sign out";
        SpotifyName.Text = "Loading…";
        SpotifyDetail.Text = "";
        try
        {
            var pr = await spotify.ProfileAsync();
            if (pr == null)
            {
                SpotifyName.Text = "Connected";
                SpotifyDetail.Text = "Couldn't load your profile just now. If that keeps happening, sign out and connect again.";
                SetAvatar(null, "S");
                return;
            }
            SpotifyName.Text = pr.Name;
            string plan = pr.Plan switch { "premium" => "Spotify Premium", null => "Connected", _ => "Free plan. Playback needs Premium" };
            SpotifyDetail.Text = pr.Country != null ? $"{plan} ({pr.Country})" : plan;
            SetAvatar(pr.Image, pr.Name.Length > 0 ? pr.Name[..1].ToUpper() : "S");
        }
        catch (Exception ex)
        {
            if (!spotify.SignedIn) await RefreshAccountsAsync(); // Spotify ended the sign-in: shows the Connect button
            else SpotifyName.Text = "Connected";
            SpotifyDetail.Text = await Trouble.SayAsync(ex, "Spotify");
        }
    }

    async void SpotifyAction_Click(object s, RoutedEventArgs e)
    {
        if (spotify.SignedIn)
        {
            spotify.SignOut();
            ForgetLists();
            await RefreshAccountsAsync();
            return;
        }
        SpotifyAction.IsEnabled = false;
        SpotifyDetail.Text = "Approve Nocturne in your browser…";
        try { await spotify.ConnectAsync(); }
        catch (Exception ex)
        {
            SpotifyDetail.Text = ex is TimeoutException ? "You didn't approve Nocturne in time. Press Connect to try again." : await Trouble.SayAsync(ex, "Spotify");
            SpotifyAction.IsEnabled = true;
            return;
        }
        SpotifyAction.IsEnabled = true;
        ForgetLists();
        await RefreshAccountsAsync();
    }

    async void YtAction_Click(object s, RoutedEventArgs e)
    {
        if (YtCookies.Exists) YtSignIn.SignOut();
        else
        {
            YtAction.IsEnabled = false;
            YtDetail.Text = "Sign in with Google in the window that opened…";
            bool ok = await YtSignIn.RunAsync(this);
            YtAction.IsEnabled = true;
            if (!ok) { YtDetail.Text = "Sign-in was closed before it finished."; return; }
        }
        ForgetLists();
        await RefreshAccountsAsync();
    }

    void SpotifyIdSave_Click(object s, RoutedEventArgs e)
    {
        var text = SpotifyIdBox.Text.Trim();
        var id = Spotify.ReadClientId(text);
        SpotifyIdNote.Visibility = Visibility.Visible;
        if (id == null && text.Length > 0) { SpotifyIdNote.Text = "That isn't a Client ID: it has 32 letters and numbers."; return; }
        cfg.SpotifyClientId = spotify.ClientId = id;
        cfg.Save();
        SpotifyIdBox.Text = id ?? "";
        SpotifyIdNote.Text = id == null ? "Removed." : "Saved. Now press Connect.";
        _ = RefreshAccountsAsync();
    }

    void SpotifyDashboard_Click(object s, RoutedEventArgs e)
    {
        if (!TestMode.Background) try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://developer.spotify.com/dashboard") { UseShellExecute = true }); } catch { }
    }

    void ScSave_Click(object s, RoutedEventArgs e)
    {
        var v = ScProfileBox.Text.Trim();
        cfg.SoundCloudProfile = v.Length == 0 ? null : v;
        lib.ScProfile = cfg.SoundCloudProfile;
        ForgetLists();
        cfg.Save();
        _ = RefreshAccountsAsync();
    }

    void Crossfade_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready) return;
        int v = (int)Math.Round(e.NewValue);
        cfg.CrossfadeSec = v;
        pb.CrossfadeMs = v * 1000;
        CrossfadeText.Text = v == 0 ? "off" : $"{v} s";
        cfg.Save();
    }

    // reacts to the switch's state, not to a click: screen readers and Windows' accessibility tools flip it without one
    void Setting_Changed(object s, RoutedEventArgs e)
    {
        if (!ready || s is not ToggleButton { Tag: string key } tb) return;
        bool on = tb.IsChecked == true;
        if (ApplyWindowSetting(key, on)) { cfg.Save(); return; }
        switch (key)
        {
            case "Autoplay": cfg.Autoplay = on; pb.AutoAdvance = on; break;
            case "Radio": cfg.Radio = on; pb.RadioEnabled = on; break;
            case "Updates": cfg.CheckUpdates = on; break;
            case "Launch": cfg.LaunchSpotify = on; Spotify.AutoLaunch = on; break;
            case "Volume": cfg.RememberVolume = on; break;
            case "Session": cfg.RememberSession = on; if (on) SaveSession(); else SessionStore.Clear(); break;
            case "Glow":
                cfg.AmbientGlow = on;
                Anim(Ambient, OpacityProperty, on ? 1 : 0, 600);
                if (on) AsciiBg.Start(); else AsciiBg.Stop();
                ApplyAsciiLook();
                break;
            case "AsciiMusic": cfg.AsciiMusic = on; ApplyAsciiLook(); break;
            case "AutoVis": cfg.AutoVisualizer = on; break;
            case "SpotifyApp": cfg.SpotifyApp = on; spotify.PreferApp = on; break;
        }
        cfg.Save();
    }

    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}
