using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using YamlDotNet.RepresentationModel;

namespace GlassPlayer;

/// <summary>One word (or syllable) of a word-synced line, in milliseconds from the start of the song.</summary>
public record LyricWord(int Start, int End, string Text);

/// <summary>A lyric line. Ms: when it starts (-1 for lyrics without timing). End: when it ends (-1 if unknown).
/// Words: per-word timing when known. Extra: a second line sung at the same moment (often a translation).</summary>
public record LyricLine(int Ms, string Text, int End = -1, IReadOnlyList<LyricWord>? Words = null, string? Extra = null);

public enum LyricsKind { WordSynced, Synced, Plain, Instrumental, NotFound }

/// <summary>Lyrics for one song. Note: shown above plain lyrics (why they don't follow the song).</summary>
public sealed record LyricsResult(LyricsKind Kind, List<LyricLine> Lines, string? Note = null)
{
    public bool Synced => Kind is LyricsKind.WordSynced or LyricsKind.Synced;
}

/// <summary>The lyrics service couldn't be reached or refused (the message says what to do).</summary>
public sealed class LyricsUnavailableException(string message) : Exception(message);

/// <summary>
/// Lyrics from LRCLIB (lrclib.net), a free, open lyrics library. Asks first for the version with the song's exact
/// length (its timing fits), then searches all versions if that has no timing. Usually one request per song; results
/// are kept on disk, so a song you play again (or go back to) needs no request at all.
/// </summary>
static class Lyrics
{
    static readonly HttpClient Http = Make();
    static HttpClient Make()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        // LRCLIB asks every client to say who it is (name, version, project page)
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Nocturne/1.0 (https://github.com/Jonzu00/GlassPlayer)");
        return h;
    }

