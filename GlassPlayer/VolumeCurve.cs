using System;

namespace GlassPlayer;

/// <summary>
/// One loudness curve for every service, so equal slider steps sound like equal loudness steps:
/// each 1% of the slider is 0.6 dB, over a 60 dB range (0 = silent, 100% = full volume).
///
/// Measured before this existed (WASAPI loopback, 2026-12-15):
/// - VLC (YouTube Music, SoundCloud, local files) cubes its volume number: 100 = 0 dB, 50 = -18 dB, 20 = -42 dB,
///   10 = -60 dB, 1 = -120 dB. Even, but uneven in feel: the top half of the slider only spanned 18 dB.
/// - Spotify's in-app player uses a straight amplitude: 50% = -6 dB, 1% = -40 dB, so all useful control
///   was squeezed into the bottom few percent of the slider.
/// Each player now gets the number that produces the same target loudness.
/// </summary>
static class VolumeCurve
{
    public const double RangeDb = 60;

    /// <summary>Target loudness in dB (0 = full) for a slider position 0..1, or -infinity for silence.</summary>
    public static double ToDb(double slider) => slider <= 0 ? double.NegativeInfinity : -RangeDb * (1 - Math.Min(slider, 1));

    /// <summary>Linear amplitude 0..1: what Spotify's in-app (web) player expects.</summary>
    public static double ToAmplitude(double slider) => slider <= 0 ? 0 : Math.Pow(10, ToDb(slider) / 20);

    /// <summary>
    /// LibVLC's volume number. VLC cubes it into loudness, so 100 * amplitude^(1/3) hits the target.
    /// VLC only takes whole numbers: steps are about 0.5 dB at normal levels and up to about 2.5 dB at the very bottom.
    /// </summary>
    public static int ToVlc(double slider) =>
        slider <= 0 ? 0 : (int)Math.Clamp(Math.Round(100 * Math.Pow(ToAmplitude(slider), 1.0 / 3)), 1, 100);

    /// <summary>Spotify desktop app (lossless mode): Spotify applies its own curve to this percentage, so it gets the slider as-is.</summary>
    public static int ToSpotifyApp(double slider) => (int)Math.Round(Math.Clamp(slider, 0, 1) * 100);

    /// <summary>Slider position for a raw amplitude. Used once, to convert volumes saved before this curve existed.</summary>
    public static double FromAmplitude(double amplitude) =>
        amplitude <= 0 ? 0 : Math.Clamp(1 + 20 * Math.Log10(Math.Min(amplitude, 1)) / RangeDb, 0.01, 1);
}
