using System.Text.RegularExpressions;
using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GlassPlayer;

public record Track(string Id, string Title, string Artist, string? Art, string? Preview, string Source, string? OpenUri, int DurationMs = 0)
{
    public string DurationText => DurationMs > 0 ? $"{DurationMs / 60000}:{DurationMs / 1000 % 60:00}" : "";
    /// <summary>A small version of the cover, for list rows.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Thumb => ArtUrls.Small(Art);
    /// <summary>What screen readers say for a row (also for rows scrolled out of view).</summary>
    public override string ToString() => $"{Title} — {Artist}";
}

/// <summary>A playlist (or "Liked songs" etc.) from one of the connected services.</summary>
public record PlaylistRef(string Name, string Source, string Key, string? Art, string Subtitle)
{
    [System.Text.Json.Serialization.JsonIgnore] public string? Thumb => ArtUrls.Small(Art);
    public override string ToString() => $"{Name} — {Subtitle}";
}

public interface IProvider
{
    string Name { get; }
    bool Enabled { get; }
    Task<List<Track>> SearchAsync(string query);
    /// <summary>Returns a URL the built-in player can stream from the service's servers, or null if the track plays elsewhere.</summary>
    Task<string?> ResolveAsync(Track t);
}

static class Config
{
    static readonly Dictionary<string, string> file = Load();
    static Dictionary<string, string> Load()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "config.json"))) ?? new(); }
        catch { return new(); }
    }
    public static string? Get(string key)
    {
        var env = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(env)) return env;
        return file.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
    }
}

/// <summary>Older versions downloaded songs here. Nocturne now streams, so this only clears what is left over.</summary>
static class Cache
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "cache");

    public static void Cleanup()
    {
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); }
        catch { }
    }
}

/// <summary>YouTube sign-in cookies, kept encrypted for this Windows user. Written to a temp file only for the moment yt-dlp needs them.</summary>
static class YtCookies
{
    static readonly string Store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassPlayer", "yt-cookies.bin");
    public static bool Exists => File.Exists(Store);

    public static void Save(string netscape)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
        File.WriteAllBytes(Store, ProtectedData.Protect(Encoding.UTF8.GetBytes(netscape), null, DataProtectionScope.CurrentUser));
    }

    public static void Clear() { try { File.Delete(Store); } catch { } }

    public static string? WriteTemp()
    {
        if (!Exists) return null;
        var text = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Store), null, DataProtectionScope.CurrentUser));
        var p = Path.Combine(Path.GetTempPath(), "gp-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(p, text);
        return p;
    }
}

