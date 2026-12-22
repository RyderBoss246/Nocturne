using System;
using System.Collections.Generic;

namespace GlassPlayer;

/// <summary>How the ASCII background looks (Settings > appearance).</summary>
public sealed class AsciiLook
{
    public string Style = "Drift", Chars = "Classic", Colour = "Accent";
    /// <summary>Width of a character in WPF units; it is twice as high.</summary>
    public double Size = 8;
    public double Light = .6, Speed = 1;
    public bool Music = true;
}

/// <summary>The characters the ASCII art can use, and the sets you can pick from, each from empty to full.</summary>
static class AsciiGlyphs
{
    /// <summary>Drawn by hand rather than from a font, so they fit a cell exactly: growing dots, then a block without a gap below.</summary>
    public const char Dot = '\uE000';
    const string Kana = "ｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝ";
    public static readonly string All = Build();
    static readonly Dictionary<char, byte> Index = Map();

    static string Build()
    {
        var s = new System.Text.StringBuilder(" ");
        for (char c = '!'; c <= '~'; c++) s.Append(c);
        return s.Append("░▒▓█▄▀━┃┏┓┗┛⠁⠃⠇⡇⣇⣧⣷⣿").Append("\uE000\uE001\uE002\uE003\uE004\uE005\uE006").Append(Kana).ToString();
    }
    static Dictionary<char, byte> Map() { var d = new Dictionary<char, byte>(); for (int i = 0; i < All.Length; i++) d[All[i]] = (byte)i; return d; }

    public static byte Of(char c) => Index.TryGetValue(c, out var i) ? i : (byte)0;
    static byte[] Of(string s) => Array.ConvertAll(s.ToCharArray(), Of);

    public static readonly string[] Sets = { "Classic", "Blocks", "Dots", "Braille", "Binary" };
    static readonly byte[] Classic = Of(" .`:-=+*#%@"), Blocks = Of(" ░▒▓\uE006"), Dots = Of(" \uE000\uE001\uE002\uE003\uE004\uE005"), Braille = Of(" ⠁⠃⠇⡇⣇⣧⣷⣿"), Binary = Of(" 01");
    public static byte[] Set(string name) => name switch { "Blocks" => Blocks, "Dots" => Dots, "Braille" => Braille, "Binary" => Binary, _ => Classic };
    public static readonly byte[] Code = Of(Kana + "0123456789:.=*+<>"), Figures = Of("0123456789:.=*+<>#%&");
}

/// <summary>
/// The animated ASCII scenes. For every picture it fills a small grid, one entry per character: which one, and its colour.
/// The graphics card (Shaders/Ascii.hlsl) draws it from there.
/// </summary>
sealed class AsciiArt
{
    /// <summary>The styles you can pick, with what they show.</summary>
    public static readonly (string Name, string What)[] Styles =
    {
        ("Drift", "Slow drifting clouds with a wave that rises with the bass"),
        ("Rain", "Falling code; each column brightens with its part of the music"),
        ("Night", "Stars and a moon over a city whose lights follow the music"),
        ("Ocean", "Rolling waves under the moon"),
        ("Fire", "Flames that leap with the bass"),
        ("Lava", "Slow blobs, like a lava lamp"),
        ("Donut", "The classic spinning donut"),
        ("Pipes", "Pipes that grow across the window, like the old screensaver"),
        ("Bonsai", "Little trees that grow anew with every song"),
        ("Cover", "The song's cover, drawn in characters"),
    };

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    /// <summary>Blue, green, red, and in the highest byte which character.</summary>
    public uint[] Cells = Array.Empty<uint>();

    readonly Random rng;
    AsciiLook look = new();
    byte[] set = AsciiGlyphs.Set("Classic");
    (float R, float G, float B) accent;
    double t;
    string made = "";
    int songs = -1;
    static readonly Spectrum Silence = new();

    /// <summary>The song's cover: 64 x 64 dots, blue green red. Null while there is none.</summary>
    public static byte[]? CoverDots { get; private set; }
    static int coverSong;
    public const int CoverSize = 64;
    public static void SetCover(byte[]? dots) { CoverDots = dots; coverSong++; }

