using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>A queue entry as saved. A song of the playlist being played is only its place there (<see cref="S"/>); the rest carry the song itself.</summary>
sealed record SavedSong(QueueOrigin O, long S, Track? T);

/// <summary>The queue as you left it: song names and links, their order, and the playlist and autoplay behind it. Never audio.</summary>
sealed class SavedQueue
{
    public int Version { get; set; } = 1;
    public int Index { get; set; }
    public List<SavedSong> Songs { get; set; } = new();
    /// <summary>The playlist or import being played, whole, so shuffle and repeat all keep working after a restart.</summary>
    public List<Track>? List { get; set; }
    public string? ListName { get; set; }
    public long ListBase { get; set; }
    public List<int>? LeftOut { get; set; }
    /// <summary>Where "repeat all" starts again (a place in <see cref="Songs"/>), or -1.</summary>
    public int LoopFrom { get; set; } = -1;
    /// <summary>The song autoplay looks for similar ones to.</summary>
    public Track? Radio { get; set; }
    public long LastSeq { get; set; }
}

/// <summary>How far into which song you were. Saved more often than the queue, so in a tiny file of its own.</summary>
sealed record SavedPosition(string Song, long Seq, long Ms, long LengthMs)
{
    public static string KeyOf(Track t) => t.Source + ":" + t.Id;

    /// <summary>Where to carry on: not a few seconds in or just before the end, where starting again is what you'd want.</summary>
    public long ResumeAt => Ms < 5000 || (LengthMs > 0 && Ms > LengthMs - 10_000) ? 0 : Ms;
}

/// <summary>The files behind "Remember queue and position", next to the settings.</summary>
static class SessionStore
{
    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    static readonly BackgroundFile queue = new(AppSettings.Beside("session.json")), position = new(AppSettings.Beside("session-position.json"));

    /// <param name="now">Wait until it is on disk (when Nocturne closes).</param>
    public static void Save(SavedQueue q, bool now) => queue.Write(() => JsonSerializer.Serialize(q, Json), now);
    public static void Save(SavedPosition p, bool now) => position.Write(() => JsonSerializer.Serialize(p, Json), now);

    public static (SavedQueue Queue, SavedPosition? Position)? Load()
    {
        try
        {
            if (queue.Read() is not { } text || JsonSerializer.Deserialize<SavedQueue>(text, Json) is not { Version: 1 } q) return null;
            SavedPosition? p = null;
            try { if (position.Read() is { } t) p = JsonSerializer.Deserialize<SavedPosition>(t, Json); } catch { } // then the song starts from the beginning
            return (q, p);
        }
        catch { return null; } // unreadable: start with an empty queue, like the first time
    }

    /// <summary>Forgets it all (the setting was turned off).</summary>
    public static void Clear() { queue.Delete(); position.Delete(); }
}

/// <summary>A file that is rewritten now and then without holding up the window. The newest version always wins.</summary>
sealed class BackgroundFile(string path)
{
    readonly object gate = new();
    long asked, done;
    string? last;

    public void Write(Func<string> text, bool now)
    {
        long n = Interlocked.Increment(ref asked);
        if (now) Put(n, text); else Task.Run(() => Put(n, text));
    }

    void Put(long n, Func<string> text)
    {
        lock (gate)
        {
            if (n < done) return; // a newer version got there first
            done = n;
            try
            {
                var t = text();
                if (t == last) return; // nothing changed: leave the disk alone
                SafeFile.Write(path, t);
                last = t;
            }
            catch { }
        }
    }

    public string? Read() => File.Exists(path) ? File.ReadAllText(path) : null;

    public void Delete()
    {
        long n = Interlocked.Increment(ref asked);
        lock (gate) { done = n; last = null; try { File.Delete(path); } catch { } }
    }
}

static class SafeFile
{
    /// <summary>Replaces a file in one step: a crash or power cut halfway leaves the old version, never half a file.</summary>
    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", text);
        for (int i = 0; ; i++)
        {
            try { File.Move(path + ".tmp", path, true); return; }
            catch (Exception e) when (i < 5 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(20); } // a virus scanner or backup has it open for a moment
        }
    }
}