/// <summary>
/// yt-dlp helper: downloaded once into %LocalAppData%\GlassPlayer\tools and refreshed every few days. Only used to find stream links, never to save songs.
/// Uses the unpacked ("onedir") build: it starts about twice as fast as the single-file exe, which unpacks itself on every run.
/// </summary>
static class Dlp
{
    static readonly HttpClient Http = new();
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "tools");
    static readonly string Dir = Path.Combine(Root, "ytdlp-dir");
    static readonly string Stamp = Path.Combine(Root, "ytdlp-updated");
    static string Exe = Path.Combine(Dir, "yt-dlp.exe");
    static Task? ensure;

    /// <summary>Safe to call many times; the first call does the work (started at app launch so the first song isn't kept waiting).</summary>
    public static Task EnsureAsync() => ensure ??= EnsureCoreAsync();

    static async Task EnsureCoreAsync()
    {
        try
        {
            var found = Directory.Exists(Dir) ? Directory.GetFiles(Dir, "yt-dlp.exe", SearchOption.AllDirectories).FirstOrDefault() : null;
            if (found == null)
            {
                Directory.CreateDirectory(Root);
                var zip = Path.Combine(Root, "yt-dlp_win.zip");
                var tmp = Dir + ".tmp";
                await File.WriteAllBytesAsync(zip, await Http.GetByteArrayAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_win.zip"));
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                System.IO.Compression.ZipFile.ExtractToDirectory(zip, tmp);
                File.Delete(zip);
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
                Directory.Move(tmp, Dir);
                found = Directory.GetFiles(Dir, "yt-dlp.exe", SearchOption.AllDirectories).First();
                File.WriteAllText(Stamp, "");
                try { File.Delete(Path.Combine(Root, "yt-dlp.exe")); } catch { } // old single-file build
            }
            Exe = found;
            if (!File.Exists(Stamp) || (DateTime.UtcNow - File.GetLastWriteTimeUtc(Stamp)).TotalDays > 5)
            {
                File.WriteAllText(Stamp, "");
                _ = Task.Run(async () => { try { await RunAsync("-U"); } catch { } }); // update in the background, never block playback
            }
        }
        catch { ensure = null; throw; } // let the next call retry (e.g. no internet at launch)
    }

    public static async Task<string> RunAsync(string args, bool allowPartial = false)
    {
        var psi = new ProcessStartInfo(Exe, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi)!;
        var err = proc.StandardError.ReadToEndAsync();
        var output = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 && !(allowPartial && output.Length > 0))
        {
            var line = ((await err).Split('\n').LastOrDefault(l => l.Contains("ERROR")) ?? "").Trim();
            throw new Exception(line.Length > 400 ? line[..400] : line.Length > 0 ? line : "ERROR: yt-dlp gave no reason."); // see Trouble.cs
        }
        return output;
    }

    /// <summary>Like <see cref="RunAsync"/>, but hands over each output line as soon as yt-dlp prints it (to show results while it works).</summary>
    public static async Task RunLinesAsync(string args, Action<string> onLine, bool allowPartial = false)
    {
        var psi = new ProcessStartInfo(Exe, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONUNBUFFERED"] = "1"; // yt-dlp is Python: without this its lines arrive in one burst at the end
        using var proc = Process.Start(psi)!;
        var err = proc.StandardError.ReadToEndAsync();
        int lines = 0;
        string? line;
        while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
            if (line.Length > 0) { lines++; onLine(line); }
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0 && !(allowPartial && lines > 0))
        {
            var e = ((await err).Split('\n').LastOrDefault(l => l.Contains("ERROR")) ?? "").Trim();
            throw new Exception(e.Length > 400 ? e[..400] : e.Length > 0 ? e : "Couldn't load this list.");
        }
    }

    public static async Task RunWithCookiesLinesAsync(string args, Action<string> onLine, bool allowPartial = false)
    {
        await EnsureAsync();
        var tmp = YtCookies.WriteTemp() ?? throw new Exception("Sign in to YouTube Music in Settings first.");
        try { await RunLinesAsync($"--cookies \"{tmp}\" {args}", onLine, allowPartial); }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static async Task<string> RunWithCookiesAsync(string args, bool allowPartial = false)
    {
        await EnsureAsync();
        var tmp = YtCookies.WriteTemp() ?? throw new Exception("Sign in to YouTube Music in Settings first.");
        try { return await RunAsync($"--cookies \"{tmp}\" {args}", allowPartial); }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Asks the service for a direct audio stream link (nothing is saved to disk).</summary>
    public static async Task<string> StreamUrlAsync(string url)
    {
        await EnsureAsync();
        var o = await RunAsync($"-g -f \"bestaudio[ext=m4a]/bestaudio/best\" --no-playlist --no-warnings --socket-timeout 12 \"{url}\"");
        return o.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? throw new PlayProblem(TroubleKind.Song, "it can't be streamed");
    }
}

/// <summary>SoundCloud without any API key: reads the public web client id, like the website itself does.</summary>
class SoundCloud : IProvider
{
    static readonly HttpClient Http = Make();
    static HttpClient Make()
    {
        var h = new HttpClient();
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        return h;
    }

    string? clientId;
    public string Name => "SoundCloud";
    public bool Enabled => true;

    async Task<string> ClientIdAsync(bool refresh = false)
    {
        if (clientId != null && !refresh) return clientId;
        var html = await Http.GetStringAsync("https://soundcloud.com");
        var scripts = Regex.Matches(html, "<script[^>]+src=\"(https://[^\"]+\\.js)\"").Select(m => m.Groups[1].Value).Reverse().ToList();
        foreach (var url in scripts)
        {
            try
            {
                var js = await Http.GetStringAsync(url);
                var m = Regex.Match(js, "client_id\\s*[:=]\\s*\"([A-Za-z0-9]{32})\"");
                if (m.Success) return clientId = m.Groups[1].Value;
            }
            catch { }
        }
        throw new Exception("Couldn't reach SoundCloud.");
    }

    /// <summary>GET on the SoundCloud web API, retrying once with a fresh client id.</summary>
    async Task<JsonDocument> ApiAsync(string pathOrUrl)
    {
        for (int attempt = 0; ; attempt++)
        {
            var cid = await ClientIdAsync(attempt > 0);
            var baseUrl = pathOrUrl.StartsWith("http") ? pathOrUrl : "https://api-v2.soundcloud.com" + pathOrUrl;
            var res = await Http.GetAsync(baseUrl + (baseUrl.Contains('?') ? "&" : "?") + "client_id=" + cid);
            if (attempt == 0 && res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) continue;
            res.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        }
    }

    public async Task<List<Track>> SearchAsync(string q)
    {
        List<Track> list = new();
        bool understood = false;
        try
        {
            using var doc = await ApiAsync($"/search/tracks?q={Uri.EscapeDataString(q)}&limit=30");
            var found = doc.RootElement.GetProperty("collection");
            understood = found.GetArrayLength() == 0;
            foreach (var t in found.EnumerateArray())
            {
                if (ParseTrack(t) is { } tr) list.Add(tr);
                else if (!OnlyThere(t)) continue;
                understood = true;
            }
        }
        catch { }
        if (!understood) list = await DlpSearchAsync(q); // fallback if the web API changes
        return list;
    }

    /// <summary>
    /// True for a song that only plays on SoundCloud itself: copy-protected (many songs from the big labels), or just a
    /// preview without its subscription. SoundCloud says so in every list, so these are left out instead of failing later.
    /// </summary>
    static bool OnlyThere(JsonElement t)
    {
        try
        {
            if (t.TryGetProperty("policy", out var pol) && pol.GetString() == "SNIP") return true;
            return t.TryGetProperty("media", out var media) && media.TryGetProperty("transcodings", out var tr) && tr.GetArrayLength() > 0
                && tr.EnumerateArray().All(x => x.GetProperty("format").GetProperty("protocol").GetString()?.Contains("encrypted") == true);
        }
        catch { return false; }
    }

    // how many such songs each of your lists had, by list id
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> onlyThere = new();
    public int OnlyThereIn(string list) => onlyThere.GetValueOrDefault(list);

    static Track? ParseTrack(JsonElement t)
    {
        try
        {
            if (!t.TryGetProperty("title", out _) || OnlyThere(t)) return null;
            if (t.TryGetProperty("policy", out var pol) && pol.GetString() == "BLOCK") return null; // not in this country
            string? stream = null;
            if (t.TryGetProperty("media", out var media) && media.TryGetProperty("transcodings", out var tr))
            {
                string? hls = null;
                foreach (var x in tr.EnumerateArray())
                {
                    var proto = x.GetProperty("format").GetProperty("protocol").GetString();
                    if (proto == "progressive") stream ??= x.GetProperty("url").GetString();
                    else if (proto == "hls") hls ??= x.GetProperty("url").GetString();
                }
                stream ??= hls; // newer uploads are often HLS only; VLC streams both
            }
            string auth = t.TryGetProperty("track_authorization", out var ta) ? ta.GetString() ?? "" : "";
            string? art = t.TryGetProperty("artwork_url", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            if (art == null && t.GetProperty("user").TryGetProperty("avatar_url", out var av) && av.ValueKind == JsonValueKind.String) art = av.GetString();
            art = art?.Replace("-large", "-t500x500");
            string? page = t.TryGetProperty("permalink_url", out var pu) ? pu.GetString() : null;
            return new Track(t.GetProperty("id").GetRawText(), t.GetProperty("title").GetString() ?? "",
                t.GetProperty("user").GetProperty("username").GetString() ?? "", art,
                stream != null ? stream + "|" + auth : "", "SoundCloud", page,
                t.TryGetProperty("duration", out var du) && du.TryGetInt32(out var dms) ? dms : 0);
        }
        catch { return null; }
    }

    async Task<List<Track>> DlpSearchAsync(string q)
    {
        await Dlp.EnsureAsync();
        var output = await Dlp.RunAsync($"-j --no-warnings \"scsearch10:{q.Replace("\"", "")}\"");
        var list = new List<Track>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                string? S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                list.Add(new Track(e.GetProperty("id").ToString(), S("title") ?? "", S("uploader") ?? "", S("thumbnail"), "", Name, S("webpage_url"),
                    e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? (int)(du.GetDouble() * 1000) : 0));
            }
            catch { }
        }
        return list;
    }

    // Returns a short-lived stream link straight from SoundCloud's servers.
    public async Task<string?> ResolveAsync(Track t)
    {
        if (!string.IsNullOrEmpty(t.Preview) && t.Preview.Contains('|'))
        {
            try
            {
                var parts = t.Preview.Split('|');
                using var doc = await ApiAsync($"{parts[0]}?track_authorization={parts[1]}");
                return doc.RootElement.GetProperty("url").GetString();
            }
            catch { }
        }
        if (t.OpenUri != null) return await Dlp.StreamUrlAsync(t.OpenUri);
        return null;
    }

    // ---- library (public profile, no sign-in) ----
    /// <summary>
    /// The user id for a profile. Accepts a link (soundcloud.com/name), the name in a link, or the display name;
    /// a display name is only used when exactly one profile has that name, so it never shows a stranger's likes.
    /// </summary>
    public async Task<string> UserIdAsync(string profile)
    {
        var p = profile.Trim();
        if (p.Contains("soundcloud.com") || Regex.IsMatch(p, @"^[A-Za-z0-9_-]+$"))
        {
            var url = p.StartsWith("http") ? p : p.Contains("soundcloud.com") ? "https://" + p.TrimStart('/') : "https://soundcloud.com/" + p.Trim('/');
            try
            {
                using var doc = await ApiAsync($"/resolve?url={Uri.EscapeDataString(url)}");
                return doc.RootElement.GetProperty("id").GetRawText();
            }
            catch (HttpRequestException) { } // not a valid link: try it as a name
        }
        using var found = await ApiAsync($"/search/users?q={Uri.EscapeDataString(p)}&limit=20");
        var exact = found.RootElement.GetProperty("collection").EnumerateArray()
            .Where(u => string.Equals(u.GetProperty("username").GetString(), p, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(u.GetProperty("permalink").GetString(), p, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1) return exact[0].GetProperty("id").GetRawText();
        throw new Exception(exact.Count == 0
            ? $"No SoundCloud profile is called \"{p}\". In Settings, paste your profile link (soundcloud.com/...)."
            : $"Several SoundCloud profiles are called \"{p}\". In Settings, paste your profile link (soundcloud.com/...).");
    }

    public async Task<List<Track>> LikesAsync(string userId, Action<List<Track>>? partial = null)
    {
        var list = new List<Track>();
        int there = 0;
        string? next = $"/users/{userId}/track_likes?limit=100";
        for (int page = 0; next != null && list.Count < 400 && page < 10; page++)
        {
            using var doc = await ApiAsync(next);
            foreach (var c in doc.RootElement.GetProperty("collection").EnumerateArray())
            {
                if (!c.TryGetProperty("track", out var t)) continue;
                if (ParseTrack(t) is { } tr) list.Add(tr);
                else if (OnlyThere(t)) there++;
            }
            next = doc.RootElement.TryGetProperty("next_href", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (next != null) partial?.Invoke(list.ToList()); // show each page as it arrives
        }
        onlyThere["likes:" + userId] = there;
        return list;
    }

    public async Task<List<PlaylistRef>> PlaylistsAsync(string userId)
    {
        var list = new List<PlaylistRef>();
        using var doc = await ApiAsync($"/users/{userId}/playlists?limit=50");
        foreach (var p in doc.RootElement.GetProperty("collection").EnumerateArray())
        {
            try
            {
                string? art = p.TryGetProperty("artwork_url", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()!.Replace("-large", "-t500x500") : null;
                int count = p.TryGetProperty("track_count", out var tc) && tc.TryGetInt32(out var c) ? c : 0;
                list.Add(new PlaylistRef(p.GetProperty("title").GetString() ?? "Playlist", "SoundCloud", p.GetProperty("id").GetRawText(), art, $"Playlist · {count} songs"));
            }
            catch { }
        }
        return list;
    }

    /// <summary>SoundCloud's "station" for a track (its radio of similar tracks), or its related tracks if there is no station.</summary>
    public async Task<(List<Track> Tracks, string? More)> StationAsync(string trackId)
    {
        try
        {
            using var st = await ApiAsync($"/stations/soundcloud:track-stations:{trackId}/tracks?limit=50");
            var page = ParsePage(st);
            if (page.Tracks.Count > 0) return page;
        }
        catch { }
        using var rel = await ApiAsync($"/tracks/{trackId}/related?limit=50");
        return ParsePage(rel);
    }

    /// <summary>The next page of a station or related list.</summary>
    public async Task<(List<Track> Tracks, string? More)> NextPageAsync(string nextHref)
    {
        using var d = await ApiAsync(nextHref);
        return ParsePage(d);
    }

    static (List<Track> Tracks, string? More) ParsePage(JsonDocument d)
    {
        var list = new List<Track>();
        foreach (var c in d.RootElement.GetProperty("collection").EnumerateArray())
            if (ParseTrack(c.TryGetProperty("track", out var t) ? t : c) is { } tr) list.Add(tr);
        string? more = d.RootElement.TryGetProperty("next_href", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        return (list, more);
    }

    public async Task<List<Track>> PlaylistTracksAsync(string id, Action<List<Track>>? partial = null)
    {
        using var doc = await ApiAsync($"/playlists/{id}");
        var order = new List<string>();
        var missing = new List<string>(); // SoundCloud sends only the first few songs in full
        var full = new Dictionary<string, Track>();
        int there = 0;
        foreach (var t in doc.RootElement.GetProperty("tracks").EnumerateArray())
        {
            var tid = t.GetProperty("id").GetRawText();
            order.Add(tid);
            if (!t.TryGetProperty("title", out _)) missing.Add(tid);
            else if (ParseTrack(t) is { } tr) full[tid] = tr;
            else if (OnlyThere(t)) there++;
        }
        if (missing.Count > 0) partial?.Invoke(order.TakeWhile(x => x != missing[0]).Where(full.ContainsKey).Select(x => full[x]).ToList()); // the first songs, while the rest load
        var chunks = Enumerable.Range(0, (missing.Count + 49) / 50).Select(i => missing.Skip(i * 50).Take(50)).ToList();
        var fetched = await Task.WhenAll(chunks.Select(async c => // all chunks at once instead of one by one
        {
            using var d = await ApiAsync("/tracks?ids=" + string.Join(",", c));
            return d.RootElement.EnumerateArray().Select(t => (Id: t.GetProperty("id").GetRawText(), T: ParseTrack(t), There: OnlyThere(t))).ToList();
        }));
        foreach (var (tid, tr, only) in fetched.SelectMany(x => x))
        {
            if (tr != null) full[tid] = tr;
            else if (only) there++;
        }
        onlyThere[id] = there;
        return order.Where(full.ContainsKey).Select(x => full[x]).ToList();
    }
}

/// <summary>YouTube Music without any API key: public web search, yt-dlp to find the stream link.</summary>
class YouTubeMusic : IProvider
{
    static readonly HttpClient Http = new();
    public string Name => "YouTube Music";
    public bool Enabled => true;

    public async Task<List<Track>> SearchAsync(string q)
    {
        var list = new List<Track>();
        try { list = await InnerTubeSearchAsync(q); } catch { }
        if (list.Count == 0) list = await DlpSearchAsync(q);
        return list;
    }

    static object Ctx() => new { client = new { clientName = "WEB_REMIX", clientVersion = $"1.{DateTime.UtcNow.AddDays(-1):yyyyMMdd}.01.00", hl = "en", gl = "US" } };

    /// <summary>One call to YouTube Music's own web API (the same one its website uses; no key needed).</summary>
    static async Task<JsonDocument> PostAsync(string endpoint, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"https://music.youtube.com/youtubei/v1/{endpoint}?prettyPrint=false")
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0");
        req.Headers.Add("Origin", "https://music.youtube.com");
        req.Headers.Add("Referer", "https://music.youtube.com/");
        var res = await Http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    static async Task<List<Track>> InnerTubeSearchAsync(string q)
    {
        using var doc = await PostAsync("search", new { context = Ctx(), query = q, @params = "EgWKAQIIAWoMEA4QChADEAQQCRAF" }); // songs only
        var list = new List<Track>();
        Walk(doc.RootElement, list);
        return list;
    }

    /// <summary>
    /// YouTube Music's radio for a song (its "Up next" mix: about 50 similar songs, the song itself first),
    /// plus a token for the next page. Pass the token as <paramref name="more"/> to continue.
    /// </summary>
    public static async Task<(List<Track> Tracks, string? More)> RadioAsync(string videoId, string? more = null)
    {
        using var doc = await PostAsync("next", more == null
            ? new { context = Ctx(), videoId, playlistId = "RDAMVM" + videoId, isAudioOnly = true, enablePersistentPlaylistPanel = true, tunerSettingValue = "AUTOMIX_SETTING_NORMAL" }
            : (object)new { context = Ctx(), continuation = more, isAudioOnly = true, enablePersistentPlaylistPanel = true });
        var list = new List<Track>();
        string? next = null;
        WalkRadio(doc.RootElement, list, ref next);
        return (list, next);
    }

    static void WalkRadio(JsonElement e, List<Track> list, ref string? more)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("playlistPanelVideoRenderer", out var r)) { if (ParsePanel(r) is { } t) list.Add(t); return; }
            if (more == null && e.TryGetProperty("nextRadioContinuationData", out var c) && c.TryGetProperty("continuation", out var tok)) more = tok.GetString();
            foreach (var p in e.EnumerateObject())
                if (p.Name != "counterpart") WalkRadio(p.Value, list, ref more); // "counterpart" = the same song's music video: not a new song
        }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) WalkRadio(x, list, ref more);
    }

    static string Runs(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var p) && p.TryGetProperty("runs", out var runs)
            ? string.Concat(runs.EnumerateArray().Select(x => x.TryGetProperty("text", out var t) ? t.GetString() : "")) : "";

    static Track? ParsePanel(JsonElement r)
    {
        try
        {
            string? id = r.TryGetProperty("videoId", out var v) ? v.GetString() : null;
            if (id == null) return null;
            // the byline reads "Artist • Album • Year": the artist is everything before the first dot
            var artist = new StringBuilder();
            if (r.TryGetProperty("longBylineText", out var lb) && lb.TryGetProperty("runs", out var runs))
                foreach (var x in runs.EnumerateArray())
                {
                    var s = x.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                    if (s.Trim() == "•") break;
                    artist.Append(s);
                }
            string len = Runs(r, "lengthText");
            int ms = Regex.IsMatch(len, "^\\d+(:\\d{2}){1,2}$") ? len.Split(':').Select(int.Parse).Aggregate(0, (a, s) => a * 60 + s) * 1000 : 0;
            string? art = null;
            if (r.TryGetProperty("thumbnail", out var th))
            {
                var arr = th.TryGetProperty("thumbnails", out var a1) ? a1
                        : th.TryGetProperty("musicThumbnailRenderer", out var mt) ? mt.GetProperty("thumbnail").GetProperty("thumbnails") : default;
                if (arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    art = Regex.Replace(arr[arr.GetArrayLength() - 1].GetProperty("url").GetString() ?? "", "=w\\d+-h\\d+", "=w512-h512");
            }
            return new Track(id, Runs(r, "title"), artist.ToString().Trim(), art, null, "YouTube Music", null, ms);
        }
        catch { return null; }
    }

    static void Walk(JsonElement e, List<Track> list)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            if (e.TryGetProperty("musicResponsiveListItemRenderer", out var r))
            {
                var t = ParseItem(r);
                if (t != null) list.Add(t);
                return;
            }
            foreach (var p in e.EnumerateObject()) Walk(p.Value, list);
        }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var x in e.EnumerateArray()) Walk(x, list);
    }

    static Track? ParseItem(JsonElement r)
    {
        try
        {
            string? id = r.TryGetProperty("playlistItemData", out var pd) ? pd.GetProperty("videoId").GetString() : null;
            if (id == null) return null;
            var cols = r.GetProperty("flexColumns");
            var title = cols[0].GetProperty("musicResponsiveListItemFlexColumnRenderer").GetProperty("text").GetProperty("runs")[0].GetProperty("text").GetString() ?? "";
            var texts = cols[1].GetProperty("musicResponsiveListItemFlexColumnRenderer").GetProperty("text").GetProperty("runs").EnumerateArray()
                .Select(x => x.GetProperty("text").GetString() ?? "").Where(s => s.Trim() != "•" && s != "Song" && s != "Video").ToList();
            string? art = null;
            if (r.TryGetProperty("thumbnail", out var th))
            {
                var arr = th.GetProperty("musicThumbnailRenderer").GetProperty("thumbnail").GetProperty("thumbnails");
                art = arr[arr.GetArrayLength() - 1].GetProperty("url").GetString();
                if (art != null) art = Regex.Replace(art, "=w\\d+-h\\d+", "=w512-h512");
            }
            static bool IsDur(string s) => Regex.IsMatch(s.Trim(), "^\\d+(:\\d{2}){1,2}$");
            var dur = texts.LastOrDefault(IsDur);
            int ms = dur == null ? 0 : dur.Trim().Split(':').Select(int.Parse).Aggregate(0, (acc, s) => acc * 60 + s) * 1000;
            var artist = texts.FirstOrDefault(s => !IsDur(s)) ?? "";
            return new Track(id, title, artist, art, null, "YouTube Music", null, ms);
        }
        catch { return null; }
    }

    static async Task<List<Track>> DlpSearchAsync(string q)
    {
        await Dlp.EnsureAsync();
        var output = await Dlp.RunAsync($"--flat-playlist -j --no-warnings \"ytsearch12:{q.Replace("\"", "")}\"");
        return Importer.Parse(output, false);
    }

    public async Task<string?> ResolveAsync(Track t) => await Dlp.StreamUrlAsync($"https://music.youtube.com/watch?v={t.Id}");
}

