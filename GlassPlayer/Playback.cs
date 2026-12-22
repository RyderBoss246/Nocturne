using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace GlassPlayer;

/// <summary>Where a queued song came from: you (+ / play next), a list you started (playlist, import), or autoplay.</summary>
public enum QueueOrigin { Manual, Context, Radio }

/// <summary>Repeat off, the whole queue or list, or the current song.</summary>
public enum RepeatMode { Off, All, One }

/// <summary>One entry in the play queue (wrapper so the same song can be queued twice).</summary>
public sealed class QueueItem : INotifyPropertyChanged
{
    public Track T { get; }
    public QueueOrigin Origin { get; }
    /// <summary>Original position: list order for a playlist's songs, arrival order otherwise. Shuffle off restores this order.</summary>
    public long Seq { get; }

    static long nextSeq;
    public QueueItem(Track t, QueueOrigin origin = QueueOrigin.Manual, long seq = -1)
    {
        T = t;
        Origin = origin;
        Seq = seq >= 0 ? seq : Interlocked.Increment(ref nextSeq);
    }
    /// <summary>Reserves <paramref name="count"/> consecutive positions (for a whole playlist) and returns the first.</summary>
    public static long ReserveSeq(int count) => Interlocked.Add(ref nextSeq, count) - count + 1;
    /// <summary>The last position handed out. A queue brought back from disk keeps its positions, and new songs carry on after them.</summary>
    public static long LastSeq { get => Interlocked.Read(ref nextSeq); set => Interlocked.Exchange(ref nextSeq, Math.Max(value, LastSeq)); }

    string? header;
    /// <summary>Section title shown above the first song of each part of the queue ("now playing", "next in queue", ...); null for the rest.</summary>
    public string? Header
    {
        get => header;
        set { if (header == value) return; header = value; PropertyChanged?.Invoke(this, new(nameof(Header))); }
    }
    public string Title => T.Title;
    public string Artist => T.Artist;
    public string? Art => T.Art;
    public string? Thumb => T.Thumb;
    public string Source => T.Source;
    public string DurationText => T.DurationText;