    // ---- cache: memory (this session) and disk (lyrics found: 30 days; "not found": 3 days) ----
    static readonly object gate = new();
    static readonly Dictionary<string, LyricsResult> mem = new();
    static readonly Queue<string> memOrder = new();
    static readonly Dictionary<string, Task<LyricsResult>> inflight = new();
    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "lyrics");
    static string Key(Track t) => t.Source + "|" + t.Id;

    /// <summary>Lyrics for a song: from memory, disk, or lrclib.net. Throws <see cref="LyricsUnavailableException"/> when the service can't be reached.</summary>
    public static Task<LyricsResult> GetAsync(Track t)
    {
        string key = Key(t);
        lock (gate)
        {
            if (mem.TryGetValue(key, out var hit)) return Task.FromResult(hit);
            if (inflight.TryGetValue(key, out var running)) return running; // already on its way (e.g. fetched ahead)
            var task = LoadAsync(t, key);
            inflight[key] = task;
            task.ContinueWith(_ => { lock (gate) inflight.Remove(key); }, TaskScheduler.Default);
            return task;
        }
    }

    /// <summary>Fetches a song's lyrics ahead of time (the next song), quietly.</summary>
    public static void Prefetch(Track t) => GetAsync(t).ContinueWith(x => _ = x.Exception, TaskScheduler.Default);

    static async Task<LyricsResult> LoadAsync(Track t, string key)
    {
        var r = await Task.Run(() => ReadDisk(key)) ?? await FetchAsync(t);
        lock (gate)
        {
            mem[key] = r; memOrder.Enqueue(key);
            while (memOrder.Count > 80) mem.Remove(memOrder.Dequeue());
        }
        return r;
    }

    record DiskEntry(int V, DateTime Saved, LyricsKind Kind, List<LyricLine> Lines, string? Note);
    static string FileFor(string key) => Path.Combine(Dir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))) + ".json");

    static LyricsResult? ReadDisk(string key)
    {
        try
        {
            var f = FileFor(key);
            if (!File.Exists(f)) return null;
            var e = JsonSerializer.Deserialize<DiskEntry>(File.ReadAllText(f));
            if (e == null || e.V != 1) return null;
            var maxAge = e.Kind == LyricsKind.NotFound ? TimeSpan.FromDays(3) : TimeSpan.FromDays(30);
            if (DateTime.UtcNow - e.Saved > maxAge) return null; // look again: the library grows
            return new LyricsResult(e.Kind, e.Lines, e.Note);
        }
        catch { return null; }
    }

    static void WriteDisk(string key, LyricsResult r)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FileFor(key), JsonSerializer.Serialize(new DiskEntry(1, DateTime.UtcNow, r.Kind, r.Lines, r.Note)));
        }
        catch { }
    }

    /// <summary>Keeps the lyrics folder small: the 1,500 most recently saved songs.</summary>
    public static void Trim()
    {
        try
        {
            var files = new DirectoryInfo(Dir).GetFiles("*.json");
            foreach (var f in files.OrderByDescending(f => f.LastWriteTimeUtc).Skip(1500)) f.Delete();
        }
        catch { }
    }

    // ---- lrclib.net ----
    static string E(string s) => Uri.EscapeDataString(s);
    // NOCTURNE_LYRICS_HOST points lookups elsewhere, only to test the "couldn't load" screen without touching anything else
    static readonly string Host = Environment.GetEnvironmentVariable("NOCTURNE_LYRICS_HOST") is { Length: > 0 } h ? h.TrimEnd('/') : "https://lrclib.net";

    static async Task<LyricsResult> FetchAsync(Track t)
    {
        LyricsResult? r = null;
        bool first = true;
        foreach (var (artist, title) in Names(t)) // usually one try; more only for titles with " - " that found nothing
        {
            if ((r = await FetchAsync(artist, title, t.DurationMs / 1000, first)) != null) break;
            first = false;
        }
        r ??= new LyricsResult(LyricsKind.NotFound, new());
        WriteDisk(Key(t), r);
        return r;
    }

    static async Task<LyricsResult?> FetchAsync(string artist, string title, int dur, bool thorough)
    {
        string names = $"track_name={E(title)}&artist_name={E(artist)}";
        LyricsResult? pick = null;
        if (thorough && dur is >= 1 and <= 3600)
        {
            // LRCLIB's own best match for this exact length (within 2 s), so its timing fits this recording.
            // Usually one request is all a song needs.
            if (await RequestAsync($"/api/get?{names}&duration={dur}") is { ValueKind: JsonValueKind.Object } o)
                pick = Quality(o) switch { <= 1 => Build(o, timed: true), 3 => new LyricsResult(LyricsKind.Instrumental, new()), _ => null };
        }
        if (pick == null)
        {
            // every version LRCLIB has (up to 20), to choose from by length and timing quality
            if (await RequestAsync($"/api/search?{names}") is { ValueKind: JsonValueKind.Array } a)
                pick = Pick(a.EnumerateArray().ToList(), dur, title);
        }
        if (pick == null && thorough && dur == 0 && await RequestAsync($"/api/get?{names}") is { ValueKind: JsonValueKind.Object } any)
            pick = Pick(new() { any }, dur, title); // length unknown: LRCLIB's looser name matching
        return pick;
    }

    /// <summary>One request, with LRCLIB's rules: wait as long as it asks when busy (429/503), then try once more.</summary>
    static async Task<JsonElement?> RequestAsync(string pathAndQuery)
    {
        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage res;
            try { res = await Http.GetAsync(Host + pathAndQuery); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                throw new LyricsUnavailableException("Couldn't reach lrclib.net, the lyrics library. Check your internet connection, then try again.");
            }
            using (res)
            {
                int code = (int)res.StatusCode;
                if (code is 429 or 503)
                {
                    var ra = res.Headers.RetryAfter;
                    var wait = ra?.Delta ?? (ra?.Date is { } d ? d - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(2));
                    if (wait < TimeSpan.Zero) wait = TimeSpan.FromSeconds(1);
                    if (attempt == 0 && wait <= TimeSpan.FromSeconds(15))
                    {
                        await Task.Delay(wait + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 100 + (int)(wait.TotalMilliseconds * 0.3) + 1)));
                        continue;
                    }
                    throw new LyricsUnavailableException("The lyrics library is busy right now. Try again in a minute.");
                }
                if (res.StatusCode == HttpStatusCode.NotFound || code == 400) return null;
                if (!res.IsSuccessStatusCode) throw new LyricsUnavailableException($"The lyrics library had a problem (error {code}). Try again later.");
                if (res.Content.Headers.ContentType?.MediaType != "application/json") return null; // errors can come back as plain text
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                return doc.RootElement.Clone();
            }
        }
    }

    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static bool True(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static double Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    static string Norm(string s) => new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>
    /// Chooses the best version. Timings only fit the same recording, so versions within 4 s of our song's length come
    /// first; among those, word timing beats line timing beats plain text. If only other versions have lyrics, their
    /// text is shown without timing.
    /// </summary>
    /// <summary>0 word timing, 1 line timing, 2 text only, 3 instrumental, 4 nothing.</summary>
    static int Quality(JsonElement r) =>
        True(r, "hasWordSync") ? 0 : !string.IsNullOrWhiteSpace(Str(r, "syncedLyrics")) ? 1 :
        !string.IsNullOrWhiteSpace(Str(r, "plainLyrics")) ? 2 : True(r, "instrumental") ? 3 : 4;

    static LyricsResult? Pick(List<JsonElement> all, int dur, string title)
    {
        if (all.Count == 0) return null;
        double Diff(JsonElement r) => dur <= 0 || Num(r, "duration") <= 0 ? 0 : Math.Abs(Num(r, "duration") - dur);
        string want = Norm(title);
        int NameMiss(JsonElement r) => Norm(Str(r, "trackName") ?? "") == want ? 0 : 1; // "Song (Instrumental)" also matches the search

        var near = all.Where(r => Diff(r) <= 4 && Quality(r) < 4).OrderBy(NameMiss).ThenBy(Quality).ThenBy(Diff).ToList();
        if (near.Count > 0)
        {
            var best = near[0];
            if (Quality(best) == 3) return new LyricsResult(LyricsKind.Instrumental, new());
            return Build(best, timed: true);
        }
        var other = all.Where(r => Quality(r) <= 2).OrderBy(NameMiss).ThenBy(Diff).FirstOrDefault();
        if (other.ValueKind == JsonValueKind.Object)
            return Build(other, timed: false) is { } r
                ? r with { Note = "The timed lyrics are for a different version of this song, so they're shown without timing." }
                : null;
        if (all.Any(r => Quality(r) == 3)) return new LyricsResult(LyricsKind.Instrumental, new());
        return null;
    }

    static LyricsResult? Build(JsonElement r, bool timed)
    {
        if (timed && True(r, "hasWordSync") && Str(r, "lyricsfile") is { } yaml && ParseLyricsfile(yaml) is { Count: > 0 } words)
            return new LyricsResult(LyricsKind.WordSynced, words);
        if (Str(r, "syncedLyrics") is { } lrc && ParseLrc(lrc) is { Count: > 0 } lines)
            return timed ? new LyricsResult(LyricsKind.Synced, lines)
                         : new LyricsResult(LyricsKind.Plain, lines.Where(l => l.Text.Length > 0).Select(l => new LyricLine(-1, l.Text, Extra: l.Extra)).ToList());
        if (Str(r, "plainLyrics") is { } plain && plain.Trim().Length > 0)
            return new LyricsResult(LyricsKind.Plain, plain.Replace("\r", "").Split('\n').Select(l => new LyricLine(-1, l.Trim())).ToList());
        return null;
    }

    // ---- formats ----

    /// <summary>LRC: "[mm:ss.xx]text" lines. Handles several stamps on one line, [mm:ss:xx], [offset:ms], and strips
    /// word stamps ("&lt;mm:ss.xx&gt;"). Lines sung at the same moment become one line plus an extra (a translation, usually).</summary>
    internal static List<LyricLine> ParseLrc(string lrc)
    {
        int offset = 0;
        var om = Regex.Match(lrc, @"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase);
        if (om.Success) offset = int.Parse(om.Groups[1].Value, CultureInfo.InvariantCulture); // positive: lyrics come sooner
        var raw = new List<(int Ms, string Text)>();
        foreach (var line in lrc.Replace("\r", "").Split('\n'))
        {
            var stamps = Regex.Matches(line, @"\[(\d+):(\d{1,2})(?:[.:](\d{1,3}))?\]");
            if (stamps.Count == 0) continue;
            var text = Regex.Replace(line, @"\[[^\]]*\]", "");
            text = Regex.Replace(text, @"<\d+:\d+(?:[.:]\d+)?>", "").Trim();
            foreach (Match m in stamps)
            {
                int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                string f = m.Groups[3].Value;
                int frac = f.Length switch { 0 => 0, 1 => int.Parse(f) * 100, 2 => int.Parse(f) * 10, _ => int.Parse(f) };
                raw.Add((Math.Max(0, (min * 60 + sec) * 1000 + frac - offset), text));
            }
        }
        var list = new List<LyricLine>();
        foreach (var g in raw.OrderBy(l => l.Ms).GroupBy(l => l.Ms))
        {
            var texts = g.Select(x => x.Text).Where(x => x.Length > 0).ToList();
            if (texts.Count == 0) list.Add(new LyricLine(g.Key, ""));
            else list.Add(new LyricLine(g.Key, texts[0], Extra: texts.Count > 1 ? string.Join("\n", texts.Skip(1)) : null));
        }
        return list;
    }

    /// <summary>
    /// LRCLIB's "Lyricsfile" (YAML): lines with start_ms/end_ms and, for word-synced songs, words with their own times.
    /// The format isn't documented, so anything unexpected returns null and the plain LRC timing is used instead.
    /// </summary>
    internal static List<LyricLine>? ParseLyricsfile(string yaml)
    {
        try
        {
            if (!SafeYaml(yaml)) return null;
            var ys = new YamlStream();
            ys.Load(new StringReader(yaml));
            if (ys.Documents.Count == 0 || ys.Documents[0].RootNode is not YamlMappingNode root) return null;
            if (Child(root, "lines") is not YamlSequenceNode seq) return null;
            var lines = new List<LyricLine>();
            foreach (var node in seq)
            {
                if (node is not YamlMappingNode m) continue;
                int start = Int(m, "start_ms"), end = Int(m, "end_ms");
                string text = Scalar(m, "text") ?? "";
                var words = new List<(int S, int E, string T)>();
                if (Child(m, "words") is YamlSequenceNode ws)
                    foreach (var wn in ws)
                        if (wn is YamlMappingNode wm && Scalar(wm, "text") is { Length: > 0 } wt && Int(wm, "start_ms") is >= 0 and var s)
                            words.Add((s, Int(wm, "end_ms"), wt));
                words.Sort((a, b) => a.S.CompareTo(b.S));
                if (start < 0) start = words.Count > 0 ? words[0].S : -1;
                if (start < 0) continue;
                if (end < 0 && words.Count > 0) end = words.Max(w => Math.Max(w.S, w.E));
                List<LyricWord>? timed = null;
                if (words.Count > 0)
                {
                    // a word without an end lasts until the next word (or the end of the line)
                    timed = new List<LyricWord>(words.Count);
                    for (int i = 0; i < words.Count; i++)
                    {
                        var (s, e, wt) = words[i];
                        if (e <= s) e = i + 1 < words.Count && words[i + 1].S > s ? words[i + 1].S : end > s ? end : s + 300;
                        timed.Add(new LyricWord(s, e, wt));
                    }
                    text = string.Concat(timed.Select(w => w.Text)); // what lights up is exactly what's shown
                }
                lines.Add(new LyricLine(start, text.Trim().Length == 0 ? "" : text.TrimEnd(), end, timed));
            }
            lines.Sort((a, b) => a.Ms.CompareTo(b.Ms));
            return lines.Count > 0 && lines.Any(l => l.Words != null) ? lines : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Anyone can add lyrics to LRCLIB. A file that refers back to itself, or is nested thousands deep, makes the YAML library
    /// run out of stack, and nothing can catch that: Nocturne would close (GHSA-r5w3-c3gf-w53h). Real lyrics need neither.
    /// </summary>
    static bool SafeYaml(string yaml)
    {
        var p = new YamlDotNet.Core.Parser(new StringReader(yaml)); // reads piece by piece and builds nothing
        for (int depth = 0; p.MoveNext();)
            if (p.Current is YamlDotNet.Core.Events.AnchorAlias || (depth += p.Current!.NestingIncrease) > 20) return false;
        return true;
    }

    static YamlNode? Child(YamlMappingNode m, string key) => m.Children.TryGetValue(new YamlScalarNode(key), out var v) ? v : null;
    static string? Scalar(YamlMappingNode m, string key) => Child(m, key) is YamlScalarNode s ? s.Value : null;
    static int Int(YamlMappingNode m, string key)
    {
        var s = Scalar(m, key);
        if (s == null) return -1;
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) return i;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? (int)d : -1;
    }

    /// <summary>
    /// The names to look the song up by, best first. Videos and uploads (YouTube, SoundCloud) often say
    /// "Artist - Title"; catalog songs (YouTube Music, Spotify) have real artist fields, and their " - " is part of
    /// the title ("Song - Remastered 2011", "初恋の人 - Hatsukoino Hito"), so the part before it is the second try.
    /// </summary>
    internal static List<(string Artist, string Title)> Names(Track t)
    {
        var (artist, title) = Clean(t);
        var list = new List<(string, string)>();
        void Add(string a, string ti) { a = a.Trim(); ti = ti.Trim(); if (a.Length > 0 && ti.Length > 0 && !list.Contains((a, ti))) list.Add((a, ti)); }
        int dash = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dash <= 0) { Add(artist, title); return list; }
        string left = title[..dash], right = title[(dash + 3)..];
        string nl = Norm(left), na = Norm(artist);
        // imported videos carry the channel as the artist: "The Weeknd - Blinding Lights" by TheWeekndVEVO
        bool leftIsArtist = nl.Length > 0 && na.Length > 0 && (na.Contains(nl) || nl.Contains(na));
        if (leftIsArtist || t.Source == "SoundCloud") { Add(left, right); Add(artist, title); }
        else { Add(artist, title); Add(artist, left); Add(left, right); }
        return list;
    }

    /// <summary>Strips "(Official Video)", "[Lyrics]", "【MV】", "feat." etc. and " - Topic"/"VEVO" channel names, and
    /// splits 'Artist「Title」' video names.</summary>
    internal static (string Artist, string Title) Clean(Track t)
    {
        string title = Regex.Replace(t.Title, @"\s*[\(\[][^\)\]]*(official|video|audio|lyric|visuali[sz]er|mv|hd|4k|remaster)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
        title = Regex.Replace(title, @"\s*【[^】]*】\s*", " ").Trim();
        title = Regex.Replace(title, @"\s*[\(\[]?\s*(feat\.|ft\.|featuring)\s.*$", "", RegexOptions.IgnoreCase).Trim();
        string artist = t.Artist.Split(',')[0].Trim();
        artist = Regex.Replace(artist, @"\s*-\s*Topic$|VEVO$", "", RegexOptions.IgnoreCase).Trim();
        if (t.Source != "Spotify")
        {
            var q = Regex.Match(title, @"^(.*?)\s*[「『](.+?)[」』]");
            if (q.Success)
            {
                if (q.Groups[1].Value.Trim().Length > 0) artist = q.Groups[1].Value.Trim();
                title = q.Groups[2].Value.Trim();
            }
        }
        return (artist, title);
    }
}