/// <summary>
/// Spotify Premium: signs in once with PKCE (no secret needed), then plays inside Nocturne (Web Playback SDK)
/// or, for lossless, through the Spotify desktop app via Spotify Connect.
/// </summary>
class Spotify : IProvider
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    const string Redirect = "http://127.0.0.1:5543/callback";
    const string Scopes = "streaming user-read-email user-read-private user-read-playback-state user-modify-playback-state " +
                          "playlist-read-private playlist-read-collaborative user-library-read user-top-read";
    static readonly string Store = TestMode.Background ? AppSettings.Beside("spotify-v4.bin") // a test run has its own, and never sees yours
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassPlayer", "spotify-v4.bin");

    string? id;
    /// <param name="clientId">The Client ID you saved. Starting with it never touches the sign-in: only changing it does.</param>
    public Spotify(string? clientId) => id = clientId;
    /// <summary>Which Spotify app to sign in through: everyone can make their own (Settings). A sign-in only works with its own app.</summary>
    public string? ClientId { get => id; set { if (value == id) return; if (HasSignIn) SignOut(); id = value; } }
    /// <summary>What to enter as "Redirect URI" in Spotify's developer dashboard.</summary>
    public const string RedirectUri = Redirect;
    /// <summary>The ID in what someone pasted, or null.</summary>
    public static string? ReadClientId(string text) => Regex.Match(text, @"(?<![0-9A-Za-z])[0-9a-fA-F]{32}(?![0-9A-Za-z])") is { Success: true } m ? m.Value.ToLowerInvariant() : null;
    string? access, refresh; DateTime expires;

    public string Name => "Spotify";
    public bool Enabled => id != null && !TestMode.Background;
    public static bool AutoLaunch = true;
    /// <summary>Play through the Spotify desktop app (supports lossless) instead of the built-in web player.</summary>
    public bool PreferApp;
    public WebPlayer? Web;   // built-in "Nocturne" Spotify device
    bool UseWeb;
    /// <summary>True while the current Spotify song plays inside Nocturne (volume changes are instant, no web call).</summary>
    public virtual bool UsingWebPlayer => UseWeb;
    /// <summary>Slider position (see <see cref="VolumeCurve"/>) to apply before the next song starts playing.</summary>
    public double TargetVolume = 0.8;
    public Task<string> GetTokenAsync() => TokenAsync();
    public virtual bool SignedIn => !TestMode.Background && HasSignIn;
    bool HasSignIn => refresh != null || File.Exists(Store);

    // ---- sign-in ----
    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    string? LoadRefresh()
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Store), null, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    readonly SemaphoreSlim tokenGate = new(1);

    /// <summary>A key that is valid now. Never opens the sign-in page, whatever goes wrong: only <see cref="ConnectAsync"/> does.</summary>
    async Task<string> TokenAsync()
    {
        // a background test run must never open the sign-in page or touch your Spotify playback
        if (TestMode.Background) throw new InvalidOperationException("Spotify is off while Nocturne runs as a background test.");
        if (access is { } a && DateTime.UtcNow < expires) return a;
        await tokenGate.WaitAsync(); // one at a time: Spotify hands out a new refresh token with each use, and the old one stops working
        try
        {
            if (access is { } b && DateTime.UtcNow < expires) return b;
            refresh ??= LoadRefresh();
            if (refresh == null) throw new PlayProblem(TroubleKind.Blocked, "Spotify isn't connected (see Settings)");
            return await ExchangeAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = id! });
        }
        finally { tokenGate.Release(); }
    }

    async Task<string> ExchangeAsync(Dictionary<string, string> form)
    {
        var res = await Http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form));
        var text = await res.Content.ReadAsStringAsync();
        if (res.StatusCode == HttpStatusCode.BadRequest && text.Contains("invalid_grant"))
        {
            // the only answer that means the sign-in itself is over (removed on Spotify's side, or too old). No internet, or
            // Spotify being down for a moment, must never sign you out.
            SignOut();
            throw new PlayProblem(TroubleKind.Blocked, "Spotify needs you to connect again (see Settings)");
        }
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(text);
        var r = doc.RootElement;
        var token = access = r.GetProperty("access_token").GetString()!;
        expires = DateTime.UtcNow.AddSeconds(r.GetProperty("expires_in").GetInt32() - 60);
        if (r.TryGetProperty("refresh_token", out var rt))
        {
            refresh = rt.GetString();
            Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
            File.WriteAllBytes(Store, ProtectedData.Protect(Encoding.UTF8.GetBytes(refresh!), null, DataProtectionScope.CurrentUser));
        }
        return token;
    }

    async Task LoginAsync()
    {
        var verifier = B64(RandomNumberGenerator.GetBytes(64));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64(RandomNumberGenerator.GetBytes(16));
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:5543/");
        listener.Start();
        Process.Start(new ProcessStartInfo("https://accounts.spotify.com/authorize" +
            $"?client_id={id}&response_type=code&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&scope={Uri.EscapeDataString(Scopes)}&code_challenge_method=S256&code_challenge={challenge}&state={state}") { UseShellExecute = true });
        var ctx = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMinutes(3));
        var q = ctx.Request.QueryString;
        var page = Encoding.UTF8.GetBytes("<body style='font-family:Segoe UI;background:#0a0a0c;color:#fff;text-align:center;padding-top:20vh'><h2>Spotify connected</h2><p>You can close this tab and return to Nocturne.</p>");
        ctx.Response.ContentType = "text/html";
        await ctx.Response.OutputStream.WriteAsync(page);
        ctx.Response.Close();
        if (q["state"] != state || q["code"] == null) throw new Exception("Spotify sign-in was cancelled.");
        await ExchangeAsync(new() { ["grant_type"] = "authorization_code", ["code"] = q["code"]!, ["redirect_uri"] = Redirect, ["client_id"] = id!, ["code_verifier"] = verifier });
    }

    // ---- API ----
    async Task<HttpResponseMessage> SendAsync(HttpMethod m, string url, object? body = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            var token = await TokenAsync();
            var req = new HttpRequestMessage(m, url.StartsWith("http") ? url : "https://api.spotify.com/v1" + url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (m != HttpMethod.Get)
                req.Content = body != null ? new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") : new StringContent("");
            var res = await Http.SendAsync(req);
            if (res.StatusCode != HttpStatusCode.Unauthorized || attempt > 0) return res;
            if (access == token) access = null; // it ran out before its time (the PC's clock was changed, say): get a new one, once
        }
    }

    public async Task<List<Track>> SearchAsync(string q)
    {
        if (!Enabled) throw new Exception("Spotify isn't set up yet. Settings shows how.");
        var res = await SendAsync(HttpMethod.Get, $"/search?type=track&limit=10&q={Uri.EscapeDataString(q)}");
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var list = new List<Track>();
        foreach (var t in doc.RootElement.GetProperty("tracks").GetProperty("items").EnumerateArray())
            if (ToTrack(t) is { } tr) list.Add(tr);
        return list;
    }

    static Track? ToTrack(JsonElement t)
    {
        try
        {
            if (t.ValueKind != JsonValueKind.Object || !t.TryGetProperty("uri", out var uri) || uri.GetString()?.StartsWith("spotify:track:") != true) return null;
            string? art = null;
            if (t.TryGetProperty("album", out var al) && al.TryGetProperty("images", out var images) && images.GetArrayLength() > 0)
                art = images[0].GetProperty("url").GetString();
            return new Track(t.GetProperty("id").GetString()!, t.GetProperty("name").GetString() ?? "",
                string.Join(", ", t.GetProperty("artists").EnumerateArray().Select(a => a.GetProperty("name").GetString())),
                art, null, "Spotify", uri.GetString(), t.TryGetProperty("duration_ms", out var dm) ? dm.GetInt32() : 0);
        }
        catch { return null; }
    }

    /// <summary>
    /// Loads a list of tracks. Reads the first page to learn the total, then fetches every other page at the same time.
    /// Items are either tracks or wrappers holding "track"/"item".
    /// </summary>
    async Task<List<Track>> PagedAsync(string first, int pageSize, int cap, string errorText, Action<List<Track>>? partial = null)
    {
        static List<Track> Items(JsonDocument doc)
        {
            var l = new List<Track>();
            foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                var t = it.TryGetProperty("track", out var tt) ? tt : it.TryGetProperty("item", out var ti) ? ti : it;
                if (ToTrack(t) is { } tr) l.Add(tr);
            }
            return l;
        }
        var res = await SendAsync(HttpMethod.Get, first);
        if (!res.IsSuccessStatusCode) throw new Exception(errorText);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var list = Items(doc);
        int total = doc.RootElement.TryGetProperty("total", out var tot) && tot.TryGetInt32(out var tn) ? Math.Min(tn, cap) : 0;
        if (total > list.Count) partial?.Invoke(list.ToList()); // the first page shows while the others load
        var offsets = new List<int>();
        for (int o = pageSize; o < total; o += pageSize) offsets.Add(o);
        using var gate = new SemaphoreSlim(6); // be polite to Spotify's rate limits
        var pages = await Task.WhenAll(offsets.Select(async o =>
        {
            await gate.WaitAsync();
            try
            {
                var r = await SendAsync(HttpMethod.Get, $"{first}&offset={o}");
                if (!r.IsSuccessStatusCode) return new List<Track>();
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                return Items(d);
            }
            finally { gate.Release(); }
        }));
        foreach (var p in pages) list.AddRange(p); // pages come back in offset order
        return list;
    }

    public Task<List<Track>> PlaylistAsync(string id, Action<List<Track>>? partial = null) =>
        PagedAsync($"/playlists/{id}/tracks?limit=100", 100, 1000, "Spotify wouldn't share that playlist with Nocturne. Playlists you own or follow usually work.", partial);
    public Task<List<Track>> LikedAsync(Action<List<Track>>? partial = null) => PagedAsync("/me/tracks?limit=50", 50, 1000, "Couldn't load your liked songs.", partial);
    /// <summary>Thrown when Spotify asks Nocturne to slow down (HTTP 429), so callers can stop and try again later.</summary>
    public sealed class RateLimitedException : Exception { public RateLimitedException() : base("Spotify asked Nocturne to slow down.") { } }

    /// <summary>Finds a song on Spotify by title and artist. Only returns a confident match (same artist, same title).</summary>
    public async Task<Track?> FindAsync(string title, string artist)
    {
        // Development-mode apps may ask for at most 10 search results (measured: 20 and 50 are refused).
        var res = await SendAsync(HttpMethod.Get, $"/search?type=track&limit=5&q={Uri.EscapeDataString($"{title} {artist}")}");
        if ((int)res.StatusCode == 429) throw new RateLimitedException();
        if (!res.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        foreach (var t in doc.RootElement.GetProperty("tracks").GetProperty("items").EnumerateArray())
            if (ToTrack(t) is { } tr && SongKey.SameArtist(tr.Artist, artist) && SongKey.SameTitle(tr.Title, title)) return tr;
        return null;
    }

    /// <summary>Songs by the same artist as a Spotify track, from a few of the artist's albums and singles.</summary>
    public async Task<List<Track>> SameArtistAsync(string trackId, int albums = 3)
    {
        var list = new List<Track>();
        var res = await SendAsync(HttpMethod.Get, $"/tracks/{trackId}");
        if (!res.IsSuccessStatusCode) return list;
        string artistId;
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
            artistId = doc.RootElement.GetProperty("artists")[0].GetProperty("id").GetString()!;
        res = await SendAsync(HttpMethod.Get, $"/artists/{artistId}/albums?include_groups=album,single&limit=20");
        if (!res.IsSuccessStatusCode) return list;
        var picks = new List<(string Id, string? Art)>();
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync()))
            foreach (var a in doc.RootElement.GetProperty("items").EnumerateArray())
                picks.Add((a.GetProperty("id").GetString()!,
                           a.TryGetProperty("images", out var im) && im.GetArrayLength() > 0 ? im[0].GetProperty("url").GetString() : null));
        foreach (var (id, art) in picks.OrderBy(_ => Random.Shared.Next()).Take(albums))
        {
            res = await SendAsync(HttpMethod.Get, $"/albums/{id}/tracks?limit=50");
            if (!res.IsSuccessStatusCode) res = await SendAsync(HttpMethod.Get, $"/albums/{id}/tracks"); // in case the limit is capped
            if (!res.IsSuccessStatusCode) continue;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            foreach (var t in doc.RootElement.GetProperty("items").EnumerateArray())
                if (ToTrack(t) is { } tr) list.Add(tr with { Art = tr.Art ?? art }); // album track lists leave out the cover
        }
        return list;
    }

    public Task<List<Track>> TopAsync() => PagedAsync("/me/top/tracks?limit=50&time_range=medium_term", 50, 50, "Couldn't load your top tracks.");

    public async Task<List<PlaylistRef>> MyPlaylistsAsync()
    {
        var list = new List<PlaylistRef>();
        string? next = "/me/playlists?limit=50";
        while (next != null && list.Count < 200)
        {
            var res = await SendAsync(HttpMethod.Get, next);
            if (!res.IsSuccessStatusCode) break;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            foreach (var p in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                try
                {
                    if (p.ValueKind != JsonValueKind.Object) continue;
                    string? img = p.TryGetProperty("images", out var im) && im.ValueKind == JsonValueKind.Array && im.GetArrayLength() > 0 ? im[0].GetProperty("url").GetString() : null;
                    string owner = p.TryGetProperty("owner", out var o) && o.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String ? dn.GetString()! : "";
                    list.Add(new PlaylistRef(p.GetProperty("name").GetString() ?? "Playlist", "Spotify", p.GetProperty("id").GetString()!, img, owner.Length > 0 ? $"Playlist · {owner}" : "Playlist"));
                }
                catch { }
            }
            next = doc.RootElement.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        return list;
    }

    public Task<string?> ResolveAsync(Track t) => Task.FromResult<string?>(null); // played remotely, see PlayAsync

    // ---- account ----
    public record Profile(string Name, string? Plan, string? Country, string? Image);

    /// <summary>Signs in, on Spotify's own page in your browser if there is no working sign-in yet. Only for when you asked for it.</summary>
    public async Task ConnectAsync()
    {
        if (SignedIn || TestMode.Background)
        {
            try { await TokenAsync(); return; }
            catch (PlayProblem) { } // the saved sign-in no longer works
        }
        await LoginAsync();
    }

    public void SignOut()
    {
        access = null; refresh = null;
        try { File.Delete(Store); } catch { }
    }

    public async Task<Profile?> ProfileAsync()
    {
        if (!SignedIn) return null;
        var res = await SendAsync(HttpMethod.Get, "/me");
        if (!res.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var e = doc.RootElement;
        string? Str(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        string? img = e.TryGetProperty("images", out var im) && im.ValueKind == JsonValueKind.Array && im.GetArrayLength() > 0 ? im[0].GetProperty("url").GetString() : null;
        return new Profile(Str("display_name") ?? Str("id") ?? "Spotify user", Str("product"), Str("country"), img);
    }

    // ---- playback (Spotify Connect) ----
    async Task<(string Id, string Name)> PickDeviceAsync()
    {
        bool launched = false;
        for (int attempt = 0; attempt < 9; attempt++)
        {
            var res = await SendAsync(HttpMethod.Get, "/me/player/devices");
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var devs = doc.RootElement.GetProperty("devices").EnumerateArray().ToList();
            bool IsPc(JsonElement d) => d.GetProperty("type").GetString() == "Computer" && !d.GetProperty("is_restricted").GetBoolean()
                                        && d.GetProperty("name").GetString() != "Nocturne";
            bool Active(JsonElement d) => d.GetProperty("is_active").GetBoolean();

            var pick = devs.FirstOrDefault(d => IsPc(d) && Active(d));
            if (pick.ValueKind == JsonValueKind.Undefined) pick = devs.FirstOrDefault(IsPc);

            // No Spotify on this PC yet: launch it and wait up to ~6s for it to appear before falling back to other devices.
            if (pick.ValueKind == JsonValueKind.Undefined && AutoLaunch && attempt < 6)
            {
                if (!launched) { launched = true; try { Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true }); } catch { } }
                await Task.Delay(1000);
                continue;
            }
            if (pick.ValueKind == JsonValueKind.Undefined) pick = devs.FirstOrDefault(Active);
            if (pick.ValueKind == JsonValueKind.Undefined && devs.Count > 0) pick = devs[0];
            if (pick.ValueKind != JsonValueKind.Undefined)
                return (pick.GetProperty("id").GetString()!, pick.GetProperty("name").GetString() ?? "Spotify");
            if (!AutoLaunch) break;
            await Task.Delay(1000);
        }
        throw new PlayProblem(TroubleKind.Blocked, "Spotify has nothing to play on (open the Spotify app on this PC)");
    }

    string? deviceId;

    /// <summary>Plays a song from <paramref name="startMs"/> and returns the name of the device it plays on.</summary>
    public virtual async Task<string> PlayAsync(string uri, long startMs = 0)
    {
        var song = new { uris = new[] { uri }, position_ms = startMs };
        // 1) Default: play inside Nocturne itself (Spotify Web Playback SDK). No Spotify app needed.
        if (Web != null && !PreferApp)
        {
            var dev = await Web.WaitReadyAsync(TimeSpan.FromSeconds(15));
            if (dev != null)
            {
                Web.ClearState();
                try { await Web.CallAsync(WebVolumeJs(TargetVolume)); } catch { } // set before playing: never start loud
                for (int i = 0; i < 3; i++)
                {
                    var r = await SendAsync(HttpMethod.Put, $"/me/player/play?device_id={dev}", song);
                    await CheckRefusedAsync(r);
                    if (r.IsSuccessStatusCode) { deviceId = dev; UseWeb = true; return "Nocturne"; }
                    if (r.StatusCode != HttpStatusCode.NotFound) break;
                    await Task.Delay(1000);
                }
            }
        }
        UseWeb = false;

        // 2) Spotify desktop app (lossless capable).
        string name = "";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var (dev, n) = await PickDeviceAsync();
            deviceId = dev; name = n;
            await SendAsync(HttpMethod.Put, "/me/player", new { device_ids = new[] { dev }, play = false });
            await Task.Delay(attempt == 0 ? 600 : 1500);
            await CmdAsync($"/me/player/volume?volume_percent={VolumeCurve.ToSpotifyApp(TargetVolume)}", quiet: true); // before playing
            var res = await SendAsync(HttpMethod.Put, $"/me/player/play?device_id={dev}", song);
            await CheckRefusedAsync(res);
            if (res.IsSuccessStatusCode)
            {
                await Task.Delay(1500);
                var st = await StateAsync();
                if (st != null && (st.Value.Playing || st.Value.Uri == uri)) return name;
            }
            else await Task.Delay(1000);
        }
        throw new PlayProblem(TroubleKind.Service, "Spotify didn't start playing");
    }

    /// <summary>The answers that trying again won't change.</summary>
    static async Task CheckRefusedAsync(HttpResponseMessage r)
    {
        if (r.StatusCode == HttpStatusCode.TooManyRequests) throw new RateLimitedException();
        if (r.StatusCode != HttpStatusCode.Forbidden) return;
        bool premium = (await r.Content.ReadAsStringAsync()).Contains("premium", StringComparison.OrdinalIgnoreCase); // "PREMIUM_REQUIRED"
        throw premium ? new PlayProblem(TroubleKind.Blocked, "Spotify needs a Premium account to play songs") : new PlayProblem(TroubleKind.Service, "Spotify turned the request down");
    }

    async Task CmdAsync(string url, bool quiet = false)
    {
        if (deviceId != null) url += (url.Contains('?') ? "&" : "?") + "device_id=" + deviceId;
        var res = await SendAsync(HttpMethod.Put, url);
        if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.Forbidden && !quiet)
            throw new PlayProblem(TroubleKind.Service, res.StatusCode == HttpStatusCode.NotFound ? "Spotify's player isn't there any more" : "Spotify had a problem");
    }
    public virtual Task PauseAsync() => UseWeb ? Web!.CallAsync("pause()") : CmdAsync("/me/player/pause", quiet: true);
    public virtual Task ResumeAsync() => UseWeb ? Web!.CallAsync("resume()") : CmdAsync("/me/player/play");
    public virtual Task SeekAsync(int ms) => UseWeb ? Web!.CallAsync($"seek({ms})") : CmdAsync($"/me/player/seek?position_ms={ms}");
    /// <summary>Sets Spotify's volume from a slider position (0..1), converted for the player in use.</summary>
    public virtual Task VolumeAsync(double slider) => UseWeb && Web != null
        ? Web.CallAsync(WebVolumeJs(slider))
        : CmdAsync($"/me/player/volume?volume_percent={VolumeCurve.ToSpotifyApp(slider)}", quiet: true);

    // full precision: quiet levels are tiny amplitudes (-42 dB is 0.008), so two decimals would not do
    static string WebVolumeJs(double slider) =>
        "setVolume(" + VolumeCurve.ToAmplitude(slider).ToString("0.0#######", CultureInfo.InvariantCulture) + ")";

    public virtual async Task<(bool Playing, int Progress, int Duration, string? Uri)?> StateAsync()
    {
        if (UseWeb) return Web?.Current();
        var res = await SendAsync(HttpMethod.Get, "/me/player");
        if (res.StatusCode != HttpStatusCode.OK) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var e = doc.RootElement;
        if (!e.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return null;
        return (e.GetProperty("is_playing").GetBoolean(), e.GetProperty("progress_ms").GetInt32(),
                item.GetProperty("duration_ms").GetInt32(), item.GetProperty("uri").GetString());
    }
}