    public AsciiArt(int seed = 0) => rng = seed == 0 ? new Random() : new Random(seed);

    public void Resize(int cols, int rows)
    {
        if (cols == Cols && rows == Rows) return;
        (Cols, Rows) = (cols, rows);
        Cells = new uint[cols * rows];
        made = "";
    }

    public void Step(double dt, Spectrum sound, AsciiLook l, byte r, byte g, byte b)
    {
        look = l;
        set = AsciiGlyphs.Set(l.Chars);
        accent = (r, g, b);
        dt *= l.Speed;
        var a = l.Music ? sound : Silence;
        t += dt * (1 + a.Mid * .8);
        bool fresh = made != l.Style;
        if (songs != coverSong) { songs = coverSong; if (l.Style is "Bonsai" or "Pipes") fresh = true; } // a new song, a new tree
        made = l.Style;
        Array.Clear(Cells);
        switch (l.Style)
        {
            case "Rain": Rain(dt, a, fresh); break;
            case "Night": Night(dt, a, fresh); break;
            case "Ocean": Ocean(a); break;
            case "Fire": Fire(dt, a, fresh); break;
            case "Lava": Lava(a); break;
            case "Donut": Donut(a, fresh); break;
            case "Pipes": Pipes(dt, a, fresh); break;
            case "Bonsai": Bonsai(dt, a, fresh); break;
            case "Cover": Cover(dt, a, fresh); break;
            default: Drift(a); break;
        }
    }

    // ---- putting characters down ----

    /// <param name="light">0 to 1</param>
    /// <param name="tint">0 grey, 1 your colour, 2 nearly white</param>
    void Put(int c, int r, byte glyph, float light, float tint)
    {
        if ((uint)c >= (uint)Cols || (uint)r >= (uint)Rows) return;
        var (hr, hg, hb) = Hue(c, r);
        if (tint < 1) { hr = 138 + (hr - 138) * tint; hg = 138 + (hg - 138) * tint; hb = 150 + (hb - 150) * tint; }
        else if (tint > 1) { float w = (tint - 1) * .75f; hr += (255 - hr) * w; hg += (255 - hg) * w; hb += (255 - hb) * w; }
        float k = Math.Clamp(light, 0, 1) * (float)look.Light;
        Cells[r * Cols + c] = (uint)glyph << 24 | (uint)(hr * k) << 16 | (uint)(hg * k) << 8 | (uint)(hb * k);
    }

    (float R, float G, float B) Hue(int c, int r)
    {
        switch (look.Colour)
        {
            case "Grey": return (205, 205, 214);
            case "Rainbow":
                double h = (c / (double)Cols * .7 + r / (double)Rows * .25 + t * .02) * 6;
                float F(double shift) => (float)(255 * Math.Clamp(Math.Abs((h + shift) % 6 - 3) - 1, .12, 1));
                return (F(0), F(4), F(2));
            case "Cover" when CoverDots is { } p:
                int i = (Math.Min(CoverSize - 1, r * CoverSize / Rows) * CoverSize + Math.Min(CoverSize - 1, c * CoverSize / Cols)) * 4;
                float most = Math.Max(1, (int)Math.Max(p[i], Math.Max(p[i + 1], p[i + 2]))), up = Math.Max(1, 190 / most); // dark covers too
                return (p[i + 2] * up, p[i + 1] * up, p[i] * up);
            default: return accent;
        }
    }

    /// <summary>A character as full as <paramref name="v"/> (0 to 1), from the set you picked.</summary>
    void Shade(int c, int r, double v, float tint)
    {
        if (v <= .02) return;
        v = Math.Min(v, 1);
        int i;
        if (set.Length == 3) i = 1 + (Hash(c, r, 0) & 1); // ones and zeros: only their light tells
        else i = Math.Clamp((int)(v * (set.Length - 1) + .6), 1, set.Length - 1);
        Put(c, r, set[i], (float)(.22 + .78 * v), tint);
    }

