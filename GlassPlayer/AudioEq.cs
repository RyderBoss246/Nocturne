using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LibVLCSharp.Shared;

namespace GlassPlayer;

/// <summary>
/// VLC's 10-band equalizer, used for each song's own loudness (crossfades) and for the sound presets. Its output is
/// 0.25 × the preamp gain (VLC 3.0 equalizer.c: out = f_gamp × (0.25 × in + bands)), so a preamp of +12.04 dB with
/// flat bands leaves the sound exactly as it was. The preamp goes from -20 to +20 dB, and so does each band.
/// </summary>
static class AudioEq
{
    public const float UnityPreampDb = 12.0412f;
    const float MinPreampDb = -20f, MaxPreampDb = 20f;
    /// <summary>How far a band goes either way, in dB.</summary>
    public const double MaxDb = 12;

    /// <summary>The middle of each band. One octave apart.</summary>
    public static readonly double[] Hz = { 31.25, 62.5, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
    public static readonly string[] HzNames = { "31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k" };

    public static readonly (string Name, double[] Bands)[] Presets =
    {
        ("Flat",        new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
        ("Bass",        new double[] { 6, 5.5, 4, 2, 0, 0, 0, 0, 0, 0 }),
        ("Treble",      new double[] { 0, 0, 0, 0, 0, .5, 2, 4, 5.5, 6 }),
        ("Vocals",      new double[] { -2, -2, -1, 1, 3, 4, 3.5, 2, .5, 0 }),
        ("Rock",        new double[] { 4.5, 3.5, 2, 0, -1, -.5, 1, 2.5, 3.5, 4 }),
        ("Pop",         new double[] { -1.5, -1, 0, 2, 3.5, 3.5, 2, 0, -1, -1.5 }),
        ("Electronic",  new double[] { 5, 4.5, 2, 0, -1.5, .5, 1, 1.5, 4, 5 }),
        ("Hip-hop",     new double[] { 5, 4.5, 2, 2.5, -1, -1, 1, -.5, 1.5, 3 }),
        ("Acoustic",    new double[] { 4, 4, 3, 1, 1.5, 1.5, 3, 3.5, 3, 2 }),
        ("Classical",   new double[] { 4, 3, 2.5, 2, -1, -1, 0, 2, 3, 3.5 }),
        ("Late night",  new double[] { -4, -3, -1, 1, 2, 2.5, 2.5, 2, 0, -2 }), // less thump, clear voices, for listening quietly
    };

    /// <summary>
    /// What the curve really does at a frequency, in dB. Each band is a filter one octave wide, and neighbouring bands
    /// add up a little: two at +6 dB give about +7.
    /// </summary>
    public static double ResponseDb(IReadOnlyList<double> bands, double hz)
    {
        Complex sum = 1;
        for (int i = 0; i < Hz.Length; i++)
            sum += (Math.Pow(10, bands[i] / 20) - 1) / new Complex(1, Math.Sqrt(2) * (hz / Hz[i] - Hz[i] / hz));
        return 20 * Math.Log10(Math.Max(sum.Magnitude, 1e-6));
    }

    /// <summary>
    /// How much the whole sound is turned down for a curve that boosts: half its highest point. All of it would make
    /// every preset sound quieter than "off"; none of it would distort loud songs.
    /// </summary>
    public static double HeadroomDb(IReadOnlyList<double> bands) =>
        Math.Max(0, Enumerable.Range(0, 37).Max(k => ResponseDb(bands, 31.25 * Math.Pow(2, k / 4.0)))) / 2;

    /// <summary>An equalizer with this curve (null = flat) that scales the sound by <paramref name="gain"/> (1 = unchanged, 0 = as quiet as VLC allows, about -32 dB).</summary>
    public static Equalizer Build(double gain, IReadOnlyList<double>? bands = null)
    {
        var eq = new Equalizer(); // all bands flat
        double db = UnityPreampDb + 20 * Math.Log10(Math.Max(gain, 1e-4));
        if (bands != null)
        {
            for (int i = 0; i < Hz.Length; i++) eq.SetAmp((float)bands[i], (uint)i);
            db -= HeadroomDb(bands);
        }
        eq.SetPreamp((float)Math.Clamp(db, MinPreampDb, MaxPreampDb));
        return eq;
    }
}
