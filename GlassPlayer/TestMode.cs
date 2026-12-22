using System;

namespace GlassPlayer;

/// <summary>
/// Background test runs (the test scripts set NOCTURNE_BACKGROUND=1) so someone can keep using the PC, or play a game,
/// while Nocturne is tested: the window opens where no screen shows it, never takes focus, has no taskbar button,
/// nothing is heard, Spotify stays off (no sign-in browser, no taking over playback) and settings go to a test copy.
/// A normal launch never has the variable, so none of this applies to it.
/// </summary>
static class TestMode
{
    public static readonly bool Background = Environment.GetEnvironmentVariable("NOCTURNE_BACKGROUND") == "1";
    /// <summary>True while a test "holds" its pretend left mouse button (the real button is never touched, so Windows says it is up).</summary>
    public static bool MouseHeld;
}