    static int Hash(int a, int b, int c)
    {
        uint h = (uint)(a * 374761393 + b * 668265263 + c * 1442695041);
        h = (h ^ h >> 13) * 1274126177;
        return (int)((h ^ h >> 16) & 0x7FFFFFFF);
    }
    static double Rnd(int a, int b, int c) => Hash(a, b, c) % 10007 / 10007.0;

    /// <summary>The strip of bars under the controls.</summary>
    public void Bars(Spectrum a, byte red, byte green, byte blue)
    {
        Array.Clear(Cells);
        uint your = (uint)(red << 16 | green << 8 | blue);
        for (int c = 0, bars = Math.Max(1, (Cols + 2) / 3); c < Cols; c++)
        {
            if (c % 3 == 2) continue; // gaps between bars
            double high = Math.Clamp(a.Bands[Math.Min(31, c / 3 * 32 / bars)] * 1.5, 0, 1) * Rows;
            int full = (int)high;
            for (int k = 0; k < Rows; k++)
            {
                var (glyph, colour) = k < full ? (k == full - 1 ? ('▓', your) : ('█', 0xC8C8D0u)) : k == full && high - full > .4 ? ('▄', your) : k == 0 ? ('_', 0x2E2E32u) : (' ', 0u);
                Cells[(Rows - 1 - k) * Cols + c] = (uint)AsciiGlyphs.Of(glyph) << 24 | colour;
            }
        }
    }

    // ---- the scenes ----

    void Drift(Spectrum a)
    {
        double s = t * .5;
        for (int c = 0; c < Cols; c++)
        {
            double sx = Math.Sin(c * .07 + s * .6), y0 = Rows * .62 + Math.Sin(c * .06 + s) * Rows * (.10 + a.Bass * .12), wide = 6 + a.Level * 20;
            for (int r = 0; r < Rows; r++)
            {
                double d = r - y0, band = d * d > wide * 6 ? 0 : Math.Exp(-d * d / wide);
                double plasma = .5 + .5 * sx * Math.Cos(r * .13 - s * .35) * Math.Sin((c + r) * .03 + s * .2);
                double v = plasma * .35 + band * (.55 + a.Level);
                if (v <= .18) continue;
                Shade(c, r, v * .96, band > .3 ? (float)Math.Min(1.25, band * (.9 + a.Bass)) : 0);
            }
        }
    }

    double[] drop = Array.Empty<double>(), fall = Array.Empty<double>();
    void Rain(double dt, Spectrum a, bool fresh)
    {
        if (fresh || drop.Length != Cols)
        {
            (drop, fall) = (new double[Cols], new double[Cols]);
            for (int c = 0; c < Cols; c++) { drop[c] = rng.NextDouble() * Rows * 2.2 - Rows * .6; fall[c] = 5 + rng.NextDouble() * 11; }
        }
        var signs = look.Chars == "Classic" ? (AsciiCanvas.HasKana ? AsciiGlyphs.Code : AsciiGlyphs.Figures) : set;
        for (int c = 0; c < Cols; c++)
        {
            double loud = a.Bands[c * 32 / Cols], tail = Rows * (.25 + .45 * Rnd(c, 7, 1));
            drop[c] += dt * fall[c] * (1 + a.Bass * .8);
            if (drop[c] - tail > Rows) { drop[c] = -rng.NextDouble() * Rows * .5; fall[c] = 5 + rng.NextDouble() * 11; }
            int head = (int)Math.Floor(drop[c]);
            for (int r = Math.Max(0, (int)(head - tail)); r <= Math.Min(head, Rows - 1); r++)
            {
                double v = 1 - (head - r) / tail;
                int i = Hash(c, r, (int)(t * (r == head ? 9 : .6) + Rnd(c, r, 3) * 9)) % (signs.Length - (signs == set ? 1 : 0)) + (signs == set ? 1 : 0);
                Put(c, r, signs[i], (float)(r == head ? 1 : v * v * (.55 + .6 * loud)), r == head ? 1.8f : 1);
            }
        }
    }

