using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace GlassPlayer;

// Remembering the queue and the place in the song, and what you hear about songs that load slowly or won't play.
public partial class MainWindow
{
    readonly DispatcherTimer sessionSoon = new() { Interval = TimeSpan.FromSeconds(1.5) };
    DateTime positionSaved;
    long songLength;      // of the song on show, as last seen
    int loadTicks;
    bool visWhenPlaying;  // "open the visualizer with each song" waits until the song on show really starts
    string? stoppedText;  // the message that says why playback stopped

    void InitSession()
    {
        // first, so nothing below saves over what is about to be read
        if (cfg.RememberSession && SessionStore.Load() is { } last && pb.Restore(last.Queue, last.Position))
            Loaded += (_, _) => ShowCurrentInQueue();

        sessionSoon.Tick += (_, _) => { sessionSoon.Stop(); SaveSession(); };
        pb.Changed += () => { if (cfg.RememberSession) { sessionSoon.Stop(); sessionSoon.Start(); } }; // a moment after the last change
        pb.Changed += WarmSpotify;
        pb.PlayingChanged += on =>
        {
            if (!on) { SavePosition(); return; }
            WarmSpotify();
            if (visWhenPlaying && cfg.AutoVisualizer && !visOpen && !TestMode.Background) ToggleVisualizer(true);
            visWhenPlaying = false;
            if (stoppedText == null) return;
            if (Status.Text == stoppedText) Status.Text = "";
            if (NoticeText.Text == stoppedText) HideNotice();
            stoppedText = null;
        };
        pb.Problem += (text, stopped) =>
        {
            stoppedText = stopped ? text : null;
            Status.Text = text; // still there when the message at the bottom has gone
            if (stopped) ShowNotice(text, "Try again", () => _ = pb.RetryAsync()); else ShowNotice(text);
        };
    }

    /// <summary>The built-in Spotify player is a small hidden browser (~300 MB): it only starts once a Spotify song is queued, and not for a queue that only waits for you.</summary>
    void WarmSpotify()
    {
        if (!pb.Held && spotify is { SignedIn: true, Web: not null, PreferApp: false } && pb.Queue.Any(q => q.Source == "Spotify")) _ = spotify.Web.StartAsync();
    }

    /// <param name="now">Wait until it is on disk.</param>
    void SaveSession(bool now = false)
    {
        if (!cfg.RememberSession || pb.Save() is not { } q) return;
        SessionStore.Save(q, now);
        SavePosition(now);
    }

    void SavePosition(bool now = false)
    {
        if (!cfg.RememberSession || pb.Current is not { } it) return;
        positionSaved = DateTime.UtcNow;
        SessionStore.Save(new SavedPosition(SavedPosition.KeyOf(it.T), it.Seq, HeldSeekPosition(pb.PositionMs()), songLength), now);
    }

    /// <summary>Called 4 times a second.</summary>
    void SessionTick(long length)
    {
        if (length > 0) songLength = length;
        if (pb.Playing && DateTime.UtcNow - positionSaved > TimeSpan.FromSeconds(10)) SavePosition();
        loadTicks = pb.LoadingText != null ? loadTicks + 1 : 0;
        LoadNote.Text = loadTicks > 2 ? pb.LoadingText : ""; // only when it takes more than a moment
    }

    /// <summary>What went wrong with a list, naming the service if the message doesn't.</summary>
    static async Task<string> SayForAsync(Exception ex, string service)
    {
        var text = await Trouble.SayAsync(ex, service);
        return text.Contains(service) || text.Contains("internet") ? text : $"{service}: {text}";
    }
}
