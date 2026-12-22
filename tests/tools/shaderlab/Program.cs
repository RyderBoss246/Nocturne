// shaderlab: compiles Nocturne's shaders, and draws them on a graphics card without showing anything.
//   shaderlab build <GlassPlayer\Shaders>                 every .hlsl there becomes a .ps next to it (Nocturne carries those along)
//   shaderlab time  <GlassPlayer\Shaders> <width> <height>    how long one picture takes, on the card behind each screen
//   shaderlab show  <GlassPlayer\Shaders> <valley|waves> <width> <height> <out.png> [from=8] [every=0.1] [frames=1] [across=1] [db=-14] [hue=220] [sound=file.wav] [card=0] [month=12] [hour=21] [zoom=x,y,w,h] [scale=1] [fps=72]
// The music is made up (120 beats a minute: kick, snare, hi-hat, a bass line and chords) unless a .wav file is given.
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassPlayer;

namespace ShaderLab;

static class Program
{
    static int Main(string[] a)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            switch (a[0])
            {
                case "build": Build(a[1]); break;
                case "time": Time(a[1], int.Parse(a[2]), int.Parse(a[3])); break;
                case "show": Show(a[1], a[2], int.Parse(a[3]), int.Parse(a[4]), a[5], a.Skip(6).Select(x => x.Split('=')).ToDictionary(x => x[0], x => x[1])); break;
            }
            return 0;
        }
        catch (Exception e) { Console.WriteLine("ERROR " + e.Message); return 1; }
    }

    static void Build(string folder)
    {
        foreach (var f in Directory.GetFiles(folder, "*.hlsl"))
        {
            var text = File.ReadAllText(f);
            var code = Compiler.Compile(text, Path.GetFileName(f), text.Split('\n')[0].Trim(' ', '/', '\r')); // the first line names the shader model
            File.WriteAllBytes(Path.ChangeExtension(f, ".ps"), code);
            Console.WriteLine($"{Path.GetFileName(f)}: {code.Length} bytes, {Compiler.Size(code)}");
        }
    }

    /// <summary>Either visualizer, moved along by made-up or real music.</summary>
    sealed class Scene
    {
        public readonly bool Valley;
        readonly ValleyShape valley = new();
        readonly WavesShape waves = new();
        readonly Spectrum spectrum = new();
        readonly float[] sound = new float[Spectrum.Window];
        readonly Func<double, float> music;
        readonly DateTime clock;
        public double Now;
        public Scene(string name, Func<double, float> music, double hue, DateTime clock) { Valley = name == "valley"; this.music = music; this.clock = clock; if (Valley) { valley.FadeTo(hue); for (int i = 0; i < 40; i++) valley.Step(.1, spectrum, 16, 9); } }
        public void Step(double dt, int w, int h)
        {
            Now += dt;
            for (int i = 0; i < sound.Length; i++) sound[i] = music(Now - (sound.Length - 1 - i) / 48000.0);
            spectrum.Update(sound, dt);
            if (Valley) valley.Step(dt, spectrum, w, h); else waves.Step(dt, spectrum, w, h, clock);
        }
        public Vector4[] Numbers => Valley ? valley.Numbers : waves.Numbers;
        public uint[] Data => Valley ? valley.Data : waves.Data;
        public int Columns => Valley ? ValleyShape.Columns : WavesShape.Columns;
        public Spectrum Sound => spectrum;
    }

    /// <summary>Reads a 16-bit .wav as one channel.</summary>
    static Func<double, float> Wav(string path, float gain)
    {
        var b = File.ReadAllBytes(path);
        int ch = BitConverter.ToInt16(b, 22), rate = BitConverter.ToInt32(b, 24), bits = BitConverter.ToInt16(b, 34), at = 12;
        while (System.Text.Encoding.ASCII.GetString(b, at, 4) != "data") at += 8 + BitConverter.ToInt32(b, at + 4);
        at += 8;
        int frame = ch * bits / 8, n = (b.Length - at) / frame;
        bool real = bits == 32;
        return t => { long i = (long)(t * rate); if (i < 0 || i >= n) return 0; int p = at + (int)i * frame; return (real ? BitConverter.ToSingle(b, p) : BitConverter.ToInt16(b, p) / 32768f) * gain; };
    }

    static void Time(string shaders, int w, int h)
    {
        var names = Gpu.Names();
        for (int card = 0; card < names.Length; card++)
        {
            using var gpu = new Gpu(card, w, h);
            Console.WriteLine($"{gpu.Name}, {w}x{h}:");
            foreach (var name in new[] { "Valley", "Waves" })
            {
                var s = new Scene(name.ToLower(), t => TestMusic.At(t, .2f), 220, new DateTime(2026, 12, 22, 21, 0, 0));
                for (int i = 0; i < 300; i++) s.Step(1 / 60.0, w, h);
                gpu.Shader(File.ReadAllBytes(Path.Combine(shaders, name + ".ps")));
                gpu.Texture(0, s.Columns, s.Data.Length / s.Columns, s.Data, false);
                gpu.Draw(s.Numbers, 30);
                double ms = gpu.Draw(s.Numbers, 150);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 300; i++) if (s.Valley) StepOnly(s, w, h); else StepOnly(s, w, h);
                Console.WriteLine($"  {name}: {ms:0.000} ms of the graphics card per picture; {clock.Elapsed.TotalMilliseconds / 300:0.000} ms of the processor (with made-up sound)");
            }
        }
    }
    static void StepOnly(Scene s, int w, int h) => s.Step(1 / 80.0, w, h);

    static void Show(string shaders, string name, int w, int h, string file, Dictionary<string, string> o)
    {
        double D(string k, double d) => o.TryGetValue(k, out var v) ? double.Parse(v) : d;
        float gain = (float)Math.Pow(10, D("db", -14) / 20);
        var music = o.TryGetValue("sound", out var wav) ? Wav(wav, gain) : (t => TestMusic.At(t, gain));
        var s = new Scene(name, music, D("hue", 220), new DateTime(2026, (int)D("month", 12), 15, (int)D("hour", 21), 0, 0));
        int frames = (int)D("frames", 1), across = (int)D("across", 1);
        double rate = D("fps", 72);
        double from = D("from", 8), every = D("every", .1);
        using var gpu = new Gpu((int)D("card", 0), w, h);
        gpu.Shader(File.ReadAllBytes(Path.Combine(shaders, char.ToUpper(name[0]) + name[1..] + ".ps")));
        int down = (frames + across - 1) / across, taken = 0;
        var crop = o.TryGetValue("zoom", out var z) ? z.Split(',').Select(int.Parse).ToArray() : new[] { 0, 0, w, h };
        var sheet = new byte[crop[2] * across * crop[3] * down * 4];
        while (taken < frames)
        {
            s.Step(1 / rate, w, h);
            if (s.Now < from + taken * every - 1e-6) continue;
            gpu.Texture(0, s.Columns, s.Data.Length / s.Columns, s.Data, false);
            gpu.Draw(s.Numbers);
            var px = gpu.Read();
            int ox = taken % across * crop[2], oy = taken / across * crop[3];
            for (int y = 0; y < crop[3]; y++) Array.Copy(px, ((y + crop[1]) * w + crop[0]) * 4, sheet, ((oy + y) * crop[2] * across + ox) * 4, crop[2] * 4);
            if (o.ContainsKey("levels")) Console.WriteLine($"{s.Now:0.00}: bass {s.Sound.Bass:0.00} mid {s.Sound.Mid:0.00} treble {s.Sound.Treble:0.00} level {s.Sound.Level:0.00} | hit {string.Join(" ", s.Sound.Hit.Select(x => x.ToString("0.00")))} | loud {string.Join(" ", s.Sound.Loud.Select(x => x.ToString("0.00")))}");
            taken++;
        }
        var e = new PngBitmapEncoder();
        int sw = crop[2] * across, sh = crop[3] * down, by = (int)D("scale", 1);
        if (by > 1) // every dot larger, to look at details
        {
            var big = new byte[sw * by * sh * by * 4];
            for (int y = 0; y < sh * by; y++) for (int x = 0; x < sw * by; x++) Array.Copy(sheet, (y / by * sw + x / by) * 4, big, (y * sw * by + x) * 4, 4);
            (sheet, sw, sh) = (big, sw * by, sh * by);
        }
        e.Frames.Add(BitmapFrame.Create(BitmapSource.Create(sw, sh, 96, 96, PixelFormats.Bgr32, null, sheet, sw * 4)));
        using var f = File.Create(file);
        e.Save(f);
        Console.WriteLine($"{gpu.Name}: {file}");
    }
}