    double shoot = -1, shootX, shootY;
    void Moon(int cx, int cy, double radius, bool crescent)
    {
        for (int r = (int)(cy - radius); r <= cy + radius; r++)
            for (int c = (int)(cx - radius * 2); c <= cx + radius * 2; c++)
            {
                double x = (c - cx) / 2.0, y = r - cy, d = Math.Sqrt(x * x + y * y);
                if (d > radius || r < 0) continue;
                double cut = crescent ? Math.Sqrt((x + radius * .55) * (x + radius * .55) + (y + radius * .2) * (y + radius * .2)) : 99;
                if (cut < radius * .92) continue;
                Shade(c, r, .78 + .22 * (x + radius) / (2 * radius) - .16 * Rnd(c / 3, r / 2, 5), 1.6f);
            }
    }

    void Stars(int below, Spectrum a, int seed)
    {
        for (int i = 0, n = Cols * below / 42; i < n; i++)
        {
            int c = Hash(i, seed, 1) % Cols, r = Hash(i, seed, 2) % Math.Max(1, below);
            double size = Rnd(i, seed, 3), blink = .55 + .45 * Math.Sin(t * (.6 + size * 2) + i * 1.7);
            Put(c, r, AsciiGlyphs.Of(size > .93 ? '*' : size > .7 ? '+' : '.'), (float)(blink * (.3 + .5 * size + .5 * a.Treble)), size > .85 ? 1.4f : .35f);
        }
    }

    void Night(double dt, Spectrum a, bool fresh)
    {
        Stars((int)(Rows * .8), a, 1);
        Moon((int)(Cols * .84), (int)(Rows * .2), Math.Max(2.5, Rows * .095), true);
        if (shoot < 0 && (a.Hit[0] > .7 || rng.NextDouble() < dt * .05)) { shoot = 0; shootX = rng.NextDouble() * Cols * .8; shootY = rng.NextDouble() * Rows * .3; }
        if (shoot >= 0)
        {
            shoot += dt * 1.4;
            for (int i = 0; i < 16; i++) Put((int)(shootX + shoot * 46 - i * 1.6), (int)(shootY + shoot * 9 - i * .31), AsciiGlyphs.Of(i == 0 ? '*' : i < 6 ? '=' : '-'), (float)((1 - i / 16.0) * (1 - shoot)), 1.6f);
            if (shoot >= 1) shoot = -1;
        }
        // a skyline: every building stands for one band of the music, and its windows light up from the ground
        int at = 0, n = 0;
        while (at < Cols)
        {
            int wide = 7 + Hash(n, 5, 1) % 9, high = Math.Max(3, (int)(Rows * (.10 + .26 * Rnd(n, 5, 2))));
            double loud = a.Bands[Math.Min(31, at * 32 / Cols)];
            for (int c = at; c < Math.Min(Cols, at + wide); c++)
                for (int k = 0; k < high; k++)
                {
                    int r = Rows - 1 - k;
                    bool wall = c == at || c == at + wide - 1, roof = k == high - 1;
                    if (wall || roof) { Put(c, r, AsciiGlyphs.Of(roof ? (wall ? '.' : '_') : '|'), .32f, .25f); continue; }
                    Cells[r * Cols + c] = 0; // buildings hide the stars
                    if ((c - at) % 2 == 1 || k % 2 == 0) continue;
                    bool lit = Rnd(c + n * 31, k, (int)(t * .05 + Rnd(c, k, 8))) > .62;
                    double music = Math.Clamp(loud * 1.6 * high - k, 0, 1);
                    if (lit || music > 0) Put(c, r, AsciiGlyphs.Of('#'), (float)Math.Max(lit ? .42 : 0, music * .95), 1.15f);
                }
            if (Hash(n, 5, 3) % 4 == 0) for (int k = 0; k < 3; k++) Put(at + wide / 2, Rows - 1 - high - k, AsciiGlyphs.Of(k == 2 ? '*' : '|'), k == 2 ? (float)(.4 + .5 * Math.Sin(t * 2 + n)) : .32f, k == 2 ? 1 : .25f);
            at += wide + 1 + Hash(n, 5, 4) % 3;
            n++;
        }
    }