/// <summary>Songs imported from files on this PC.</summary>
class LocalFiles : IProvider
{
    public string Name => "Local";
    public bool Enabled => true;
    public Task<List<Track>> SearchAsync(string q) => Task.FromResult(new List<Track>());
    public Task<string?> ResolveAsync(Track t) => Task.FromResult<string?>(t.OpenUri);

    public static Track ToTrack(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split(" - ", 2);
        return parts.Length == 2
            ? new Track(path, parts[1].Trim(), parts[0].Trim(), null, null, "Local", path)
            : new Track(path, name, "This PC", null, null, "Local", path);
    }
}

/// <summary>Reads the track list of a YouTube, YouTube Music or SoundCloud link (songs are streamed later, not saved).</summary>
static class Importer
{
    /// <summary>Reads a link's song list. With <paramref name="partial"/>, the songs read so far are handed over while it works.</summary>
    public static async Task<List<Track>> FromLinkAsync(string url, bool cookies = false, Action<List<Track>>? partial = null)
    {
        bool sc = url.Contains("soundcloud.com", StringComparison.OrdinalIgnoreCase);
        var args = $"-j {(sc ? "" : "--flat-playlist ")}--no-warnings --playlist-end 300 \"{url.Replace("\"", "")}\"";
        await Dlp.EnsureAsync();
        var list = new List<Track>();
        int reported = 0;
        void OnLine(string line)
        {
            if (ParseLine(line, sc) is not { } t) return;
            list.Add(t);
            if (partial != null && (list.Count == 25 || list.Count - reported >= 100)) { reported = list.Count; partial(list.ToList()); }
        }
        if (cookies) await Dlp.RunWithCookiesLinesAsync(args, OnLine, allowPartial: true);
        else await Dlp.RunLinesAsync(args, OnLine, allowPartial: true);
        return list;
    }

    public static List<Track> Parse(string output, bool sc) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => ParseLine(l, sc)).OfType<Track>().ToList();

    static Track? ParseLine(string line, bool sc)
    {
        {
            try
            {
                using var d = JsonDocument.Parse(line);
                var e = d.RootElement;
                string? S(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                string? art = S("thumbnail");
                if (art == null && e.TryGetProperty("thumbnails", out var th) && th.ValueKind == JsonValueKind.Array && th.GetArrayLength() > 0)
                    art = th[th.GetArrayLength() - 1].GetProperty("url").GetString();
                int ms = e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? (int)(du.GetDouble() * 1000) : 0;
                string artist = (S("uploader") ?? S("channel") ?? "").Replace(" - Topic", "");
                return new Track(e.GetProperty("id").ToString(), S("title") ?? "", artist, art, sc ? "" : null,
                    sc ? "SoundCloud" : "YouTube Music", sc ? S("webpage_url") : null, ms);
            }
            catch { return null; }
        }
    }
}

