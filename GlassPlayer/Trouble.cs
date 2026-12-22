using System;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;

namespace GlassPlayer;

/// <summary>Why a song didn't play, which decides what happens next (see Playback.Trouble.cs).</summary>
enum TroubleKind
{
    /// <summary>Only this song: taken down, not available here, the file is gone.</summary>
    Song,
    /// <summary>The service didn't answer, or not in a way that makes sense. The next song may still work.</summary>
    Service,
    /// <summary>Nothing from this service will play until something changes: signing in, Premium, fewer requests.</summary>
    Blocked,
    /// <summary>This PC has no internet connection.</summary>
    Offline,
}

/// <summary>A problem Nocturne can already explain. The message is part of a sentence: "the file isn't on this PC any more".</summary>
sealed class PlayProblem : Exception
{
    public TroubleKind Kind { get; }
    public PlayProblem(TroubleKind kind, string why) : base(why) => Kind = kind;
}

/// <summary>Turns errors from the services into something worth reading.</summary>
static class Trouble
{
    /// <summary>What went wrong, as part of a sentence ("SoundCloud isn't answering").</summary>
    public static async Task<(TroubleKind Kind, string Why)> ReadAsync(Exception ex, string service)
    {
        var (kind, why) = Read(ex, service);
        return kind == TroubleKind.Service && service != "Local" && !await OnlineAsync() ? (TroubleKind.Offline, "there's no internet connection") : (kind, why);
    }

    /// <summary>The same as a whole sentence, for the list on the left. Messages Nocturne wrote itself stay as they are.</summary>
    public static async Task<string> SayAsync(Exception ex, string service) =>
        ex.GetType() == typeof(Exception) && !ex.Message.StartsWith("ERROR") ? ex.Message : Sentence((await ReadAsync(ex, service)).Why);

    public static string Sentence(string why) => char.ToUpper(why[0]) + why[1..] + ".";

    // yt-dlp's messages look like "ERROR: [youtube] <id>: Video unavailable"; the web APIs give a status code
    static (TroubleKind, string) Read(Exception ex, string service)
    {
        if (ex is PlayProblem p) return (p.Kind, p.Message);
        string m = ex.Message;
        bool Has(params string[] words) => words.Any(w => m.Contains(w, StringComparison.OrdinalIgnoreCase));
        int code = ex is HttpRequestException { StatusCode: { } sc } ? (int)sc
                 : Regex.Match(m, @"HTTP Error (\d{3})") is { Success: true } x ? int.Parse(x.Groups[1].Value) : 0;

        if (code == 429 || ex is Spotify.RateLimitedException || Has("not a bot", "too many requests", "rate-limit"))
            return (TroubleKind.Blocked, $"{service} is turning down requests for now, which usually passes in a while");
        if (Has("in your country", "in your location", "geo restriction", "geo-restrict")) return (TroubleKind.Song, "it isn't available in your country");
        if (Has("private video", "is private")) return (TroubleKind.Song, "it's private now");
        if (Has("confirm your age", "age-restricted", "inappropriate for some users")) return (TroubleKind.Song, "it's age-restricted");
        if (Has("Premium members", "members-only", "channel's members", "join this channel")) return (TroubleKind.Song, "it's only for paying members");
        if (code is 404 or 410 || Has("unavailable", "not available", "been removed", "no longer available", "been terminated", "does not exist"))
            return (TroubleKind.Song, $"{service} doesn't have it any more");
        if (Has("DRM")) return (TroubleKind.Song, $"it only plays on {service} itself"); // copy-protected
        if (Has("No video formats", "find a stream")) return (TroubleKind.Song, "it can't be streamed");
        bool noAnswer = ex is TimeoutException or TaskCanceledException or HttpRequestException { StatusCode: null }
                     || Has("getaddrinfo", "Failed to resolve", "timed out", "Unable to connect", "refused", "Connection aborted", "Connection reset", "unreachable", "urlopen error");
        return (TroubleKind.Service, noAnswer ? $"{service} isn't answering" : code == 403 ? $"{service} turned the request down" : $"{service} had a problem");
    }

    /// <summary>Test runs only: pretend there is, or isn't, an internet connection.</summary>
    internal static bool? FakeOnline;

    /// <summary>Whether Windows sees an internet connection. Only asked once a request has failed, and it sends nothing itself.</summary>
    public static Task<bool> OnlineAsync() => FakeOnline is { } fake ? Task.FromResult(fake) : Task.Run(() =>
    {
        try { return NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess; }
        catch { return true; } // can't tell: don't blame the connection
    });
}
