using System;
using System.Numerics;

namespace GlassPlayer;

/// <summary>
/// The landscape of the "Valley" visualizer, after the PS3's built-in one: a flight over a glowing surface that folds into
/// a valley in the middle, with ridges driven by the music (lows in the centre, highs outward).
/// The processor only works out a small table each frame: for 256 directions and 128 distances, how high up the picture the
/// ground reaches there and how it is lit. The graphics card (Shaders/Valley.hlsl) draws the whole picture from it.
/// </summary>
public sealed class ValleyShape
{
    public const int Columns = 256, Steps = 128;
    /// <summary>Two tables, one below the other. First: the ground's edge at this column and at the next one (16 bits each).
    /// Second: its light, how edge-on it is seen, and the last fold in front of it: how much that hides, and at which step.</summary>
    public readonly uint[] Data = new uint[Columns * Steps * 2];
    /// <summary>c0: width and height in dots, wash-out, loudness. c1..c7: the seven colours. c8: the camera's height and roll.</summary>
    public readonly Vector4[] Numbers = new Vector4[9];

    double time, flash;

    // ---- colours: sky top, haze, deep, middle, crest glow, fold rim, wash-out; all from one hue ----
    readonly Vector4[] from = Palette(220), to = Palette(220);
    double blend = 1, hue = 220;

    static Vector4 Hsv(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        var (r, g, b) = h < 60 ? (c, x, 0.0) : h < 120 ? (x, c, 0.0) : h < 180 ? (0.0, c, x) : h < 240 ? (0.0, x, c) : h < 300 ? (x, 0.0, c) : (c, 0.0, x);
        return new((float)(r + m), (float)(g + m), (float)(b + m), 1);
    }

    static Vector4[] Palette(double h) => new[]
    {
        Hsv(h + 7, .93, .47), Hsv(h - 5, .75, .90), Hsv(h + 5, .94, .37), Hsv(h - 8, .80, .85),
        Hsv(h - 30, .45, 1), Hsv(h - 35, .40, 1), Hsv(h - 5, .18, .98),
    };

    public double Hue => hue;

    /// <summary>Fades to another colour, always clearly different from the current one.</summary>
    /// <param name="random">0 to 1</param>
    public void NewColor(double random) => FadeTo((hue + 70 + random * 220) % 360);
    public void FadeTo(double h)
    {
        hue = h;
        for (int i = 0; i < 7; i++) from[i] = Numbers[i + 1];
        Palette(h).CopyTo(to, 0);
        blend = 0;
    }

    public ValleyShape() => from.CopyTo(Numbers, 1);

    // ---- the ground ----
    const float First = 0.8f, FirstGap = 0.035f, Grow = 1.0287f; // distances: close together near the camera, wider further out (Valley.hlsl has the same numbers)
    static readonly float[] Z = new float[Steps];
    readonly float[] edge = new float[Columns + 16], top = new float[Columns], before = new float[Columns], rise = new float[Columns], fold = new float[Columns], hides = new float[Columns], crest = new float[Columns], shine = new float[Columns], shown = new float[Columns], last1 = new float[Columns], last2 = new float[Columns], music = new float[Columns], dir = new float[Columns], across = new float[Columns];
    readonly float[] ridges = new float[32 * 8];
    double dirFor;

    static ValleyShape()
    {
        double z = First, gap = FirstGap;
        for (int k = 0; k < Steps; k++, z += gap, gap *= Grow) Z[k] = (float)z;
    }

    const double Turn = 2 * Math.PI;
    static float Wrap(double a) => (float)(a - Turn * Math.Floor(a / Turn)); // small angles keep their precision however long it runs

    static readonly Vector<float> PerTurn = new(1 / (float)Turn), HalfOne = new(.5f), Eight = new(8f), Sixteen = new(16f), Fine = new(.225f);
    /// <summary>A sine for many values at once (off by at most 0.001).</summary>
    internal static Vector<float> Sin(Vector<float> a)
    {
        var u = a * PerTurn;
        u -= Vector.Floor(u + HalfOne);
        var y = u * (Eight - Sixteen * Vector.Abs(u));
        return y + Fine * (y * Vector.Abs(y) - y);
    }
    /// <summary>e to the power of -a for many values at once, close enough for a soft bump.</summary>
    static Vector<float> Bump(Vector<float> a)
    {
        var x = Vector<float>.One + a / new Vector<float>(16);
        x *= x; x *= x; x *= x; x *= x;
        return Vector<float>.One / x;
    }

