using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>Song identity across uploads and services: lower-case, no brackets, no "feat.", letters and digits only.</summary>
static class SongKey
{
    static string Clean(string s)
    {
        s = s.ToLowerInvariant();
        s = Regex.Replace(s, @"[\(\[【（][^\)\]】）]*[\)\]】）]", " ");          // (Official Video), [MV], 【...】
        s = Regex.Replace(s, @"\s(feat\.?|ft\.?|featuring|with)\s.*$", " ");  // feat. ... to the end
        s = Regex.Replace(s, @"[^\p{L}\p{N}]+", " ");                           // punctuation and symbols
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    /// <summary>
    /// The song's own title: drops the artist from "Artist - Title" video names and the romanised
    /// half of titles like "初恋の人 - Hatsukoino Hito".
    /// </summary>
    public static string TitleOnly(string title, string artist)
    {
        var parts = title.Split(" - ", 2);
        if (parts.Length == 2)
        {
            if (SameArtist(parts[0], artist)) return parts[1].Trim();
            if (Regex.IsMatch(parts[0], @"[^\x00-\x7F]") && !Regex.IsMatch(parts[1], @"[^\x00-\x7F]")) return parts[0].Trim();
        }
        return title;
    }

    static string FirstArtist(string artist) => artist.Split(new[] { ",", " & ", " x ", " × " }, StringSplitOptions.None)[0];

    public static bool SameArtist(string a, string b)
    {
        string x = Clean(FirstArtist(a)), y = Clean(FirstArtist(b));
        if (x.Length == 0 || y.Length == 0) return false;
        return x == y || x.Contains(y) || y.Contains(x);
    }

    public static bool SameTitle(string a, string b)
    {
        string x = Clean(a), y = Clean(b);
        if (x.Length == 0 || y.Length == 0) return false;
        return x == y || (Math.Min(x.Length, y.Length) >= 2 && (x.Contains(y) || y.Contains(x)));
    }

    public static string Of(Track t) => Clean(FirstArtist(t.Artist)) + "|" + Clean(TitleOnly(t.Title, t.Artist));

    // Words that don't make a different song: re-uploads, edits and filler.
    static readonly HashSet<string> Filler = new()
    {
        "my", "the", "a", "an", "of", "feat", "ft", "prod", "remix", "mix", "edit", "slowed", "reverb", "sped", "speed", "up",
        "nightcore", "version", "ver", "original", "official", "audio", "lyrics", "lyric", "video", "cover", "x", "and",
    };

    /// <summary>
    /// The words of a SoundCloud title, ignoring the uploader. On SoundCloud the "artist" is whoever uploaded the file,
    /// so one viral song arrives many times as "3rd Coast - Jealousy", "My Jealousy - 3rd Coast", "...(2Step Mix)" ...
    /// </summary>
    public static HashSet<string> TitleWords(string title) =>
        Clean(title).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Filler.Contains(w)).ToHashSet();

    /// <summary>Same song by title words: identical word sets, or one set (2+ words) inside the other.</summary>
    public static bool SameWords(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return false;
        if (a.SetEquals(b)) return true;
        var (small, big) = a.Count <= b.Count ? (a, b) : (b, a);
        return small.Count >= 2 && small.IsSubsetOf(big);
    }
}

/// <summary>One page of suggestions from a service, and how to ask for the next page (null = this list is used up).</summary>
sealed record RadioPage(List<Track> Tracks, object? More);

/// <summary>Where a service gets "songs like this" from.</summary>
abstract class RadioSource
{
    public abstract Task<RadioPage> StartAsync(Track seed);
    public abstract Task<RadioPage> MoreAsync(object more);

    public static RadioSource? For(Track t, Dictionary<string, IProvider> providers) => t.Source switch
    {
        "YouTube Music" => new YouTubeRadio(),
        "SoundCloud" when providers["SoundCloud"] is SoundCloud sc => new SoundCloudRadio(sc),
        "Spotify" when providers["Spotify"] is Spotify sp => new SpotifyRadio(sp),
        _ => null, // files on this PC: nothing to compare with
    };
}

/// <summary>YouTube Music's own song radio (the "Up next" mix).</summary>
sealed class YouTubeRadio : RadioSource
{
    public override async Task<RadioPage> StartAsync(Track seed)
    {
        var (tracks, more) = await YouTubeMusic.RadioAsync(seed.Id);
        return new RadioPage(tracks, more);
    }
    public override async Task<RadioPage> MoreAsync(object more)
    {
        var (tracks, next) = await YouTubeMusic.RadioAsync("", (string)more);
        return new RadioPage(tracks, next);
    }
}