/// <summary>Your playlists, likes and top tracks from every connected service.</summary>
class Library
{
    readonly Spotify sp;
    readonly SoundCloud sc;
    public string? ScProfile;

    public Library(Spotify sp, SoundCloud sc) { this.sp = sp; this.sc = sc; }

    public async Task<List<PlaylistRef>> SpotifyAsync()
    {
        if (!sp.Enabled || !sp.SignedIn) return new();
        var list = new List<PlaylistRef>
        {
            new("Liked Songs", "Spotify", "liked", null, "Your liked songs"),
            new("Your top tracks", "Spotify", "top", null, "What you play most"),
        };
        list.AddRange(await sp.MyPlaylistsAsync());
        return list;
    }

    public async Task<List<PlaylistRef>> SoundCloudAsync()
    {
        if (string.IsNullOrWhiteSpace(ScProfile)) return new();
        var uid = await sc.UserIdAsync(ScProfile);
        var list = new List<PlaylistRef> { new("Likes", "SoundCloud", "likes:" + uid, null, "Your SoundCloud likes") };
        list.AddRange(await sc.PlaylistsAsync(uid));
        return list;
    }

    public async Task<List<PlaylistRef>> YouTubeAsync()
    {
        if (!YtCookies.Exists) return new();
        var list = new List<PlaylistRef> { new("Liked music", "YouTube Music", "https://music.youtube.com/playlist?list=LM", null, "Your YouTube Music likes") };
        try
        {
            var json = await Dlp.RunWithCookiesAsync("--flat-playlist -J --no-warnings \"https://www.youtube.com/feed/playlists\"", allowPartial: true);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("entries", out var entries))
                foreach (var e in entries.EnumerateArray())
                {
                    string? id = e.TryGetProperty("id", out var i) ? i.GetString() : null;
                    if (id == null || id == "LM" || id == "LL") continue;
                    string title = e.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "Playlist";
                    list.Add(new PlaylistRef(title, "YouTube Music", "https://www.youtube.com/playlist?list=" + id, null, "Playlist"));
                }
        }
        catch { } // liked music still works even if the playlist feed changes
        return list;
    }

    /// <summary>How many of a list's songs were left out because they only play on SoundCloud itself (known once it has loaded).</summary>
    public int OnlyOnSoundCloud(PlaylistRef p) => p.Source == "SoundCloud" ? sc.OnlyThereIn(p.Key) : 0;

    /// <summary>A playlist's songs. With <paramref name="partial"/>, the first songs are handed over while the rest load.</summary>
    public Task<List<Track>> TracksAsync(PlaylistRef p, Action<List<Track>>? partial = null) => p.Source switch
    {
        "Spotify" => p.Key switch { "liked" => sp.LikedAsync(partial), "top" => sp.TopAsync(), _ => sp.PlaylistAsync(p.Key, partial) },
        "SoundCloud" => p.Key.StartsWith("likes:") ? sc.LikesAsync(p.Key[6..], partial) : sc.PlaylistTracksAsync(p.Key, partial),
        _ => Importer.FromLinkAsync(p.Key, cookies: true, partial),
    };
}
