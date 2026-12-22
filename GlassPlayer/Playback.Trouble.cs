using System;
using System.IO;
using System.Threading.Tasks;

namespace GlassPlayer;

// When a song won't play, or stops halfway: a fresh link first, then the next song, and a stop once going on has no point.
sealed partial class Playback
{
    /// <summary>A song didn't play: what to tell you, and whether playback now waits for you (<see cref="RetryAsync"/>) or went on by itself.</summary>
    public event Action<string, bool>? Problem;

    // what the player last showed of the song, to know where it broke off
    QueueItem? seenFor;
    long seenPos, seenLen, sought;
    DateTime soughtAt;
    int stuck;

    QueueItem? recovering, firstFailed;
    int recoveries, failures, skips;
    long recoveredAt, firstFailedAt;

    /// <summary>How far the song got. A seek counts at once, though the player takes a moment to get there.</summary>
    long ReachedMs() => (DateTime.UtcNow - soughtAt).TotalSeconds < 6 ? Math.Max(seenPos, sought) : seenPos;

    void OnDeckEnded(Deck d)
    {
        if (curSpotify || d != decks[deckIdx] || transitioning || Current is not { } it) return;
        // To VLC a cut connection looks just like the end of the song. Well before the real end, the song is opened again
        // from there; if it then ends at the same place, it really is that short.
        long at = ReachedMs();
        bool sameSpot = recovering == it && at > 5000 && at < recoveredAt + 3000;
        bool nothingHeard = at <= startAt + 500 && seenLen == 0; // it "ended" before it began, and nobody knows how long it is
        if (!sameSpot && (seenLen - at > 10_000 || nothingHeard)) _ = RecoverAsync(it, at);
        else Advance();
    }

    void OnDeckFailed(Deck d)
    {
        if (curSpotify || d != decks[deckIdx] || transitioning || Current is not { } it) return;
        _ = RecoverAsync(it, ReachedMs());
    }

    /// <summary>True when the song hasn't moved for 20 seconds though it should be playing: a dead connection VLC hasn't noticed.</summary>
    bool IsStuck(Deck d, QueueItem it, long pos)
    {
        // counted in ticks (4 a second) rather than by the clock, so the time the PC was asleep doesn't count
        stuck = Playing && !transitioning && d.Active && seenFor == it && (pos <= 0 || pos == seenPos) ? stuck + 1 : 0;
        if (stuck < 80) return false;
        stuck = 0;
        return true;
    }

    /// <summary>The song really plays, so earlier trouble is over.</summary>
    void ItPlays(QueueItem it, long pos)
    {
        failures = skips = 0;
        firstFailed = null;
        if (recovering == it && pos > recoveredAt + 30_000) recoveries = 0;
    }

    /// <summary>
    /// A stream that fails right away is usually a refused link (YouTube intermittently answers 403, measured several
    /// times on 2026-12-15); one that stops halfway lost its connection, or its link expired during a long pause.
    /// A brand-new link from the same place fixes both, so that is tried twice before giving up on the song.
    /// </summary>
    async Task RecoverAsync(QueueItem it, long at)
    {
        decks[deckIdx].Stop();
        prefetchFor = null;                        // never reuse the link that just failed
        if (!Playing) { Hold(Index, at); return; } // it broke off while paused: play opens it again
        int g = ++playGen;
        if (recovering != it) { recovering = it; recoveries = 0; }
        transitioning = loading = true;
        waiting = false;
        startAt = at;
        loadingText = at > 0 ? "reconnecting…" : "trying again…";
        if (recoveries >= 2 || it.Source == "Local")
        {
            await FailedAsync(it, it.Source != "Local" ? new PlayProblem(TroubleKind.Service, it.Source + (at > 0 ? " cut the stream off" : " wouldn't play it"))
                : new PlayProblem(TroubleKind.Song, File.Exists(it.T.OpenUri) ? "the file couldn't be played" : "the file isn't on this PC any more"), g);
            return;
        }
        recoveries++;
        recoveredAt = at;
        await Task.Delay(500 * recoveries);
        if (g == playGen) await StartAsync(Index, at: startAt, same: true, text: loadingText);
    }

    /// <summary>
    /// Goes on to the next song, or stops if that would only fail too: with no internet, with a service that needs
    /// something from you, or after three songs in a row that got no answer. It then stops at the first of those, so
    /// a dropped connection never eats up the queue.
    /// </summary>
    async Task FailedAsync(QueueItem it, Exception ex, int g)
    {
        var (kind, why) = await Trouble.ReadAsync(ex, it.Source);
        if (g != playGen || Current != it) return; // you did something else meanwhile
        Vlc.Log($"{it.Source} {it.T.Id} didn't play ({kind}): {ex.Message}");
        skips++;
        if (kind != TroubleKind.Song)
        {
            failures++;
            if (firstFailed == null) (firstFailed, firstFailedAt) = (it, startAt);
        }
        var next = Index + 1 < Queue.Count ? Queue[Index + 1] : null;
        bool pointless = failures >= 3 || skips >= 10
            || (kind == TroubleKind.Offline && next?.Source != "Local")       // files on this PC still play
            || (kind == TroubleKind.Blocked && (next == null || next.Source == it.Source));
        if (!pointless && AutoAdvance && (next != null || (repeat == RepeatMode.All && Queue.Count > 1)))
        {
            Problem?.Invoke($"Skipped “{it.Title}”: {why}.", false);
            await StartAsync(next != null ? Index + 1 : PrepareLoop());
            return;
        }

        string text = !pointless ? $"Couldn't play “{it.Title}”: {why}."
            : kind == TroubleKind.Song ? $"{skips} songs in a row wouldn't play, so the music stopped."
            : Trouble.Sentence(why)[..^1] + ", so the music stopped.";
        int back = pointless && firstFailed != null ? Queue.IndexOf(firstFailed) : -1;
        long at = back >= 0 ? firstFailedAt : startAt;
        failures = skips = 0;
        firstFailed = null;
        Hold(back >= 0 ? back : Index, at);
        if (!pointless && AutoAdvance && RadioEnabled && repeat == RepeatMode.Off) { waitingForMore = true; _ = TopUpAsync(); } // the last song: autoplay may still find more
        if (kind == TroubleKind.Offline) { text += " It goes on by itself if the connection is back soon."; _ = ResumeWhenOnlineAsync(); }
        Problem?.Invoke(text, true);
    }

    /// <summary>After a short dropout the music goes on by itself. After five minutes it waits for you, so it never starts out of nowhere.</summary>
    async Task ResumeWhenOnlineAsync()
    {
        int g = playGen;
        for (int i = 0; i < 100; i++)
        {
            await Task.Delay(3000);
            if (g != playGen || !held) return;
            if (!await Trouble.OnlineAsync()) continue;
            await Task.Delay(1000); // a connection that has just come back often needs another moment
            if (g == playGen && held) await StartAsync(Index, at: startAt, same: true, text: "reconnecting…");
            return;
        }
    }

    /// <summary>"Try again" on a problem's message.</summary>
    public Task RetryAsync() => held ? TogglePauseAsync() : Task.CompletedTask;
}
