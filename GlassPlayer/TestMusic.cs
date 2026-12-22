using System;

namespace GlassPlayer;

/// <summary>Made-up music for test runs and for tests/tools/shaderlab: 120 beats a minute, with kick, snare, hi-hat, a bass line and chords.</summary>
static class TestMusic
{
    public static float At(double t, float gain)
    {
        if (t < 0) return 0;
        double beat = t * 2, into = (beat - Math.Floor(beat)) / 2, half = (beat * 2 - Math.Floor(beat * 2)) / 4, v = 0;
        int n = (int)beat;
        double noise = Math.Sin(t * 91234.5 + Math.Sin(t * 45678.9) * 40);
        v += .9 * Math.Exp(-into / .10) * Math.Sin(2 * Math.PI * (52 * into + 3.2 * (1 - Math.Exp(-into / .03))));     // kick
        if (n % 2 == 1) v += .45 * Math.Exp(-into / .09) * (noise * .7 + Math.Sin(2 * Math.PI * 196 * into));           // snare
        v += .16 * Math.Exp(-half / .025) * noise * Math.Cos(2 * Math.PI * 9000 * t);                                   // hi-hat
        double note = Bass[n / 4 % 4];
        v += .20 * Math.Sin(2 * Math.PI * note * t) + .08 * Math.Sin(4 * Math.PI * note * t);                            // bass line
        foreach (var f in Chord) v += .06 * Math.Sin(2 * Math.PI * note * f * t) * (1 + .5 * Math.Sin(t * 2.2 + f));     // chords
        return (float)v * gain;
    }
    static readonly double[] Bass = { 55, 55, 65.4, 49 }, Chord = { 4.0, 5.04, 6.0, 8.0 };
}