    bool current;
    public bool IsCurrent
    {
        get => current;
        set { if (current == value) return; current = value; PropertyChanged?.Invoke(this, new(nameof(IsCurrent))); }
    }
    bool isDragged;
    /// <summary>True while you drag this row to another place (it is shown dimmed).</summary>
    public bool IsDragged
    {
        get => isDragged;
        set { if (isDragged == value) return; isDragged = value; PropertyChanged?.Invoke(this, new(nameof(IsDragged))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>What screen readers say for a queue row, with its section title on the first row of each section.</summary>
    public override string ToString() => (Header != null ? Header + ": " : "") + $"{Title} — {Artist}";
}

static class Vlc
{
    static readonly Dictionary<(bool KeepPitch, int Deck), Task<LibVLC>> engines = new();
    static readonly object coreLock = new();
    static bool coreReady;
    static readonly string? testWav = TestMode.Background && Environment.GetEnvironmentVariable("NOCTURNE_AUDIO_FILE") is { Length: > 0 } w ? w : null;

    /// <summary>
    /// VLC loads in the background so the window opens instantly. The usual engine keeps voices at their natural pitch
    /// when the speed changes (VLC's time-stretching). With <paramref name="keepPitch"/> false you get a second engine
    /// without it, where faster also means higher, like a record; it is only loaded if you turn "Keep pitch" off.
    /// </summary>
    public static Task<LibVLC> LibAsync(bool keepPitch = true, int deck = 0)
    {
        var key = (keepPitch, testWav != null ? deck : 0); // only a test run writing .wav files gives each deck its own engine (its own file)
        lock (engines)
        {
            if (!engines.TryGetValue(key, out var t)) engines[key] = t = Task.Run(() => Create(key.Item1, key.Item2));
            return t;
        }
    }

    static LibVLC Create(bool keepPitch, int deck)
    {
        lock (coreLock) { if (!coreReady) { Core.Initialize(); coreReady = true; } }
        var args = new List<string> { "--no-video", "--quiet", "--network-caching=1500" };
        if (!keepPitch) args.Add("--no-audio-time-stretch");
        if (TestMode.Background)
        {
            // Test run: songs play, but no sound ever reaches Windows. NOCTURNE_AUDIO_FILE keeps what you would have
            // heard in .wav files instead (one per engine and deck), so a test can check speed, pitch and crossfades.
            if (testWav != null)
            {
                args.Add("--aout=afile");
                args.Add("--audiofile-file=" + Path.ChangeExtension(testWav, null) + (keepPitch ? "" : "-tape") + (deck > 0 ? "-deck2" : "") + ".wav");
            }
            else args.Add("--aout=adummy,none");
        }
        var l = new LibVLC(args.ToArray());
        l.Log += (_, e) => { if (e.Level == LogLevel.Error) Log(e.Message); };
        return l;
    }

    public static void Log(string msg)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer");
            Directory.CreateDirectory(dir);
            var log = new FileInfo(Path.Combine(dir, "audio.log"));
            if (log is { Exists: true, Length: > 1 << 20 }) log.Delete(); // start again after 1 MB
            File.AppendAllText(log.FullName, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\n");
        }
        catch { }
    }
}

/// <summary>A single VLC player streaming one song. Two decks let songs overlap for crossfades.</summary>
sealed class Deck
{
    readonly Dispatcher ui;
    LibVLCSharp.Shared.MediaPlayer? mp;
    int gen;
    double vol;
    double rate = 1, gain = 1;
    readonly int slot;
    bool keepPitch = true, mpKeepPitch = true, paused;
    string? url; // the stream playing now, so it can be reopened in the other engine
    int asked;   // counts requests to play or stop: loading the engine can take a moment, and only the newest request counts
    Task stopping = Task.CompletedTask;
    double[]? curve;
    public int FadeGen;
    public bool Active { get; private set; }
    public event Action<Deck>? Ended;
    public event Action<Deck>? Failed;

    public Deck(Dispatcher ui, int slot) { this.ui = ui; this.slot = slot; }

    async Task<LibVLCSharp.Shared.MediaPlayer> PlayerAsync()
    {
        bool want = keepPitch;
        if (mp != null && mpKeepPitch == want) return mp;
        if (mp is { } old) { mp = null; ThreadPool.QueueUserWorkItem(_ => { try { old.Stop(); old.Dispose(); } catch { } }); } // the other engine's player
        var lib = await Vlc.LibAsync(want, slot);
        var p = new LibVLCSharp.Shared.MediaPlayer(lib);
        mpKeepPitch = want;
        p.EndReached += (_, _) => { int g = gen; ui.InvokeAsync(() => { if (g == gen && Active) { Active = false; Ended?.Invoke(this); } }); };
        p.EncounteredError += (_, _) => { int g = gen; ui.InvokeAsync(() => { if (g == gen && Active) { Active = false; Failed?.Invoke(this); } }); };
        p.Playing += (_, _) => // VLC can reset volume (and speed) when a stream starts
        {
            int v = VolumeCurve.ToVlc(vol); float r = (float)rate;
            ThreadPool.QueueUserWorkItem(_ => { p.Volume = v; if (Math.Abs(p.Rate - r) > .001f) p.SetRate(r); });
        };
        // A seek requested while a stream is still opening would be ignored by VLC: apply it as soon as the stream can seek.
        p.SeekableChanged += (_, e) =>
        {
            if (e.Seekable == 0 || Interlocked.Exchange(ref pendingSeek, -1) is not (>= 0 and var ms)) return;
            ThreadPool.QueueUserWorkItem(_ => p.Time = ms);
        };
        return mp = p;
    }

    /// <param name="startMs">Where to start (0 = the beginning); used to carry on in the other engine.</param>
    /// <param name="startGain">This song's own loudness to start at (0 for a crossfade in); null keeps the current one.</param>
    public async Task PlayAsync(string url, double volume, long startMs = 0, double? startGain = null)
    {
        int n = ++asked;
        var p = await PlayerAsync();
        var lib = await Vlc.LibAsync(mpKeepPitch, slot);
        await stopping; // else a stop still on its way could end this song instead of the last one
        if (n != asked) return;
        if (startGain is { } sg) gain = Math.Clamp(sg, 0, 1);
        Interlocked.Exchange(ref pendingSeek, startMs > 0 ? startMs : -1); // a seek meant for the previous song must not apply to this one
        gen++;
        vol = volume;
        this.url = url;
        paused = false;
        var type = url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? FromType.FromLocation : FromType.FromPath;
        using var media = new Media(lib, url, type);
        Active = true;
        p.Volume = VolumeCurve.ToVlc(volume); // before Play, so a song never starts at an old, louder level
        p.SetRate((float)rate);               // and at the chosen speed
        ApplyGain();                          // the equalizer is in place from the start, so changing it later never interrupts the sound
        if (!p.Play(media)) { Active = false; throw new Exception("Couldn't start this track."); }
    }

    /// <summary>
    /// This song's own loudness on top of the volume (0-1), for crossfades. Both songs share one Windows volume, so
    /// fading with the volume changed both at once; this is applied inside VLC (the equalizer's preamp), per song.
    /// </summary>
    public double Gain
    {
        get => gain;
        set { gain = Math.Clamp(value, 0, 1); ApplyGain(); }
    }

    void ApplyGain()
    {
        if (mp is not { } p) return;
        using var eq = AudioEq.Build(gain, curve);
        p.SetEqualizer(eq); // VLC keeps a copy; changing it while playing adjusts the sound in place
    }

    /// <summary>The equalizer's curve (dB per band), or null for none. A change is heard about 2 seconds later: VLC prepares sound that far ahead.</summary>
    public double[]? Eq { set { curve = value; ApplyGain(); } }

    /// <summary>Plays the same stream again from the start (repeat one). False if there is nothing to replay.</summary>
    public async Task<bool> RestartAsync()
    {
        if (url == null) return false;
        await PlayAsync(url, vol, 0, 1);
        return true;
    }

    /// <summary>Playback speed (1 = normal). Takes effect at once, and for every song after.</summary>
    public double Rate
    {
        get => rate;
        set
        {
            rate = value;
            if (mp is { } p) { float r = (float)value; ThreadPool.QueueUserWorkItem(_ => { try { p.SetRate(r); } catch { } }); }
        }
    }

    /// <summary>Which engine the next stream uses (see <see cref="Vlc.LibAsync"/>). The song playing now switches with <see cref="SwitchEngineAsync"/>.</summary>
    public bool KeepPitch { get => keepPitch; set => keepPitch = value; }

    /// <summary>
    /// Carries the song on in the engine <see cref="KeepPitch"/> asks for, from where it is now (the stream reopens,
    /// about a second). A paused song switches when it is resumed instead, so it never starts playing by itself.
    /// </summary>
    public async Task SwitchEngineAsync()
    {
        if (!Active || paused || url == null || mp == null || mpKeepPitch == keepPitch) return;
        await PlayAsync(url, vol, Math.Max(0, TimeMs));
    }

    public void Stop()
    {
        gen++;
        asked++;
        Active = false;
        FadeGen++;
        if (mp is { } p) stopping = Task.WhenAll(stopping, Task.Run(() => { try { p.Stop(); } catch { } })); // in the background: never block the window on VLC
    }

    public void SetPaused(bool pause)
    {
        if (!pause && paused && Active && url != null && mp != null && mpKeepPitch != keepPitch)
        {
            paused = false;
            _ = PlayAsync(url, vol, Math.Max(0, TimeMs)); // "Keep pitch" changed while paused: resume in the other engine
            return;
        }
        paused = pause;
        mp?.SetPause(pause);
    }

    public double Volume
    {
        get => vol;
        set { vol = Math.Clamp(value, 0, 1); if (mp != null) mp.Volume = VolumeCurve.ToVlc(vol); } // vol is a slider position
    }

    long pendingSeek = -1;

    public long TimeMs
    {
        get => Interlocked.Read(ref pendingSeek) is >= 0 and var due ? due : mp?.Time ?? 0; // while a stream opens, where it is about to be
        set
        {
            if (mp == null) return;
            if (mp.IsSeekable) { Interlocked.Exchange(ref pendingSeek, -1); mp.Time = value; }
            else Interlocked.Exchange(ref pendingSeek, value); // stream still opening: seek once it can
        }
    }
    public long LengthMs => mp?.Length ?? 0;
}

/// <summary>
/// The play queue. Songs from YouTube Music, SoundCloud, local files and Spotify can be mixed freely;
/// YouTube Music / SoundCloud / local stream through VLC, Spotify plays through Spotify itself.
/// Crossfades work across services by overlapping the two VLC decks and fading Spotify's volume.
/// </summary>
sealed partial class Playback
{
    readonly Dictionary<string, IProvider> providers;
    readonly Spotify sp;
    readonly Deck[] decks;
    int deckIdx;
    bool curSpotify;
    int playGen;
    bool transitioning;
    DateTime startedAt;

    // Spotify progress (polled, interpolated in between)
    string? spUri;
    int rProgress, rDuration;
    bool rPlaying, polling;
    DateTime rStamp, lastPoll;

    // the next song's stream link, fetched shortly before it is needed
    QueueItem? prefetchFor;
    string? prefetchUrl;
    bool prefetching;

    double volume = 0.8;
    double rate = 1;
    bool keepPitch = true;

    public ObservableCollection<QueueItem> Queue { get; } = new();
    public int Index { get; private set; } = -1;
    public QueueItem? Current => Index >= 0 && Index < Queue.Count ? Queue[Index] : null;
    public bool Playing { get; private set; }
    public bool IsSpotify => curSpotify && Current != null;
    public int CrossfadeMs { get; set; }
    public bool AutoAdvance { get; set; } = true;
    /// <summary>Endless autoplay: when the queue runs low, add songs like the current ones from the same service.</summary>
    public bool RadioEnabled { get; set; } = true;

    public event Action<QueueItem>? TrackChanged;
    public event Action<bool>? PlayingChanged;
    /// <summary>Something for the line under the list on the left.</summary>
    public event Action<string>? Status;
    /// <summary>The queue, or the place in it, changed (once per change, however many songs were involved).</summary>
    public event Action? Changed;

    /// <summary>Test runs only: both decks' positions (ms) and own gains, and which one is current.</summary>
    internal string TestProbe() => FormattableString.Invariant(
        $"cur={deckIdx} t0={decks[0].TimeMs} t1={decks[1].TimeMs} g0={decks[0].Gain:0.000} g1={decks[1].Gain:0.000} a0={decks[0].Active} a1={decks[1].Active}");

    // ---- repeat ----
    RepeatMode repeat;
    QueueItem? loopFrom; // where "repeat all" starts again when you aren't playing a list: the song you started from

    /// <summary>
    /// Off; All (when the queue runs out, the list you're playing starts again, or else the queue from the song you
    /// started); One (the song plays again). Autoplay doesn't add songs while repeat is on, like Spotify.
    /// </summary>
    public RepeatMode Repeat
    {
        get => repeat;
        set
        {
            if (repeat == value) return;
            repeat = value;
            if (value == RepeatMode.Off) _ = TopUpAsync(); // autoplay picks up again if the queue is running low
        }
    }

    // ---- speed ----
    public const double MinRate = 0.5, MaxRate = 2.0;

    /// <summary>
    /// The speed you chose, 0.5-2× in steps of 0.05. It applies to everything Nocturne streams itself (YouTube Music,
    /// SoundCloud, files on this PC). Spotify songs always play at 1×: Spotify gives other apps no speed control.
    /// </summary>
    public double Rate
    {
        get => rate;
        set
        {
            rate = Math.Clamp(Math.Round(value * 20) / 20, MinRate, MaxRate);
            foreach (var d in decks) d.Rate = rate;
        }
    }

    /// <summary>Whether the song playing now can change speed. False for Spotify songs.</summary>
    public bool RateSupported => Current?.T.Source != "Spotify";

    /// <summary>The speed the song is really playing at: your choice, or 1× for a Spotify song.</summary>
    public double EffectiveRate => RateSupported ? rate : 1;

    /// <summary>Keep voices at their natural pitch at other speeds (on), or let faster sound higher, like a record (off).</summary>
    public bool KeepPitch
    {
        get => keepPitch;
        set
        {
            if (keepPitch == value) return;
            keepPitch = value;
            foreach (var d in decks) d.KeepPitch = value;
            if (!curSpotify && Current != null) _ = decks[deckIdx].SwitchEngineAsync(); // the song playing now carries on in the other engine
        }
    }

    /// <summary>The equalizer's curve (dB per band, see <see cref="AudioEq"/>), or null for none. Spotify songs play in Spotify's own player, so it can't reach them.</summary>
    public double[]? Eq { set { foreach (var d in decks) d.Eq = value; } }

    /// <summary>Loads the VLC engine in the background, so the first song starts quickly.</summary>
    public void Warm() => _ = Vlc.LibAsync(keepPitch);

    public Playback(Dispatcher ui, Dictionary<string, IProvider> providers, Spotify sp)
    {
        this.providers = providers;
        this.sp = sp;
        decks = new[] { new Deck(ui, 0), new Deck(ui, 1) };
        Queue.CollectionChanged += (_, _) => RefreshSections();
        foreach (var d in decks)
        {
            d.Ended += OnDeckEnded;
            d.Failed += OnDeckFailed;
        }
    }

    static async Task Quiet(Func<Task> f) { try { await f(); } catch { } }

    void SetPlaying(bool on)
    {
        Playing = on;
        PlayingChanged?.Invoke(on);
    }

    void SetCurrent(int i)
    {
        foreach (var q in Queue) q.IsCurrent = false;
        Index = i;
        int extra = Index - KeepHistory; // an endless queue would otherwise grow forever
        if (extra > 0)
        {
            bulk = true;
            for (int k = 0; k < extra; k++) Queue.RemoveAt(0);
            bulk = false;
            Index -= extra;
        }
        Queue[Index].IsCurrent = true;
        RefreshSections();
        TrackChanged?.Invoke(Queue[Index]);
        if (!held) _ = TopUpAsync(); // a song that only waits for you needs nothing from the services yet
    }

    // ---- queue editing ----
    /// <summary>Where your next "+" song goes: after the songs you queued before, ahead of playlist and autoplay songs.</summary>
    int ManualEnd()
    {
        int i = Index + 1;
        while (i < Queue.Count && Queue[i].Origin == QueueOrigin.Manual) i++;
        return i;
    }

    /// <summary>
    /// Just past the last upcoming song of this kind (or where the first one would go). The upcoming queue is always in
    /// three parts: your own songs, then the playlist's, then autoplay's.
    /// </summary>
    int SectionEnd(QueueOrigin o)
    {
        int i = Index + 1;
        while (i < Queue.Count && Queue[i].Origin <= o) i++;
        return i;
    }

    void RemoveUpcoming(Func<QueueItem, bool> which)
    {
        bulk = true;
        for (int i = Queue.Count - 1; i > Index; i--) if (which(Queue[i])) Queue.RemoveAt(i);
        bulk = false;
        RefreshSections();
    }

    public void Enqueue(Track t)
    {
        int at = ManualEnd();
        Queue.Insert(at, new QueueItem(t, QueueOrigin.Manual));
        if (Current == null || waitingForMore) _ = PlayAt(at);
    }

    public void PlayNext(Track t)
    {
        int at = Math.Max(0, Index + 1);
        Queue.Insert(at, new QueueItem(t, QueueOrigin.Manual));
        if (Current == null || waitingForMore) _ = PlayAt(at);
    }

    /// <summary>
    /// Plays this song now, followed by endless songs like it from the same service.
    /// Songs you queued yourself stay next; the previous playlist/autoplay songs are replaced.
    /// </summary>
    public Task StartRadio(Track t)
    {
        if (IsRepeatStart(t)) return Task.CompletedTask;
        RemoveUpcoming(q => q.Origin != QueueOrigin.Manual);
        int at = Math.Max(0, Index + 1);
        var seed = new QueueItem(t, QueueOrigin.Manual);
        Queue.Insert(at, seed);
        loopFrom = seed;
        contextName = null;
        radio = RadioEnabled && repeat == RepeatMode.Off ? Radio.Create(t, providers) : null;
        nextTopUp = DateTime.MinValue;
        if (radio != null) Status?.Invoke($"Finding songs like {t.Title}…");
        return PlayAt(at); // switching to it triggers the first batch
    }

    /// <summary>Plays a song from a list (a playlist or an import) followed by the rest of that list. Autoplay continues after it.</summary>
    public Task PlayContext(IList<Track> tracks, int start, string name)
    {
        if (start < 0 || start >= tracks.Count || IsRepeatStart(tracks[start])) return Task.CompletedTask;
        RemoveUpcoming(q => q.Origin != QueueOrigin.Manual);
        contextTracks = tracks.ToList();
        contextBase = QueueItem.ReserveSeq(tracks.Count);
        contextName = name;
        leftOut.Clear();
        radio = null; // made when the list runs out, from its last song
        nextTopUp = DateTime.MinValue;
        int at = Math.Max(0, Index + 1);
        Queue.Insert(at, new QueueItem(tracks[start], QueueOrigin.Context, contextBase + start));
        FillContext(start, at + 1);
        return PlayAt(at);
    }

    // the playlist (or import) the queue is playing from, to shuffle / unshuffle it as a whole
    List<Track>? contextTracks;
    long contextBase;
    // positions on that list you removed from the queue, or moved to another part of it: shuffle and repeat don't bring them back
    readonly HashSet<int> leftOut = new();

    /// <summary>The song's position on the list being played, or -1 if it isn't one of that list's songs.</summary>
    int ListPos(QueueItem q) => contextTracks != null && q.Seq >= contextBase && q.Seq < contextBase + contextTracks.Count ? (int)(q.Seq - contextBase) : -1;

    bool FromList(QueueItem? q) => q is { Origin: QueueOrigin.Context } && ListPos(q) >= 0;

    /// <summary>
    /// Repeat all, at the end of the queue: the list you're playing starts again (in a fresh random order with shuffle
    /// on); without a list, the queue does, from the song you started. Returns where to play.
    /// </summary>
    int PrepareLoop()
    {
        if (FromList(Current) && contextTracks is { Count: > 0 } list)
        {
            var open = Enumerable.Range(0, list.Count).Where(k => !leftOut.Contains(k)).ToList();
            if (open.Count == 0) open.Add(ListPos(Current!));
            int start = Shuffle ? open[Random.Shared.Next(open.Count)] : open[0];
            int at = Index + 1;
            Queue.Insert(at, new QueueItem(list[start], QueueOrigin.Context, contextBase + start));
            FillContext(start, at + 1);
            return at;
        }
        int from = loopFrom != null ? Queue.IndexOf(loopFrom) : -1;
        return from >= 0 ? from : 0;
    }

    /// <summary>
    /// Queues the playlist's upcoming songs after your own queued songs: with shuffle off, the songs after the current one
    /// in list order; with shuffle on, every other song of the list in random order (like Spotify).
    /// </summary>
    void FillContext(int currentPos, int from)
    {
        if (contextTracks == null) return;
        var list = contextTracks;
        var order = Shuffle
            ? SpreadArtists(Enumerable.Range(0, list.Count).Where(k => k != currentPos && !leftOut.Contains(k)).OrderBy(_ => Random.Shared.Next()).ToList(), k => list[k].Artist)
            : Enumerable.Range(currentPos + 1, Math.Max(0, list.Count - currentPos - 1)).Where(k => !leftOut.Contains(k)).ToList();
        int pos = from;
        while (pos < Queue.Count && Queue[pos].Origin == QueueOrigin.Manual) pos++; // your own queued songs come first
        bulk = true;
        foreach (int k in order) Queue.Insert(pos++, new QueueItem(list[k], QueueOrigin.Context, contextBase + k));
        bulk = false;
        RefreshSections();
    }

    // ---- shuffle ----
    public bool Shuffle { get; private set; }

    /// <summary>Turns shuffle on or off. The current song keeps playing; only the upcoming songs change order.</summary>
    public void SetShuffle(bool on)
    {
        if (Shuffle == on) return;
        Shuffle = on;
        Reorder();
    }

    /// <summary>A completely new random order for the upcoming songs (turns shuffle on). Returns how many songs moved.</summary>
    public int Reshuffle()
    {
        Shuffle = true;
        return Reorder();
    }

    /// <summary>Puts the upcoming playlist and autoplay songs in order for the current shuffle setting. Your own queued songs never move.</summary>
    int Reorder()
    {
        int moved = 0;
        // Is the current song part of the list we are playing from? (Not true for a song from an older playlist, picked from history.)
        int listPos = Current != null && contextTracks != null ? (int)(Current.Seq - contextBase) : -1;
        bool inList = Current?.Origin == QueueOrigin.Context && listPos >= 0 && listPos < contextTracks!.Count && contextTracks[listPos].Equals(Current.T);
        var upcomingList = Queue.Skip(Index + 1).Where(q => q.Origin == QueueOrigin.Context).ToList();
        if (contextTracks != null && (inList || upcomingList.Count > 0))
        {
            // songs you dragged in among the playlist's own aren't on that list: keep them, and put them back afterwards
            var guests = inList ? upcomingList.Where(q => !FromList(q)).ToList() : new();
            RemoveUpcoming(q => q.Origin == QueueOrigin.Context);
            if (inList)
            {
                FillContext(listPos, Index + 1); // whole list shuffled, or the rest in order
                int first = ManualEnd(), back = 0;
                foreach (var q in guests)
                    Queue.Insert(Shuffle ? Random.Shared.Next(first, SectionEnd(QueueOrigin.Context) + 1) : first + back++, new QueueItem(q.T, QueueOrigin.Context, q.Seq));
            }
            else
            {
                // playing something else (one of your songs) in the middle of the list: just reorder what is left of it
                var order = Shuffle ? SpreadArtists(upcomingList.OrderBy(_ => Random.Shared.Next()).ToList(), q => q.Artist)
                                    : upcomingList.OrderBy(q => q.Seq).ToList();
                int pos = ManualEnd();
                bulk = true;
                foreach (var q in order) Queue.Insert(pos++, new QueueItem(q.T, q.Origin, q.Seq)); // fresh entries: see below
                bulk = false;
                RefreshSections();
            }
            moved += Queue.Skip(Index + 1).Count(q => q.Origin == QueueOrigin.Context);
        }
        var auto = Enumerable.Range(Index + 1, Math.Max(0, Queue.Count - Index - 1)).Where(i => Queue[i].Origin == QueueOrigin.Radio).ToList();
        if (auto.Count > 1)
        {
            var items = auto.Select(i => Queue[i]).ToList();
            var order = Shuffle ? SpreadArtists(items.OrderBy(_ => Random.Shared.Next()).ToList(), q => q.Artist)
                                : items.OrderBy(q => q.Seq).ToList();
            // Take the songs out and put fresh entries back in the new order. (Moving rows, or re-adding the same entries,
            // left screen readers and UI Automation showing a stale list: WPF reuses its old accessibility record.)
            bulk = true;
            foreach (var q in items) Queue.Remove(q);
            int pos = auto[0];
            foreach (var q in order) Queue.Insert(pos++, new QueueItem(q.T, q.Origin, q.Seq));
            bulk = false;
            RefreshSections();
            moved += items.Count;
        }
        return moved;
    }

    /// <summary>After shuffling, avoids the same artist twice in a row wherever another song can go in between.</summary>
    static List<T> SpreadArtists<T>(List<T> list, Func<T, string> artist)
    {
        for (int i = 1; i < list.Count; i++)
        {
            if (!SongKey.SameArtist(artist(list[i]), artist(list[i - 1]))) continue;
            for (int j = i + 1; j < list.Count; j++)
                if (!SongKey.SameArtist(artist(list[j]), artist(list[i - 1]))) { (list[i], list[j]) = (list[j], list[i]); break; }
        }
        return list;
    }

    Track? lastStart;
    DateTime lastStartAt;

    /// <summary>A double-click (the same song started twice within 0.8 s) must not queue it twice or restart it.</summary>
    bool IsRepeatStart(Track t)
    {
        bool repeat = lastStart != null && lastStart.Equals(t) && (DateTime.UtcNow - lastStartAt).TotalMilliseconds < 800;
        lastStart = t;
        lastStartAt = DateTime.UtcNow;
        return repeat;
    }

    // ---- autoplay: endless songs like the one you picked, from the same service ----
    Radio? radio, announced;
    string? contextName;
    bool waitingForMore, bulk;
    DateTime nextTopUp;
    const int KeepHistory = 40, TopUpBelow = 5;

    /// <summary>Adds similar songs to the end of the queue when fewer than five are left (never interrupts playback).</summary>
    async Task TopUpAsync()
    {
        if (!RadioEnabled || repeat != RepeatMode.Off || Current == null || DateTime.UtcNow < nextTopUp) return;
        int upcoming = Queue.Count - (Index + 1);
        if (upcoming >= TopUpBelow) return;
        if (radio == null)
        {
            // running out with no autoplay yet (end of a playlist, or of your own queue): continue with songs like the last one
            radio = Radio.Create(Queue[^1].T, providers);
            if (radio == null) return; // files on this PC have nothing to compare with
        }
        var r = radio;
        if (r.Busy) return;
        r.Busy = true;
        try
        {
            foreach (var q in Queue) r.MarkSeen(q.T);
            var songs = await r.NextAsync(upcoming == 0 ? 15 : 10);
            if (r != radio) return; // you started something else meanwhile
            int autoStart = Index + 1;
            while (autoStart < Queue.Count && Queue[autoStart].Origin != QueueOrigin.Radio) autoStart++;
            bulk = true;
            foreach (var t in songs)
            {
                int at = Shuffle && autoStart < Queue.Count ? Random.Shared.Next(autoStart, Queue.Count + 1) : Queue.Count;
                Queue.Insert(at, new QueueItem(t, QueueOrigin.Radio));
            }
            bulk = false;
            RefreshSections();
            if (songs.Count == 0)
            {
                nextTopUp = DateTime.UtcNow.AddSeconds(30);
                Status?.Invoke($"Couldn't find more songs like {r.Seed.Title} on {r.Service} right now.");
                return;
            }
            if (announced != r) { announced = r; Status?.Invoke($"Autoplay: {songs.Count} songs like {r.Seed.Title}, more as you listen."); }
            if (waitingForMore && Index + 1 < Queue.Count) { waitingForMore = false; _ = StartAsync(Index + 1); }
        }
        catch (Exception ex)
        {
            nextTopUp = DateTime.UtcNow.AddSeconds(30); // don't hammer a service that is down
            var (_, why) = await Trouble.ReadAsync(ex, r.Service);
            if (r == radio) Status?.Invoke($"Autoplay is waiting: {why}.");
        }
        finally { r.Busy = false; }
    }

    /// <summary>Gives the first song of each part of the queue its section title.</summary>
    void RefreshSections()
    {
        if (bulk) return;
        string? prev = null;
        for (int i = 0; i < Queue.Count; i++)
        {
            var q = Queue[i];
            string key = i < Index ? "played"
                : i == Index ? "now playing"
                : q.Origin switch
                {
                    QueueOrigin.Manual => "next in queue",
                    QueueOrigin.Context => contextName != null ? $"next from {contextName}" : "next from your list",
                    _ => radio != null ? $"autoplay · songs like {radio.Seed.Title}" : "autoplay",
                };
            q.Header = key == prev ? null : key;
            prev = key;
        }
        Changed?.Invoke();
    }

    /// <summary>Takes a song out of the queue (not the one playing). A playlist song stays out when you shuffle or repeat.</summary>
    public void Remove(QueueItem q)
    {
        int i = Queue.IndexOf(q);
        if (i < 0 || i == Index) return;
        if (i > Index && FromList(q)) leftOut.Add(ListPos(q));
        bulk = true;
        Queue.RemoveAt(i);
        if (i < Index) Index--;
        bulk = false;
        RefreshSections();
        if (i > Index && q.Origin == QueueOrigin.Radio) _ = TopUpAsync(); // pruning autoplay: new suggestions take their place
    }

    /// <summary>
    /// Empties the queue after the current song. The playlist it came from is let go too, so shuffle or repeat can't
    /// refill it. Returns how many songs went, and a way to put them back.
    /// </summary>
    public (int Count, Action Undo) ClearUpcoming()
    {
        var gone = Queue.Skip(Index + 1).ToList();
        var (tracks, start, name, loop) = (contextTracks, contextBase, contextName, loopFrom);
        RemoveUpcoming(_ => true);
        contextTracks = null;
        contextName = null;
        var here = loopFrom = Current; // repeat all now repeats this song
        return (gone.Count, () =>
        {
            // unless you started something else meanwhile: then the songs come back, but that stays what you're playing from
            if (contextTracks == null && loopFrom == here) (contextTracks, contextBase, contextName, loopFrom) = (tracks, start, name, loop);
            bulk = true;
            foreach (var q in gone) Queue.Insert(SectionEnd(q.Origin), new QueueItem(q.T, q.Origin, q.Seq));
            bulk = false;
            RefreshSections();
        });
    }

    /// <summary>
    /// Which part of the queue a song joins when it lands at index <paramref name="to"/> (counted without the song itself):
    /// its own part if it touches it, otherwise the part above; right after the current song it counts as queued by you.
    /// </summary>
    public QueueOrigin LandingPart(QueueItem q, int to)
    {
        var rest = Queue.Where(x => x != q).ToList();
        QueueOrigin? above = to - 1 > Index && to - 1 < rest.Count ? rest[to - 1].Origin : null;
        QueueOrigin? below = to < rest.Count ? rest[to].Origin : null;
        return above == q.Origin || below == q.Origin ? q.Origin : above ?? QueueOrigin.Manual;
    }

    /// <summary>Moves an upcoming song so it ends up at index <paramref name="to"/>. Returns its new entry, or null if nothing moved.</summary>
    public QueueItem? Move(QueueItem q, int to)
    {
        int from = Queue.IndexOf(q);
        to = Math.Clamp(to, Index + 1, Math.Max(Index + 1, Queue.Count - 1));
        if (from <= Index || from == to) return null;
        var part = LandingPart(q, to);
        if (ListPos(q) is >= 0 and var pos) { if (part == QueueOrigin.Context) leftOut.Remove(pos); else leftOut.Add(pos); }
        // a fresh entry rather than the same one moved: WPF would keep showing screen readers the old order
        var moved = new QueueItem(q.T, part, q.Seq);
        if (prefetchFor == q) prefetchFor = moved;
        bulk = true;
        Queue.RemoveAt(from);
        Queue.Insert(to, moved);
        bulk = false;
        RefreshSections();
        return moved;
    }

    // ---- fades ----
    /// <summary>
    /// VLC prepares up to 2 s of sound ahead of what you hear (AOUT_MAX_PREPARE_TIME), and a song's own gain is applied
    /// as the sound is prepared, so it is heard about that much later. A crossfade from a VLC song therefore starts
    /// 2 s earlier, and the old song is stopped 2 s after its fade, so what you hear lines up with the end of the song.
    /// </summary>
    const int FadeLeadMs = 2000;

    /// <summary>
    /// How loud (0-1) a crossfaded song starts. VLC works out the first 2 s of a new song in one go, at whatever its
    /// gain is at that moment, so the next song comes in quietly under the old one for those 2 s; then both fade.
    /// Nothing of it is lost, and the level only ever changes smoothly.
    /// </summary>
    const double PrerollGain = 0.25;

    async Task FadeDeckAsync(Deck d, bool fadeIn, int ms, bool stopAfter, double from = 0)
    {
        int fg = ++d.FadeGen;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await Task.Delay(40);
            if (d.FadeGen != fg) return;
            double p = Math.Min(1, clock.ElapsedMilliseconds / (double)Math.Max(1, ms));
            // equal-power curve so the overlap doesn't dip in loudness
            d.Gain = fadeIn ? from + (1 - from) * Math.Sin(p * Math.PI / 2) : Math.Cos(p * Math.PI / 2);
            if (p >= 1) break;
        }
        if (!stopAfter) return;
        await Task.Delay(FadeLeadMs); // its last, already faded sound is still on its way to the speakers
        if (d.FadeGen == fg) d.Stop();
    }

    int spFadeGen;
    async Task FadeSpotifyAsync(double from, double to, int ms, int delayMs = 0)
    {
        int g = ++spFadeGen;
        if (delayMs > 0) { await Task.Delay(delayMs); if (g != spFadeGen) return; }
        int steps = Math.Clamp(ms / 300, 2, 14); // each step is a Spotify call, so keep them coarse
        for (int i = 1; i <= steps; i++)
        {
            await Task.Delay(ms / steps);
            if (g != spFadeGen) return;
            double p = i / (double)steps;
            double v = to > from ? from + (to - from) * Math.Sin(p * Math.PI / 2) : to + (from - to) * Math.Cos(p * Math.PI / 2);
            await Quiet(() => sp.VolumeAsync(v));
        }
    }

    // ---- playing ----
    bool loading;           // the link of the song on show is being looked up
    bool waiting;           // its stream is open, but nothing has been heard of it yet
    long startAt;           // where in the song it starts
    string? loadingText, announcedDevice;

    /// <summary>What to show while a song is on its way ("loading…", "reconnecting…"); null once it plays.</summary>
    public string? LoadingText => loading || waiting ? loadingText : null;

    /// <summary>Plays the song at this place in the queue, from its beginning.</summary>
    public Task PlayAt(int i)
    {
        CancelSleepFade();
        return StartAsync(i);
    }

    /// <param name="at">Where in the song to start (ms).</param>
    /// <param name="same">The song on show goes on (after reopening Nocturne, or when its stream broke off): it isn't announced again.</param>
    async Task StartAsync(int i, bool fade = false, long at = 0, bool same = false, string? text = null)
    {
        if (i < 0 || i >= Queue.Count) return;
        int g = ++playGen;
        transitioning = loading = true;
        waiting = held = waitingForMore = false;
        startAt = at;
        int fadeMs = fade ? CrossfadeMs : 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool wasSpotify = curSpotify && Playing;
        Deck? oldDeck = !curSpotify && decks[deckIdx].Active ? decks[deckIdx] : null;
        var item = Queue[i];
        var t = item.T;
        loadingText = text ?? (t.Source == "Spotify" ? "starting Spotify…" : "loading…");
        if (same) _ = TopUpAsync(); else SetCurrent(i);
        if (!Playing) SetPlaying(true); // pressing pause while it loads then works
        try
        {
            if (t.Source == "Spotify")
            {
                if (!sp.SignedIn) throw new PlayProblem(TroubleKind.Blocked, "Spotify isn't connected (see Settings)"); // a song never opens the sign-in page by itself
                if (wasSpotify && fadeMs > 0) await FadeSpotifyAsync(Level, 0, fadeMs / 2); // one Spotify device: fade out, then in
                if (g != playGen) return;
                spFadeGen++;
                // from a song on this PC's player: that one starts fading now (heard in 2 s, see FadeLeadMs), and this
                // one comes in quietly under it, then rises in step with it
                bool overlap = fadeMs > 0 && oldDeck != null;
                double from = overlap ? Level * PrerollGain : 0;
                sp.TargetVolume = fadeMs > 0 ? from : Level; // applied before the music starts, so it never starts loud
                if (overlap) _ = FadeDeckAsync(oldDeck!, false, fadeMs, true);
                long begin = startAt;
                var dev = await sp.PlayAsync(t.OpenUri!, begin);
                if (g != playGen)
                {
                    if (held || Current?.Source != "Spotify") await Quiet(sp.PauseAsync); // you paused or moved on while it was starting
                    return;
                }
                if (oldDeck != null && !overlap) oldDeck.Stop();
                curSpotify = true;
                spUri = t.OpenUri; rProgress = (int)startAt; rDuration = t.DurationMs; rPlaying = true;
                rStamp = lastPoll = DateTime.UtcNow;
                if (startAt != begin) await Quiet(() => sp.SeekAsync((int)startAt)); // the seek bar moved while it was starting
                if (fadeMs > 0) _ = FadeSpotifyAsync(from, Level, fadeMs, overlap ? Math.Max(0, FadeLeadMs - (int)clock.ElapsedMilliseconds) : 0);
                else await Quiet(() => sp.VolumeAsync(Level));
                if (dev != "Nocturne" && dev != announcedDevice) Status?.Invoke($"Spotify songs play on {dev}.");
                announcedDevice = dev;
            }
            else
            {
                string? url = prefetchFor == item ? prefetchUrl : null;
                prefetchFor = null; prefetchUrl = null;
                url ??= await providers[t.Source].ResolveAsync(t).WaitAsync(TimeSpan.FromSeconds(45));
                if (g != playGen) return;
                if (url == null) throw new PlayProblem(TroubleKind.Song, "it can't be streamed");
                if (t.Source == "Local" && !File.Exists(url)) throw new PlayProblem(TroubleKind.Song, "the file isn't on this PC any more");

                if (wasSpotify)
                {
                    spFadeGen++;
                    if (fadeMs > 0) _ = FadeSpotifyOutAndPauseAsync(fadeMs, FadeLeadMs); // in step with this song's fade, which is heard 2 s after it's applied
                    else await Quiet(sp.PauseAsync);
                }
                int nd = oldDeck != null ? 1 - deckIdx : deckIdx;
                if (oldDeck != null) { if (fadeMs > 0) _ = FadeDeckAsync(oldDeck, false, fadeMs, true); else oldDeck.Stop(); }
                var d = decks[nd];
                d.FadeGen++;
                deckIdx = nd;
                curSpotify = false;
                long begin = startAt;
                await d.PlayAsync(url, Level, begin, fadeMs > 0 ? PrerollGain : 1); // both songs at your volume; the fade is in each song's own gain
                if (g != playGen) return;
                if (startAt != begin) d.TimeMs = startAt; // the seek bar moved while the engine was loading
                if (fadeMs > 0) _ = FadeDeckAsync(d, true, fadeMs, false, PrerollGain);
                waiting = true;
            }
            startedAt = DateTime.UtcNow;
            toggleSeen = true;
            (seenFor, seenPos, seenLen, stuck) = (item, startAt, t.DurationMs, 0);
            loading = false;
        }
        catch (Exception ex) { if (g == playGen) await FailedAsync(item, ex, g); }
        finally { if (g == playGen) transitioning = false; }
    }

    async Task FadeSpotifyOutAndPauseAsync(int ms, int delayMs)
    {
        await FadeSpotifyAsync(Level, 0, ms, delayMs);
        if (!curSpotify) await Quiet(sp.PauseAsync);
    }

    /// <summary>The song played to its end: repeat it, go on to the next one, or wait for more.</summary>
    void Advance()
    {
        if (StopAfterSong) StopHere();
        else if (repeat == RepeatMode.One) _ = RestartCurrentAsync();
        else if (AutoAdvance && Index + 1 < Queue.Count) _ = StartAsync(Index + 1);
        else if (AutoAdvance && repeat == RepeatMode.All) _ = StartAsync(PrepareLoop());
        else
        {
            Hold(Index, 0); // play starts it again
            if (AutoAdvance && RadioEnabled && repeat == RepeatMode.Off) { waitingForMore = true; _ = TopUpAsync(); } // continues as soon as songs arrive
        }
    }

    /// <summary>Repeat one: the same song from the start, reusing its stream (no new lookup, no gap to speak of).</summary>
    async Task RestartCurrentAsync()
    {
        startedAt = DateTime.UtcNow;
        startAt = seenPos = 0;
        int g = playGen;
        try { if (!await decks[deckIdx].RestartAsync()) await StartAsync(Index); }
        catch (Exception ex) { if (Current is { } it && g == playGen) await FailedAsync(it, ex, g); }
    }

    async Task AutoNextAsync()
    {
        transitioning = true;
        if (AutoAdvance && Index + 1 < Queue.Count) await StartAsync(Index + 1, fade: true);
        else if (AutoAdvance && repeat == RepeatMode.All && Queue.Count > 0) await StartAsync(PrepareLoop(), fade: true);
        else
        {
            transitioning = false; // last song: let it finish on its own (and end normally)
            if (AutoAdvance && RadioEnabled && repeat == RepeatMode.Off) { waitingForMore = true; _ = TopUpAsync(); }
        }
    }

    async Task PrefetchAsync()
    {
        int n = Index + 1;
        if (prefetching || n >= Queue.Count) return;
        var it = Queue[n];
        if (prefetchFor == it || it.T.Source == "Spotify") return;
        prefetching = true;
        try { var u = await providers[it.T.Source].ResolveAsync(it.T); prefetchUrl = u; prefetchFor = u != null ? it : null; }
        catch { }
        prefetching = false;
    }

    /// <summary>Called about 4 times a second: returns position/length and starts crossfades on time.</summary>
    public async Task<(long Pos, long Len)> TickAsync()
    {
        var it = Current;
        if (it == null) return (0, 0);
        if (held || loading) return (startAt, it.T.DurationMs > 0 ? it.T.DurationMs : seenFor == it ? seenLen : 0);
        long pos, len;
        if (curSpotify)
        {
            var now = DateTime.UtcNow;
            if (!polling && (now - lastPoll).TotalMilliseconds > 1500)
            {
                polling = true; lastPoll = now;
                try
                {
                    if (await sp.StateAsync() is { } st)
                    {
                        if (held || loading || Current != it) return (startAt, it.T.DurationMs); // you did something else meanwhile
                        if (st.Uri == spUri)
                        {
                            rPlaying = st.Playing; rProgress = st.Progress; rDuration = st.Duration; rStamp = DateTime.UtcNow;
                            if (st.Playing == Playing) toggleSeen = true;
                            else if (!transitioning && (now - startedAt).TotalSeconds > 4 && (now - toggledAt).TotalSeconds > 3)
                            {
                                // paused or resumed in Spotify itself: show it. But if you just pressed play and its player never
                                // reacted (after the PC slept, say), the song is started again from here.
                                if (toggleSeen || !Playing) SetPlaying(st.Playing);
                                else { toggleSeen = true; _ = StartAsync(Index, at: st.Progress, same: true); }
                            }
                        }
                        else if (!transitioning && Playing && (now - startedAt).TotalSeconds > 4) // Spotify moved on
                        {
                            if (StopAfterSong) StopHere();
                            else if (repeat == RepeatMode.One) _ = StartAsync(Index);
                            else await AutoNextAsync();
                        }
                    }
                }
                catch { }
                finally { polling = false; }
            }
            len = rDuration > 0 ? rDuration : it.T.DurationMs;
            pos = rPlaying ? Math.Min(rProgress + (long)(DateTime.UtcNow - rStamp).TotalMilliseconds, len) : rProgress;
        }
        else
        {
            var d = decks[deckIdx];
            pos = Math.Max(0, d.TimeMs);
            len = d.LengthMs > 0 ? d.LengthMs : it.T.DurationMs;
            if (waiting && pos > startAt) waiting = false;
            if (IsStuck(d, it, pos)) { _ = RecoverAsync(it, ReachedMs()); return (pos, len); }
        }
        if (pos > 0 && seenFor == it) (seenPos, seenLen) = (pos, len);
        if (pos > startAt + 3000) ItPlays(it, pos);

        // what's left in real time: at 1.5× a minute of song is over in 40 s
        double speed = curSpotify ? 1 : rate;
        long remain = (long)((len - pos) / speed), realLen = (long)(len / speed);
        if (Playing && Index == Queue.Count - 1 && len > 0 && remain < 30000) _ = TopUpAsync(); // last song ending soon: get more now
        if (Playing && !transitioning && len > 0 && pos > 0)
        {
            if (StopAfterSong)
            {
                // the last song plays to its very end; Spotify would move on by itself, so that one is stopped just before
                if (curSpotify && remain <= 1200 && realLen > 2400) StopHere();
                return (pos, len);
            }
            if (remain < CrossfadeMs + 25000 && repeat != RepeatMode.One) _ = PrefetchAsync();
            var next = Index + 1 < Queue.Count ? Queue[Index + 1].T : null;
            long trigger = CrossfadeMs <= 0 ? (curSpotify ? 1200 : 0)                               // Spotify must be cut before it ends
                         : curSpotify && next?.Source == "Spotify" ? Math.Max(CrossfadeMs, 1200)  // one Spotify player: out, then in
                         : CrossfadeMs + FadeLeadMs;                                              // see FadeLeadMs
            if (repeat == RepeatMode.One)
            {
                // the same song again: Spotify is sent back to the start before it moves on by itself; VLC songs restart when they end
                if (curSpotify && remain <= 1200 && realLen > 2400) { transitioning = true; await SeekAsync(0); startedAt = DateTime.UtcNow; transitioning = false; }
            }
            else if (trigger > 0 && realLen > trigger * 2 && remain <= trigger && (Index + 1 < Queue.Count || (repeat == RepeatMode.All && AutoAdvance))) await AutoNextAsync();
        }
        return (pos, len);
    }

    public Task TogglePauseAsync()
    {
        CancelSleepFade();
        if (Current == null) return Task.CompletedTask;
        if (held) return StartAsync(Index, at: startAt, same: true);
        if (loading && Playing) { Hold(Index, startAt); return Task.CompletedTask; } // paused while it loads: it won't start by itself
        return SetPausedAsync(Playing);
    }

    DateTime toggledAt;      // when you last paused or resumed a Spotify song
    bool toggleSeen = true;  // and whether Spotify has done it

    async Task SetPausedAsync(bool pause)
    {
        SetPlaying(!pause);
        if (curSpotify)
        {
            rProgress = rPlaying ? rProgress + (int)(DateTime.UtcNow - rStamp).TotalMilliseconds : rProgress;
            rPlaying = !pause; rStamp = lastPoll = toggledAt = DateTime.UtcNow;
            toggleSeen = false;
            try { await (pause ? sp.PauseAsync() : sp.ResumeAsync()); }
            catch when (!pause) { if (Playing && curSpotify) await StartAsync(Index, at: rProgress, same: true); } // its player is gone (the app was closed, say): start the song again from here
            catch (Exception ex) { Status?.Invoke(await Trouble.SayAsync(ex, "Spotify")); }
        }
        else
        {
            decks[deckIdx].SetPaused(pause);
            if (pause) { var other = decks[1 - deckIdx]; if (other.Active) other.Stop(); } // drop a fading-out song
        }
    }

    public async Task SeekAsync(long ms)
    {
        if (Current == null) return;
        if (held || loading) { startAt = ms; return; } // it starts from there
        if (curSpotify)
        {
            rProgress = (int)ms; rStamp = lastPoll = DateTime.UtcNow;
            try { await sp.SeekAsync((int)ms); }
            catch (Exception ex) { Status?.Invoke(await Trouble.SayAsync(ex, "Spotify")); }
        }
        else { (sought, soughtAt) = (ms, DateTime.UtcNow); decks[deckIdx].TimeMs = ms; }
    }

    public Task NextAsync() =>
        Index + 1 < Queue.Count ? PlayAt(Index + 1)
        : repeat == RepeatMode.All && Queue.Count > 0 ? PlayAt(PrepareLoop())
        : Task.CompletedTask;

    /// <summary>Where the song is now, without any of the side effects of <see cref="TickAsync"/>.</summary>
    public long PositionMs() => held || loading ? startAt
        : curSpotify ? (rPlaying ? rProgress + (long)(DateTime.UtcNow - rStamp).TotalMilliseconds : rProgress)
        : Math.Max(0, decks[deckIdx].TimeMs);

    /// <summary>
    /// Like Spotify: more than 3 seconds into a song (real time, whatever the speed), previous starts it again;
    /// otherwise it goes to the song before (with repeat all, from the first song to the last).
    /// </summary>
    public async Task PrevAsync()
    {
        if (Current == null) return;
        bool restart = PositionMs() / EffectiveRate > 3000;
        if (restart || (Index <= 0 && repeat != RepeatMode.All)) await SeekAsync(0);
        else if (Index <= 0) await PlayAt(Queue.Count - 1);
        else await PlayAt(Index - 1);
    }

    public double Volume
    {
        get => volume;
        set
        {
            CancelSleepFade();
            volume = value;
            if (!curSpotify) foreach (var d in decks) if (d.Active) d.Volume = value; // a crossfade in progress carries on: it lives in each song's gain
        }
    }

    public Task SpotifyVolumeAsync() => curSpotify ? Quiet(() => sp.VolumeAsync(Level)) : Task.CompletedTask;
}