    void Ocean(Spectrum a)
    {
        int horizon = (int)(Rows * .40), mx = (int)(Cols * .72);
        Stars(horizon, a, 2);
        Moon(mx, (int)(Rows * .20), Math.Max(2.5, Rows * .085), false);
        double swell = .5 + a.Bass * 1.3;
        for (int r = horizon; r < Rows; r++)
        {
            double near = (r - horizon + 1) / (double)(Rows - horizon), z = 1 / (near * .9 + .1);
            for (int c = 0; c < Cols; c++)
            {
                double x = (c - Cols * .5) * z * .055;
                double w = Math.Sin(x * 1.1 + t * .8 + z * 1.6) + .6 * Math.Sin(x * 2.3 - t * 1.1 + z * 3.1) * swell + .4 * Math.Sin(z * 5.2 - t * 1.9 + x * .4);
                double path = Math.Exp(-Math.Pow((c - mx) / (4 + near * Cols * .10), 2)); // moonlight on the water
                double v = .16 + .20 * w + .1 * near;
                double glint = path * Math.Max(0, Math.Sin(x * 6 + t * 2.4) * Math.Sin(z * 9 - t * 1.7) + .35) * .8;
                double foam = w > 1.25 ? (w - 1.25) * .8 * near : 0;
                Shade(c, r, Math.Clamp(v, .0, .55) + glint + foam, (float)Math.Min(1.7, .75 + glint * 1.1 + foam * 1.2));
            }
        }
    }