    /// <param name="aspect">width / height of the picture</param>
    public void Step(double dt, Spectrum s, int width, int height)
    {
        time += dt * (0.55 + s.Mid * 1.4);
        double target = Math.Clamp((s.Level - 0.3) * 1.6, 0, 0.65); // loud passages wash the scene out toward white
        flash += (target - flash) * Math.Min(1, dt * (target > flash ? 6 : 1.5));
        if (blend < 1)
        {
            blend = Math.Min(1, blend + dt / 3);
            float k = (float)(blend * blend * (3 - 2 * blend));
            for (int i = 0; i < 7; i++) Numbers[i + 1] = Vector4.Lerp(from[i], to[i], k);
        }
        Numbers[0] = new(width, height, (float)flash, s.Level);
        Fill(s, width / (double)Math.Max(1, height));
    }

    void Fill(Spectrum s, double aspect)
    {
        int n = Vector<float>.Count;
        if (dirFor != aspect)
        {
            dirFor = aspect;
            for (int c = 0; c < Columns; c++) dir[c] = (float)((across[c] = c / (float)(Columns - 1) - .5f) * aspect * 1.0688);
        }
        double camera = 2.6 + 0.35 * Math.Sin(time * 0.17) + s.Bass * 0.35;   // bobs, lifted by the bass
        double drift = 1.3 * Math.Sin(time * 0.11);                          // glides from side to side over the valley
        double roll = 0.07 * Math.Sin(time * 0.09 + 1);                      // rolls gently as it turns
        var bank = new Vector<float>((float)roll);
        Numbers[8] = new((float)camera, (float)roll, 0, 0);
        const float horizon = .30f, focal = .95f;
        double flow = time * 1.5;                                            // the surface flows slowly toward the camera
        double amp = 0.5 + s.Bass;
        Vector<float> w1 = new((float)(.4 * amp)), w2 = new((float)(.6 * amp)), valley = new((float)(1.5 + s.Bass * 1.3));
        double lips = 1.0 + s.Level * 1.6;
        float glow = .6f + s.Level;
        for (int i = 0; i < ridges.Length; i++) // the spectrum as one smooth curve: any corner in it would show as a crease in the ground
        {
            float at = i / 8f, t = at - (int)at;
            float B(int b) => s.Bands[Math.Clamp((int)at + b, 0, 31)];
            ridges[i] = ((1 - t) * (1 - t) * (1 - t) * B(-1) + (3 * t * t * t - 6 * t * t + 4) * B(0) + (-3 * t * t * t + 3 * t * t + 3 * t + 1) * B(1) + t * t * t * B(2)) * (1.1f / 6);
        }
        Array.Fill(top, 1.75f);
        Array.Clear(rise);
        Array.Clear(fold);
        Array.Clear(hides);
        Array.Clear(shown);
        Array.Clear(shine);
        Array.Fill(crest, 1.75f);

        for (int k = 0; k < Steps; k++)
        {
            float z = Z[k], shift = (float)(drift * Math.Min(1, z / 6)), gap = k == 0 ? 1 : z - Z[k - 1], fade = MathF.Exp(-z / 9);
            for (int c = 0; c < Columns; c++)
            {
                // the music lifts the ground, lows in the middle and highs toward the sides, in long smooth shapes
                float at = Math.Min(ridges.Length - 1.01f, Math.Abs(dir[c] * z + shift) * (1.6f * 8));
                int i = (int)at;
                music[c] = (ridges[i] + (ridges[i + 1] - ridges[i]) * (at - i)) * fade;
            }
            double zz = z + flow;
            Vector<float> a1 = new(Wrap(zz * .42)), a2 = new(Wrap(zz * .19 + time * .5)), a3 = new(Wrap(zz * .09 + time * .22)), a5 = new(Wrap(zz * .6));
            var lip = new Vector<float>((float)(lips * (.75 + .25 * Math.Sin(zz * .3 + time))));
            Vector<float> vz = new(z), vs = new(shift), cam = new((float)camera), perGap = new(k == 0 ? 0 : 1 / gap), scale = new(focal / z), nearer = new(Math.Max(0, k - 1));
            float edgeZ = Z[Math.Max(0, k - 1)];
            Vector<float> peek = new(1080 / 16f), reach = new(Math.Clamp((edgeZ - 1.5f) / 3, 0, 1) * (1 - Math.Min(1, edgeZ / 34)));
            for (int c = 0; c < Columns; c += n)
            {
                var x = new Vector<float>(dir, c) * vz + vs;
                var ax = Vector.Abs(x);
                var side = ax - new Vector<float>(2.6f);
                var h = Sin(x * new Vector<float>(.22f) + a1) * w1 + Sin(a2 - x * new Vector<float>(.40f)) * w2 + Sin(x * new Vector<float>(.15f) + a3) * new Vector<float>(.9f)
                      - valley * Bump(x * x / new Vector<float>(3.2f)) + lip * Bump(side * side / new Vector<float>(2.4f))
                      + new Vector<float>(music, c) * Sin(a5 + ax * HalfOne);
                // how steeply the ground rises away from us lights the crests; smoothed, for silky light instead of stripes
                var slope = (h - new Vector<float>(before, c)) * perGap;
                h.CopyTo(before, c);
                var up = new Vector<float>(rise, c);
                up += (slope * new Vector<float>(.35f) - up) * new Vector<float>(.25f);
                up.CopyTo(rise, c);
                // where it lands in the picture (0 top, 1 bottom), and whether nearer ground hides it
                var y = new Vector<float>(horizon) + new Vector<float>(across, c) * bank + (cam - h) * scale;
                var old = new Vector<float>(top, c);
                var visible = Vector.ConditionalSelect(Vector.LessThan(y, old), Vector<float>.One, Vector<float>.Zero);
                // a fold starts where the ground drops out of sight: the ridge's real top lies between two steps, so follow
                // the curve through the last three; then remember where that edge is and how many steps it hides
                var starts = (Vector<float>.One - visible) * new Vector<float>(shown, c);
                var isEdge = Vector.GreaterThan(starts, HalfOne);
                visible.CopyTo(shown, c);
                Vector<float> y1 = new(last1, c), y2 = new(last2, c), bend = Vector.Max(y2 - y1 - y1 + y, new Vector<float>(1e-5f)), lean = y - y2;
                y1.CopyTo(last2, c);
                y.CopyTo(last1, c);
                var ridge = y1 - Vector.Min(lean * lean / bend, bend) / Eight;
                old = Vector.ConditionalSelect(isEdge, ridge, old);
                Vector.ConditionalSelect(isEdge, ridge, new Vector<float>(edge, c)).CopyTo(edge, c);
                // how much light it throws over its edge: little when very near or far away, and none while it only just peeks out
                var lastCrest = new Vector<float>(crest, c);
                Vector.ConditionalSelect(isEdge, Clamp((lastCrest - ridge) * peek) * reach, new Vector<float>(shine, c)).CopyTo(shine, c);
                Vector.ConditionalSelect(isEdge, ridge, lastCrest).CopyTo(crest, c);
                Vector.Min(y, old).CopyTo(top, c);
                var at = Vector.ConditionalSelect(isEdge, nearer, new Vector<float>(fold, c));
                at.CopyTo(fold, c);
                var hidden = new Vector<float>(hides, c) * (Vector<float>.One - starts) + (Vector<float>.One - visible);
                hidden.CopyTo(hides, c);

                var lit = Vector.Max(up, Vector<float>.Zero) * new Vector<float>(1.5f);
                var light = lit / Vector.SquareRoot(Vector<float>.One + lit * lit) * new Vector<float>(glow / 2); // never quite reaches its limit, so no slope goes flat
                var steep = Vector.Max(Vector<float>.Zero, slope - (h - cam) / vz) * new Vector<float>(5);
                var edgeOn = Vector<float>.One / (Vector<float>.One + steep * steep);
                var texel = Byte(Clamp((hidden - Vector<float>.One) / Eight) * new Vector<float>(shine, c)) | (Byte(edgeOn) << 8) | (Byte(light) << 16) | (Vector.ConvertToInt32(at) << 24);
                Vector.AsVectorUInt32(texel).CopyTo(Data, (Steps + k) * Columns + c);
                if (k == 0) continue;
                int nearerRow = (Steps + k - 1) * Columns + c; // right at its edge a ridge is seen fully edge-on, which no step hits exactly
                (new Vector<uint>(Data, nearerRow) | (Vector.AsVectorUInt32(isEdge) & new Vector<uint>(0xFF00))).CopyTo(Data, nearerRow);
            }
            if (k > 0) Pack(k - 1);
            top.CopyTo(edge, 0);
        }
        Pack(Steps - 1);
    }

    /// <summary>Writes a row of the first table: red and green hold the edge at a column, blue and alpha the one at the next column.</summary>
    void Pack(int row)
    {
        edge[Columns] = edge[Columns - 1];
        Vector<float> shift = new(.25f), scale = new(32767.5f), most = new(65535f);
        for (int c = 0; c < Columns; c += Vector<float>.Count)
        {
            var q0 = Vector.AsVectorUInt32(Vector.ConvertToInt32(Vector.Min(Vector.Max((new Vector<float>(edge, c) + shift) * scale, Vector<float>.Zero), most) + HalfOne));
            var q1 = Vector.AsVectorUInt32(Vector.ConvertToInt32(Vector.Min(Vector.Max((new Vector<float>(edge, c + 1) + shift) * scale, Vector<float>.Zero), most) + HalfOne));
            ((q0 << 8) | (q1 >> 8) | (q1 << 24)).CopyTo(Data, row * Columns + c);
        }
    }

    static Vector<float> Clamp(Vector<float> v) => Vector.Min(Vector.Max(v, Vector<float>.Zero), Vector<float>.One);
    static Vector<int> Byte(Vector<float> v) => Vector.ConvertToInt32(v * new Vector<float>(255) + HalfOne);
}
