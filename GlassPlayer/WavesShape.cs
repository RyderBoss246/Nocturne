using System;
using System.Numerics;

namespace GlassPlayer;

/// <summary>
/// The "Waves" visualizer, after the classic console music wave: three silky ribbons over a gradient in this month's colour.
/// Each ribbon stands for one part of the music: bass (the big one in front), voices and instruments, and treble (the thin one
/// at the back). Every beat lifts its ribbon at the left edge, and that swell then runs along it to the right, always at the
/// same speed, so you can follow each one; its light runs with it.
/// The processor only works out where the ribbons are (a small table); the graphics card (Shaders/Waves.hlsl) draws them.
/// </summary>
public sealed class WavesShape
{
    public const int Columns = 512, Rows = 8;
    /// <summary>Two rows per ribbon. First: its two edges (16 bits each). Second: the light of the beat passing there, how loud its part is, and how it is turned.</summary>
    public readonly uint[] Data = new uint[Columns * Rows];
    /// <summary>c0: width and height in dots, seconds, daylight. c1: this month's colour. c2: the three hits right now.</summary>
    public readonly Vector4[] Numbers = new Vector4[3];

    // one colour per month, January to December
    static readonly uint[] Months = { 0x9C9CA6, 0xB9A22E, 0x5E9E34, 0xC86E9E, 0x2F8F45, 0x8352AE, 0x2498AA, 0x275BC2, 0x6247AE, 0xC08026, 0x845537, 0xB83333 };

    const double Crossing = 1.5;             // seconds a beat takes from the left edge to the right one
    const int Rate = 120, Kept = 512;        // the last 4 seconds of each range, 120 values a second
    readonly float[][] light = { new float[Kept], new float[Kept], new float[Kept] }, swell = { new float[Kept], new float[Kept], new float[Kept] };
    readonly float[] soft = new float[3], softer = new float[3], round = new float[3], lastLight = new float[3], lastSwell = new float[3], lastHit = new float[3];
    static readonly double[] Roundness = { .042, .035, .021 }; // seconds, three times over: rounds a sudden hit into a swell
    double time, now;

    // where each ribbon hangs, how far it swings, how thick it is, and how far a beat lifts it (all in picture heights)
    readonly record struct Ribbon(double Y, double Swing, double Wide, double Speed, double Thick, double Lift, double Swell, double Ripple, double Ripples);
    static readonly Ribbon[] Ribbons =
    {
        new(.695, .046, 1.9, .34, .060, .200, .045, .010, 5),
        new(.520, .040, 2.7, -.41, .038, .150, .028, .007, 11),
        new(.350, .028, 3.6, .50, .016, .110, .014, .004, 26),
    };

    public void Step(double dt, Spectrum s, int width, int height, DateTime clock)
    {
        time += dt;
        int parts = Math.Max(1, (int)Math.Ceiling(dt * 60 - .1)); // small steps, so that a slow PC gets round swells too
        for (int p = 1; p <= parts; p++) Keep(dt / parts, p / (float)parts, s);
        for (int r = 0; r < 3; r++) lastHit[r] = s.Hit[r];
        double hour = clock.Hour + clock.Minute / 60.0;
        double day = 0.55 + 0.45 * Math.Clamp(Math.Sin((hour - 6) / 12 * Math.PI), 0, 1); // darker at night, brightest at midday
        uint m = Months[clock.Month - 1];
        Numbers[0] = new(width, height, (float)(time % 10000), (float)day);
        Numbers[1] = new((m >> 16 & 255) / 255f, (m >> 8 & 255) / 255f, (m & 255) / 255f, 1);
        Numbers[2] = new(s.Hit[0], s.Hit[1], s.Hit[2], s.Level);

        double aspect = width / (double)Math.Max(1, height);
        for (int r = 0; r < 3; r++) Fill(r, Ribbons[r], s.Loud[r], aspect);
    }

    /// <summary>Adds a moment of music to the history.</summary>
    void Keep(double dt, float part, Spectrum s)
    {
        double before = now;
        now += dt * Rate;
        for (int r = 0; r < 3; r++)
        {
            float ease = (float)(1 - Math.Exp(-dt / Roundness[r])), hit = lastHit[r] + (s.Hit[r] - lastHit[r]) * part;
            soft[r] += (hit - soft[r]) * ease;
            softer[r] += (soft[r] - softer[r]) * ease;
            round[r] += (softer[r] - round[r]) * ease;
            for (long i = (long)Math.Ceiling(before); i < now; i++) // evenly spaced, whatever the frame rate
            {
                float k = (float)((i - before) / (now - before));
                light[r][i % Kept] = lastLight[r] + (soft[r] - lastLight[r]) * k;
                swell[r][i % Kept] = lastSwell[r] + (round[r] - lastSwell[r]) * k;
            }
            lastLight[r] = soft[r];
            lastSwell[r] = round[r];
        }
    }

    /// <summary>What was kept when the part that is now at <paramref name="x"/> (0 left, 1 right) left the edge.</summary>
    float At(float[] p, double x)
    {
        double at = Math.Max(1, now - 2 - x * Crossing * Rate);
        long i = (long)at;
        float k = (float)(at - i);
        // a smooth curve through the kept values, so the ribbon has no corners
        float a = p[(i + Kept - 1) % Kept], b = p[i % Kept], c = p[(i + 1) % Kept], d = p[(i + 2) % Kept];
        return Math.Max(0, b + .5f * k * (c - a + k * (2 * a - 5 * b + 4 * c - d + k * (3 * (b - c) + d - a))));
    }

    void Fill(int r, Ribbon o, float loud, double aspect)
    {
        for (int c = 0; c < Columns; c++)
        {
            double x = c / (double)(Columns - 1), u = (x - .5) * aspect;
            float e = At(swell[r], x);
            double run = (time / Crossing - x) * o.Ripples * 2 * Math.PI; // steady sound: fine ripples that run along with the beats
            double middle = o.Y + o.Swing * Math.Sin(o.Wide * u + o.Speed * time + r * 2.1) + o.Swing * .42 * Math.Sin(o.Wide * 1.93 * u - o.Speed * .77 * time + 1.1 + r)
                          - o.Lift * e + o.Ripple * loud * Math.Sin(run) * (1 - e);
            double tilt = Math.Sin(1.45 * u + o.Speed * .62 * time + .9 + r * 1.7); // passes through zero where the ribbon turns over
            double side = tilt / Math.Sqrt(tilt * tilt + .03);
            double half = o.Thick * (.30 * side + .70 * tilt) + o.Swell * e * side;
            Data[r * 2 * Columns + c] = Bits(middle - half) << 8 | Bits(middle + half) >> 8 | Bits(middle + half) << 24;
            Data[(r * 2 + 1) * Columns + c] = Byte(At(light[r], x)) << 16 | Byte(loud) << 8 | Byte(.5 + .5 * tilt) | 0xFF000000;
        }
    }

    static uint Bits(double v) => (uint)Math.Clamp((v + .25) * 32767.5 + .5, 0, 65535); // -0.25 to 1.75 picture heights
    static uint Byte(double v) => (uint)Math.Clamp(v * 255 + .5, 0, 255);
}