    float[] heat = Array.Empty<float>();
    double burn;
    void Fire(double dt, Spectrum a, bool fresh)
    {
        if (fresh || heat.Length != Cols * (Rows + 1)) { heat = new float[Cols * (Rows + 1)]; burn = 4; }
        burn = Math.Min(burn + dt * 18, 90); // the same flames at any frame rate
        float cool = 1.9f / Rows;
        for (; burn >= 1; burn--)
        {
            for (int c = 0; c < Cols; c++)
            {
                double bed = .5 + .5 * Math.Sin(c * .09 + t * .7) * Math.Sin(c * .031 - t * .4);
                heat[Rows * Cols + c] = (float)Math.Min(1.25, .52 + .3 * bed + a.Bass * .5 + a.Bands[c * 32 / Cols] * .25);
            }
            for (int r = 0; r < Rows; r++)
                for (int c = 0; c < Cols; c++)
                {
                    int k = rng.Next(1 << 16), from = Math.Clamp(c + (k & 3) - 1 - (k >> 2 & 1), 0, Cols - 1);
                    heat[r * Cols + c] = Math.Max(0, heat[(r + 1) * Cols + from] - (k >> 3 & 255) / 255f * cool * 2);
                }
        }
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++) { float v = heat[r * Cols + c]; if (v > .06f) Shade(c, r, v, .55f + Math.Min(1.1f, v * v * 1.1f)); }
    }

    void Lava(Spectrum a)
    {
        const int n = 8;
        Span<double> x = stackalloc double[n], y = stackalloc double[n], s = stackalloc double[n];
        double aspect = Cols * .5 / Rows;
        for (int i = 0; i < n; i++)
        {
            x[i] = aspect * (.5 + .46 * Math.Sin(t * (.05 + .013 * i) + i * 2.4));
            y[i] = .5 + .52 * Math.Sin(t * (.11 + .021 * (i * 3 % 5)) + i * 1.3);
            s[i] = (.012 + .008 * Rnd(i, 3, 3)) * (1 + a.Bass * (i % 2 == 0 ? .9 : .3));
        }
        for (int r = 0; r < Rows; r++)
            for (int c = 0; c < Cols; c++)
            {
                double px = (c + .5) * .5 / Rows, py = (r + .5) / Rows, f = 0;
                for (int i = 0; i < n; i++) { double dx = px - x[i], dy = py - y[i]; f += s[i] / (dx * dx + dy * dy + .002); }
                if (f < .55) continue;
                double edge = f < 1 ? (f - .55) / .45 * .28 : Math.Min(1, .5 + (f - 1) * .30);
                Shade(c, r, edge, f < 1 ? .5f : (float)Math.Min(1.7, 1 + (f - 1) * .22));
            }
    }

    float[] depth = Array.Empty<float>();
    void Donut(Spectrum a, bool fresh)
    {
        if (fresh || depth.Length != Cells.Length) depth = new float[Cells.Length];
        Array.Clear(depth);
        double A = t * .55, B = t * .28, size = Rows * .52 * (1 + a.Bass * .16), sa = Math.Sin(A), ca = Math.Cos(A), sb = Math.Sin(B), cb = Math.Cos(B);
        double stepV = Math.Min(.07, 1.5 / size), stepU = Math.Min(.025, .55 / size);
        for (double v = 0; v < Math.PI * 2; v += stepV)
        {
            double cv = Math.Cos(v), sv = Math.Sin(v), ring = 2 + cv;
            for (double u = 0; u < Math.PI * 2; u += stepU)
            {
                double cu = Math.Cos(u), su = Math.Sin(u);
                double x = ring * (cb * cu + sa * sb * su) - sv * ca * sb, y = ring * (sb * cu - sa * cb * su) + sv * ca * cb;
                float z = (float)(1 / (5 + ca * ring * su + sv * sa));
                int c = (int)(Cols * .5 + size * 2 * z * x), r = (int)(Rows * .5 - size * z * y);
                if ((uint)c >= (uint)Cols || (uint)r >= (uint)Rows || z <= depth[r * Cols + c]) continue;
                depth[r * Cols + c] = z;
                double l = cu * cv * sb - ca * cv * su - sa * sv + cb * (ca * sv - cv * sa * su);
                Shade(c, r, .16 + Math.Max(0, l) * .6, (float)(.7 + Math.Max(0, l) * .7));
            }
        }
    }

    // things that stay once they are drawn (pipes, trees)
    byte[] kept = Array.Empty<byte>();
    float[] keptTint = Array.Empty<float>(), keptLight = Array.Empty<float>();
    double grow, fade;
    void Keep(int c, int r, char g, float light, float tint)
    {
        if ((uint)c >= (uint)Cols || (uint)r >= (uint)Rows) return;
        int i = r * Cols + c;
        (kept[i], keptLight[i], keptTint[i]) = (AsciiGlyphs.Of(g), light, tint);
    }
    void ClearKept() { kept = new byte[Cells.Length]; keptTint = new float[Cells.Length]; keptLight = new float[Cells.Length]; fade = 1; grow = 0; }

    sealed class Pipe { public int X, Y, Way; public float Tint; }
    readonly List<Pipe> pipes = new();
    int laid;
    static readonly (int X, int Y)[] Ways = { (1, 0), (0, 1), (-1, 0), (0, -1) };
    void Pipes(double dt, Spectrum a, bool fresh)
    {
        if (fresh || kept.Length != Cells.Length || fade <= 0)
        {
            ClearKept();
            pipes.Clear();
            laid = 0;
            for (int i = 0; i < Math.Max(4, Cols / 26); i++) pipes.Add(new Pipe { X = rng.Next(Cols), Y = rng.Next(Rows), Way = rng.Next(4), Tint = (i % 4) switch { 0 => 1, 1 => .15f, 2 => 1.6f, _ => .6f } });
        }
        bool full = laid > Cells.Length * .38;
        if (full) fade -= dt * .5;
        else grow = Math.Min(grow + dt * (14 + a.Level * 26), 40);
        for (; grow >= 1; grow--)
            foreach (var p in pipes)
            {
                int was = p.Way;
                if (rng.NextDouble() < (was % 2 == 0 ? .09 : .16)) p.Way = (was + (rng.Next(2) == 0 ? 1 : 3)) % 4;
                Keep(p.X, p.Y, was == p.Way ? (was % 2 == 0 ? '━' : '┃') : (was, p.Way) switch { (0, 1) or (3, 2) => '┓', (0, 3) or (1, 2) => '┛', (2, 1) or (3, 0) => '┏', _ => '┗' }, 1, p.Tint);
                laid++;
                p.X = (p.X + Ways[p.Way].X + Cols) % Cols;
                p.Y = (p.Y + Ways[p.Way].Y + Rows) % Rows;
            }
        for (int i = 0; i < kept.Length; i++)
            if (kept[i] != 0)
            {
                keptLight[i] = Math.Max(.42f, keptLight[i] - (float)dt * .5f); // new pieces shine
                Put(i % Cols, i / Cols, kept[i], keptLight[i] * (float)Math.Max(0, fade) * (.85f + a.Bass * .4f), keptTint[i]);
            }
        foreach (var p in pipes) if (!full) Put(p.X, p.Y, AsciiGlyphs.Of('█'), 1, 1.7f);
    }

    sealed class Shoot { public double X, Y; public int Life, Age, Kind, Lean; } // kind 0 trunk, 1 left branch, 2 right branch, 3 dying: leaves
    readonly List<Shoot> shoots = new();
    double rest;
    void Bonsai(double dt, Spectrum a, bool fresh)
    {
        if (fresh || kept.Length != Cells.Length || fade <= 0)
        {
            ClearKept();
            shoots.Clear();
            rest = 0;
            int life = Math.Max(12, (int)(Rows * .72));
            foreach (double x in Cols * .5 / Rows < 1.2 ? new[] { .5 } : new[] { .15, .5, .85 })
            {
                int cx = (int)(Cols * x), y = Rows - 4;
                shoots.Add(new Shoot { X = cx, Y = y, Life = life, Kind = 0 });
                string pot = "(_________________)", foot = "\\_______________/";
                for (int i = -13; i <= 13; i++) Keep(cx + i, Rows - 3, Math.Abs(i) > 9 ? '.' : i is > -4 and < 4 ? '~' : '_', .5f, .2f);
                for (int i = 0; i < pot.Length; i++) Keep(cx - pot.Length / 2 + i, Rows - 2, pot[i], .6f, .25f);
                for (int i = 0; i < foot.Length; i++) Keep(cx - foot.Length / 2 + i, Rows - 1, foot[i], .6f, .25f);
            }
        }
        grow = Math.Min(grow + dt * (6 + a.Level * 12), 30);
        for (; grow >= 1; grow--)
            for (int i = shoots.Count - 1; i >= 0; i--) if (!Grow(shoots[i])) shoots.RemoveAt(i);
        if (shoots.Count == 0 && (rest += dt) > 45) fade -= dt * .4; // stands a while, then a new one
        for (int i = 0; i < kept.Length; i++)
        {
            if (kept[i] == 0) continue;
            bool leaf = keptTint[i] >= 1;
            double rustle = leaf ? .72 + .2 * Math.Sin(t * 1.6 + i * 2.1) + a.Treble * .5 * Rnd(i, 1, (int)(t * 5)) + a.Bass * .15 : 1;
            Put(i % Cols, i / Cols, kept[i], (float)(keptLight[i] * rustle * Math.Max(0, fade)), keptTint[i]);
        }
    }

    bool Grow(Shoot s)
    {
        if (s.Life-- <= 0) return false;
        s.Age++;
        double dx, dy;
        int die = rng.Next(10);
        switch (s.Kind)
        {
            case 0:
                if (s.Age % 7 == 0) s.Lean = rng.Next(-1, 2);
                (dx, dy) = (s.Lean * 1.1 + rng.Next(-1, 2) * .6, die < 6 ? -1 : 0);
                if (s.Life < 5) s.Kind = 3;
                else if (s.Age > 5 && s.Age % 4 == 0) shoots.Add(new Shoot { X = s.X, Y = s.Y, Life = 6 + s.Life / 2 + rng.Next(5), Kind = rng.Next(2) == 0 ? 1 : 2 });
                break;
            case 1: (dx, dy) = (-(die < 7 ? 1.6 : .4), die < 3 ? -1 : die == 9 ? 1 : 0); break;
            case 2: (dx, dy) = (die < 7 ? 1.6 : .4, die < 3 ? -1 : die == 9 ? 1 : 0); break;
            default: (dx, dy) = (rng.Next(-3, 4), rng.Next(-1, 2) * (rng.Next(3) == 0 ? 1 : .5)); break;
        }
        if (s.Kind is 1 or 2 && s.Life < 4) { s.Kind = 3; s.Life = 10; }
        s.X += dx;
        s.Y = Math.Min(s.Y + dy, Rows - 5);
        int c = (int)Math.Round(s.X), r = (int)Math.Round(s.Y);
        if (s.Kind == 3)
        {
            for (int i = 0; i < 5; i++) Keep(c + rng.Next(-3, 4), r + rng.Next(-1, 2), "&&&%@*"[rng.Next(6)], .6f + .4f * rng.NextSingle(), 1 + .5f * rng.NextSingle());
            return true;
        }
        string bark = s.Kind == 0 ? dx < -.4 ? "\\|" : dx > .4 ? "|/" : "/|\\" : dy < 0 ? (s.Kind == 1 ? "\\\\" : "//") : "~=";
        for (int i = 0; i < bark.Length; i++) { int x = c - bark.Length / 2 + i; if ((uint)x < (uint)Cols && (uint)r < (uint)Rows && keptTint[r * Cols + x] < 1) Keep(x, r, bark[i], .7f, .3f); }
        return true;
    }

    float[] picture = Array.Empty<float>();
    int pictureOf = -1;
    double shown;
    void Cover(double step, Spectrum a, bool fresh)
    {
        if (CoverDots is not { } p) { Drift(a); return; }
        if (fresh || pictureOf != coverSong || picture.Length != Cells.Length)
        {
            if (fresh || pictureOf != coverSong) shown = 0;
            pictureOf = coverSong;
            picture = new float[Cells.Length];
            // fills the window: the middle of the cover, as wide as needed; its brightness stretched over the full range
            double scale = Math.Min(CoverSize / (double)Cols, CoverSize / (Rows * 2.0));
            float low = 1, high = 0;
            for (int i = 0; i < picture.Length; i++)
            {
                double x = (i % Cols + .5 - Cols * .5) * scale + CoverSize * .5 - .5, y = (i / Cols + .5 - Rows * .5) * 2 * scale + CoverSize * .5 - .5;
                int x0 = Math.Clamp((int)x, 0, CoverSize - 2), y0 = Math.Clamp((int)y, 0, CoverSize - 2);
                float fx = (float)Math.Clamp(x - x0, 0, 1), fy = (float)Math.Clamp(y - y0, 0, 1);
                float L(int xx, int yy) { int k = (yy * CoverSize + xx) * 4; return (p[k] * .114f + p[k + 1] * .587f + p[k + 2] * .299f) / 255; }
                float v = (L(x0, y0) * (1 - fx) + L(x0 + 1, y0) * fx) * (1 - fy) + (L(x0, y0 + 1) * (1 - fx) + L(x0 + 1, y0 + 1) * fx) * fy;
                picture[i] = v;
                low = Math.Min(low, v); high = Math.Max(high, v);
            }
            if (high - low > .08f) for (int i = 0; i < picture.Length; i++) picture[i] = (picture[i] - low) / (high - low);
        }
        shown = Math.Min(1.3, shown + step * .4);
        for (int i = 0; i < picture.Length; i++)
        {
            int c = i % Cols, r = i / Cols;
            if (Rnd(c, r, 9) > shown) continue; // each new cover appears bit by bit
            double shine = Math.Sin((c * .5 + r) * .06 - t * .7);
            double v = picture[i] * (.72 + .12 * shine + a.Bass * .35);
            Shade(c, r, v, (float)(.55 + picture[i] * .8));
        }
    }
}