/// <summary>SoundCloud's station for the track (or its related tracks).</summary>
sealed class SoundCloudRadio : RadioSource
{
    readonly SoundCloud sc;
    public SoundCloudRadio(SoundCloud sc) { this.sc = sc; }
    public override async Task<RadioPage> StartAsync(Track seed)
    {
        var (tracks, more) = await sc.StationAsync(seed.Id);
        return new RadioPage(tracks, more);
    }
    public override async Task<RadioPage> MoreAsync(object more)
    {
        var (tracks, next) = await sc.NextPageAsync((string)more);
        return new RadioPage(tracks, next);
    }
}

/// <summary>
/// Spotify no longer lets apps like Nocturne use its recommendations, related artists or top tracks (measured: 404/403).
/// So the similar songs come from YouTube Music's radio for the same song, and each one is looked up on Spotify:
/// only confident matches (same artist and title) are queued, and they play from Spotify.
/// A few songs from the same artist's albums are mixed in; your own top tracks are the last resort.
/// </summary>
sealed class SpotifyRadio : RadioSource
{
    readonly Spotify sp;
    public SpotifyRadio(Spotify sp) { this.sp = sp; }

    sealed class State
    {
        public readonly List<(string Title, string Artist)> Todo = new();  // similar songs not yet looked up on Spotify
        public string? YtMore;                                              // next page of the YouTube Music radio
        public List<Track> SameArtist = new();
        public bool TriedTop;
    }

    public override async Task<RadioPage> StartAsync(Track seed)
    {
        var st = new State();
        try
        {
            string title = SongKey.TitleOnly(seed.Title, seed.Artist), artist = seed.Artist.Split(',')[0];
            var hits = await new YouTubeMusic().SearchAsync($"{artist} {title}");
            var match = hits.FirstOrDefault(h => SongKey.SameArtist(h.Artist, artist) && SongKey.SameTitle(SongKey.TitleOnly(h.Title, h.Artist), title))
                        ?? hits.FirstOrDefault(h => SongKey.SameArtist(h.Artist, artist));
            if (match != null)
            {
                var (tracks, more) = await YouTubeMusic.RadioAsync(match.Id);
                st.Todo.AddRange(tracks.Skip(1).Select(t => (SongKey.TitleOnly(t.Title, t.Artist), t.Artist)));
                st.YtMore = more;
            }
        }
        catch { } // YouTube unreachable: same-artist songs and your top tracks still work
        try { st.SameArtist = (await sp.SameArtistAsync(seed.Id)).OrderBy(_ => Random.Shared.Next()).ToList(); } catch { }
        return await MapAsync(st);
    }

    public override Task<RadioPage> MoreAsync(object more) => MapAsync((State)more);

    async Task<RadioPage> MapAsync(State st)
    {
        var found = new List<Track>();
        int lookups = 0;
        try
        {
            while (found.Count < 10 && lookups < 16) // each lookup is one Spotify search: keep a batch small
            {
                if (st.Todo.Count == 0 && st.YtMore != null)
                {
                    try
                    {
                        var (t2, m2) = await YouTubeMusic.RadioAsync("", st.YtMore);
                        st.Todo.AddRange(t2.Select(t => (SongKey.TitleOnly(t.Title, t.Artist), t.Artist)));
                        st.YtMore = m2;
                    }
                    catch { st.YtMore = null; }
                }
                if (st.Todo.Count == 0) break;
                // take up to 4 candidates (a little shuffled, still mostly the closest first) and look them up at the same time
                var wave = new List<(string Title, string Artist)>();
                while (wave.Count < 4 && st.Todo.Count > 0)
                {
                    int i = Random.Shared.Next(Math.Min(6, st.Todo.Count));
                    wave.Add(st.Todo[i]);
                    st.Todo.RemoveAt(i);
                }
                lookups += wave.Count;
                var hits = await Task.WhenAll(wave.Select(w => sp.FindAsync(w.Title, w.Artist)));
                found.AddRange(hits.Where(h => h != null)!);
            }
        }
        catch (Spotify.RateLimitedException) { } // keep what we have; the next top-up tries again
        // about one same-artist song for every four
        for (int k = 0; k < Math.Max(1, found.Count / 4) && st.SameArtist.Count > 0; k++)
        {
            found.Insert(Random.Shared.Next(found.Count + 1), st.SameArtist[0]);
            st.SameArtist.RemoveAt(0);
        }
        // nothing similar found at all: fall back to what you listen to most
        if (found.Count == 0 && !st.TriedTop)
        {
            st.TriedTop = true;
            try { found.AddRange((await sp.TopAsync()).OrderBy(_ => Random.Shared.Next()).Take(10)); } catch { }
        }
        bool more = st.Todo.Count > 0 || st.YtMore != null || st.SameArtist.Count > 0;
        return new RadioPage(found, more ? st : null);
    }
}

