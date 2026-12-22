using System;

namespace GlassPlayer;

/// <summary>
/// Turns the last moment of sound into what the visualizers move to: 32 bands from about 40 Hz to 16 kHz, smoothed bass,
/// middle, treble and overall levels, and how hard each of the three ranges is being hit right now.
/// Smoothing goes by time, so it feels the same at any frame rate; nothing is allocated while it runs.
/// </summary>
public sealed class Spectrum
{
    /// <summary>How many samples one look at the sound takes (about 43 ms).</summary>
    public const int Window = 2048;
    const int Half = Window / 2;

    public float Bass, Mid, Treble, Level;
    public readonly float[] Bands = new float[32];
    /// <summary>Bass, middle and treble: a beat in that range, 0 to 1, up at once and down within a moment. Louder music hits harder.</summary>
    public readonly float[] Hit = new float[3];
    /// <summary>Bass, middle and treble: how loud that range is, 0 to 1.</summary>
    public readonly float[] Loud = new float[3];

    readonly float[] re = new float[Half], im = new float[Half], mag = new float[Half];
    readonly double[] calm = { -90, -90, -90 }; // the recent quiet level of each range in dB: a beat is what rises above it

    static readonly float[] Hann = Make(Window, i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Window - 1)));
    static readonly float[] Cos = Make(Half, i => Math.Cos(-2 * Math.PI * i / Window)), Sin = Make(Half, i => Math.Sin(-2 * Math.PI * i / Window));
    static readonly int[] Mirror = MakeMirror();
    static readonly int[] Edge = MakeEdges();
    // bass 45-165 Hz, middle 260 Hz-3 kHz, treble 5-16 kHz (at 48 kHz)
    static readonly (int From, int To)[] Ranges = { (2, 7), (11, 128), (213, 683) };
    static readonly float[] Fall = { 0.17f, 0.15f, 0.10f }; // seconds a beat takes to fade

    static float[] Make(int n, Func<int, double> f) { var a = new float[n]; for (int i = 0; i < n; i++) a[i] = (float)f(i); return a; }
    static int[] MakeMirror()
    {
        var a = new int[Half];
        for (int i = 1, j = 0; i < Half; i++)
        {
            int bit = Half >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            a[i] = j ^= bit;
        }
        return a;
    }
    static int[] MakeEdges()
    {
        var a = new int[33];
        for (int k = 0; k <= 32; k++) a[k] = (int)(2 * Math.Pow(Half / 2.0, k / 32.0)); // evenly spaced to the ear
        return a;
    }

    /// <param name="sound">The last <see cref="Window"/> samples, oldest first.</param>
    /// <param name="dt">Seconds since the last call.</param>
    public void Update(ReadOnlySpan<float> sound, double dt)
    {
        // a real signal fits into a transform of half the size: even samples as one part, odd ones as the other
        for (int i = 0; i < Half; i++)
        {
            int j = Mirror[i] * 2;
            re[i] = sound[j] * Hann[j];
            im[i] = sound[j + 1] * Hann[j + 1];
        }
        for (int len = 2; len <= Half; len <<= 1)
        {
            int half = len / 2, step = Window / len;
            for (int j = 0; j < half; j++)
            {
                float c = Cos[j * step], s = Sin[j * step];
                for (int a = j; a < Half; a += len)
                {
                    int b = a + half;
                    float x = re[b] * c - im[b] * s, y = re[b] * s + im[b] * c;
                    re[b] = re[a] - x; im[b] = im[a] - y;
                    re[a] += x; im[a] += y;
                }
            }
        }
        for (int k = 1; k < Half; k++)
        {
            float er = (re[k] + re[Half - k]) * .5f, ei = (im[k] - im[Half - k]) * .5f, or = (im[k] + im[Half - k]) * .5f, oi = (re[Half - k] - re[k]) * .5f;
            float x = er + or * Cos[k] - oi * Sin[k], y = ei + or * Sin[k] + oi * Cos[k];
            mag[k] = MathF.Sqrt(x * x + y * y);
        }

        dt = Math.Clamp(dt, 0, .25);
        float Ease(double keep) => (float)(1 - Math.Pow(keep, dt * 60));
        float kBand = Ease(.75), kBass = Ease(.8), kMid = Ease(.85), kLevel = Ease(.9), bass = 0, mid = 0, treble = 0;
        for (int k = 0; k < 32; k++)
        {
            int lo = Edge[k], hi = Math.Max(lo + 1, Edge[k + 1]);
            float sum = 0;
            for (int j = lo; j < hi && j < Half; j++) sum += mag[j];
            float v = Math.Clamp(MathF.Log10(1 + sum / (hi - lo) * 4), 0, 1);
            Bands[k] += (v - Bands[k]) * kBand;
            if (k < 7) bass += Bands[k] / 7; else if (k < 20) mid += Bands[k] / 13; else treble += Bands[k] / 12;
        }
        Bass += (bass - Bass) * kBass;
        Mid += (mid - Mid) * kMid;
        Treble += (treble - Treble) * kMid;
        Level += ((bass + mid + treble) / 3 - Level) * kLevel;

        for (int r = 0; r < 3; r++)
        {
            double power = 0;
            for (int j = Ranges[r].From; j < Ranges[r].To; j++) power += mag[j] * mag[j];
            double db = 10 * Math.Log10(power / 393216 + 1e-9); // 0 dB: a full-scale tone
            // the quiet level follows downward quickly and creeps up slowly, so steady sounds settle and every new hit stands out
            calm[r] = db < calm[r] ? calm[r] + (db - calm[r]) * (1 - Math.Exp(-dt / .06)) : Math.Min(db, calm[r] + 7 * dt);
            float loud = (float)Math.Clamp((db + 74) / 62, 0, 1);
            Loud[r] += (loud - Loud[r]) * (float)(1 - Math.Exp(-dt / .25));
            float hit = (float)Math.Clamp((db - calm[r] - 2) / 15, 0, 1) * (.35f + .65f * loud) * Math.Clamp(loud * 6, 0, 1);
            Hit[r] += (hit - Hit[r]) * (float)(1 - Math.Exp(-dt / (hit > Hit[r] ? .012 : Fall[r])));
        }
    }
}
