using System;
using System.Linq;
using System.Threading.Tasks;

namespace GlassPlayer;

// A song that is on show but not started, bringing back the queue after a restart, and the sleep timer's way of stopping.
sealed partial class Playback
{
    bool held;

    /// <summary>The song on show waits for you: Nocturne was just reopened, the queue ended, or playback stopped on a problem. Play starts it.</summary>
    public bool Held => held;

    /// <summary>Stops, with this song on show. Play starts it from <paramref name="ms"/>.</summary>
    void Hold(int i, long ms)
    {
        playGen++; // whatever was still loading no longer counts
        transitioning = loading = waiting = waitingForMore = false;
        foreach (var d in decks) d.Stop();
        if (curSpotify)
        {
            spFadeGen++;
            curSpotify = false;
            _ = Quiet(sp.PauseAsync);
        }
        held = true;
        startAt = ms;
        if (i != Index) SetCurrent(i);
        SetPlaying(false);
    }

    // ---- remembering the queue ----
    /// <summary>The queue as it is now, to be brought back next time; null if there is nothing to remember.</summary>
    public SavedQueue? Save()
    {
        if (Current == null) return null;
        return new SavedQueue
        {
            Index = Index,
            // a playlist's songs are already in the list itself, so they are saved as a place on it
            Songs = Queue.Select(q => new SavedSong(q.Origin, q.Seq, ListPos(q) is >= 0 and var k && contextTracks![k].Equals(q.T) ? null : q.T)).ToList(),
            List = contextTracks, ListName = contextName, ListBase = contextBase, LeftOut = leftOut.Count > 0 ? leftOut.ToList() : null,
            LoopFrom = loopFrom != null ? Queue.IndexOf(loopFrom) : -1,
            Radio = radio?.Seed,
            LastSeq = QueueItem.LastSeq,
        };
    }

    /// <summary>Brings back a saved queue, with its song ready but not playing. Nothing is asked of any service until you press play.</summary>
    public bool Restore(SavedQueue s, SavedPosition? p)
    {
        if (Queue.Count > 0) return false;
        QueueItem? current = null, loop = null;
        bulk = true;
        for (int i = 0; i < s.Songs.Count; i++)
        {
            var x = s.Songs[i];
            var t = x.T ?? (s.List != null && x.S >= s.ListBase && x.S < s.ListBase + s.List.Count ? s.List[(int)(x.S - s.ListBase)] : null);
            if (t?.Source == null || !providers.ContainsKey(t.Source)) continue;
            var q = new QueueItem(t, x.O, x.S);
            if (i == s.Index) current = q;
            if (i == s.LoopFrom) loop = q;
            Queue.Add(q);
        }
        if (current == null) Queue.Clear();
        bulk = false;
        if (current == null) return false;
        QueueItem.LastSeq = s.LastSeq;
        (contextTracks, contextName, contextBase, loopFrom) = (s.List, s.ListName, s.ListBase, loop);
        leftOut.UnionWith(s.LeftOut ?? new());
        radio = s.Radio != null && RadioEnabled && repeat == RepeatMode.Off ? Radio.Create(s.Radio, providers) : null;
        bool known = p != null && p.Seq == current.Seq && p.Song == SavedPosition.KeyOf(current.T); // else it's from another song
        (seenFor, seenLen) = (current, known ? p!.LengthMs : 0);
        Hold(Queue.IndexOf(current), known ? p!.ResumeAt : 0);
        return true;
    }

    /// <summary>Test runs only: playing | held | loading | position | song | the sleep timer's own level (1 = full).</summary>
    internal string TestState() => FormattableString.Invariant($"{Playing}|{held}|{loading || waiting}|{PositionMs()}|{Current?.Title}|{fadeOut:0.000}");

    // ---- sleep timer ----
    double fadeOut = 1; // the whole sound's own level under your volume: only the sleep timer lowers it
    int sleepGen;

    /// <summary>The volume to play at: yours, lowered while the sleep timer fades the music out.</summary>
    double Level => volume * fadeOut;

    /// <summary>The song playing now is the last one: playback then stops, with the next song ready.</summary>
    public bool StopAfterSong { get; set; }
    /// <summary>Playback stopped because of <see cref="StopAfterSong"/>.</summary>
    public event Action? StoppedAfterSong;

    void StopHere()
    {
        StopAfterSong = false;
        Hold(repeat == RepeatMode.One ? Index : Index + 1 < Queue.Count ? Index + 1 : repeat == RepeatMode.All ? PrepareLoop() : Index, 0);
        StoppedAfterSong?.Invoke();
    }

    /// <summary>Fades the music out, then pauses it. Playing, skipping or changing the volume meanwhile calls it off. False if it was called off.</summary>
    public async Task<bool> FadeAndPauseAsync(int ms)
    {
        if (!Playing) return true;
        int g = ++sleepGen;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (fadeOut > 0)
        {
            await Task.Delay(!curSpotify ? 50 : sp.UsingWebPlayer ? 100 : 1000); // the Spotify app takes the volume as a web request each time
            if (g != sleepGen) return false;
            fadeOut = Math.Max(0, 1 - clock.ElapsedMilliseconds / (double)Math.Max(1, ms));
            ApplyLevel();
        }
        if (loading) Hold(Index, startAt); else if (Playing) await SetPausedAsync(true);
        await Task.Delay(500);
        if (g == sleepGen) { fadeOut = 1; ApplyLevel(); } // for when you press play again
        return true;
    }

    void CancelSleepFade()
    {
        sleepGen++;
        if (fadeOut == 1) return;
        fadeOut = 1;
        ApplyLevel();
    }

    void ApplyLevel()
    {
        if (curSpotify) _ = Quiet(() => sp.VolumeAsync(Level));
        else foreach (var d in decks) if (d.Active) d.Volume = Level;
    }
}