/// <summary>
/// An endless "more like this" queue for one song, from that song's own service only.
/// Hands out songs in batches, in a shuffled but still similar order, never repeating a song (or another upload of it).
/// When a service's list runs out it starts again from one of the songs it already played, so it never ends.
/// </summary>
sealed class Radio
{
    public Track Seed { get; }
    public string Service => Seed.Source;
    public bool Busy { get; set; }

    readonly RadioSource source;
    readonly HashSet<string> seen = new();
    readonly List<Track> pool = new();    // fetched but not handed out yet
    readonly List<Track> handedOut = new();
    object? more;
    bool started;
    string lastArtist = "";

    // Songs any radio suggested recently (this session): tried last, so two radios on similar songs don't repeat each other.
    static readonly Queue<string> recent = new();
    static readonly HashSet<string> recentSet = new();

    Radio(Track seed, RadioSource source)
    {
        Seed = seed;
        this.source = source;
        MarkSeen(seed);
    }

    public static Radio? Create(Track seed, Dictionary<string, IProvider> providers) =>
        RadioSource.For(seed, providers) is { } src ? new Radio(seed, src) : null;

    static string Id(Track t) => t.Source + ":" + t.Id;

    readonly List<HashSet<string>> seenWords = new(); // SoundCloud only: titles already used, as word sets

    public void MarkSeen(Track t)
    {
        seen.Add(Id(t));
        seen.Add(SongKey.Of(t));
        if (t.Source == "SoundCloud") seenWords.Add(SongKey.TitleWords(t.Title));
    }

    bool IsSeen(Track t)
    {
        if (seen.Contains(Id(t)) || seen.Contains(SongKey.Of(t))) return true;
        if (t.Source != "SoundCloud") return false;
        var w = SongKey.TitleWords(t.Title);
        return seenWords.Any(s => SongKey.SameWords(s, w));
    }

    static void Remember(string key)
    {
        if (!recentSet.Add(key)) return;
        recent.Enqueue(key);
        if (recent.Count > 500) recentSet.Remove(recent.Dequeue());
    }

    /// <summary>Up to <paramref name="count"/> new songs. Fewer (or none) only if the service has nothing new to offer right now.</summary>
    public async Task<List<Track>> NextAsync(int count)
    {
        var picked = new List<Track>();
        int dry = 0;
        while (picked.Count < count && dry < 4)
        {
            if (pool.Count == 0)
            {
                RadioPage page;
                if (!started) page = await source.StartAsync(Seed);
                else if (more != null) page = await source.MoreAsync(more);
                else
                {
                    // this list is used up: start over from one of the recent songs (keeps the style, adds variety)
                    var from = handedOut.Count > 0 ? handedOut[Random.Shared.Next(Math.Max(0, handedOut.Count - 10), handedOut.Count)] : Seed;
                    page = await source.StartAsync(from);
                }
                started = true;
                more = page.More;
                var fresh = page.Tracks.Where(t => t.Source == Service && !IsSeen(t)).ToList();
                if (fresh.Count == 0) { dry++; continue; } // nothing new on this page: next page, or start over (gives up after 4 empty tries)
                dry = 0;
                // shuffle in small windows: random order, but the closest matches still tend to come first
                for (int w = 0; w < fresh.Count; w += 8)
                    pool.AddRange(fresh.Skip(w).Take(8).OrderBy(_ => Random.Shared.Next()));
            }
            // prefer a song not suggested recently and not by the same artist as the previous one
            int pick = 0;
            for (int k = 0; k < Math.Min(5, pool.Count); k++)
                if (!SongKey.SameArtist(pool[k].Artist, lastArtist) && !recentSet.Contains(SongKey.Of(pool[k]))) { pick = k; break; }
            var t = pool[pick];
            pool.RemoveAt(pick);
            if (IsSeen(t)) continue;
            MarkSeen(t);
            Remember(SongKey.Of(t));
            lastArtist = t.Artist;
            handedOut.Add(t);
            picked.Add(t);
        }
        return picked;
    }
}
