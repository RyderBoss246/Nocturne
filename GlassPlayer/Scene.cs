using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace GlassPlayer;

/// <summary>
/// Something that moves with the music. It only works while it can be seen (not hidden, not minimised), and at an even pace:
/// it takes every n-th refresh of the screen, as many as fit under its own limit.
/// </summary>
public abstract class Moving : FrameworkElement
{
    bool wanted, active;
    Window? window;
    double seen = -1, drawn = -1, refresh = 1 / 60.0;
    DispatcherTimer? timer;

    /// <summary>The most frames a second it asks for.</summary>
    protected abstract double MostFrames { get; }
    /// <summary>For something slow: a plain timer, so WPF needn't prepare a frame for every single refresh of the screen.</summary>
    protected virtual bool ByTimer => false;
    protected abstract void Frame(double dt, Spectrum sound);
    /// <summary>Frames drawn since the start, for the tests.</summary>
    public int Frames { get; private set; }

    protected Moving()
    {
        IsVisibleChanged += (_, _) => Update();
        Loaded += (_, _) =>
        {
            if (window == null && (window = Window.GetWindow(this)) != null) window.StateChanged += (_, _) => Update();
            Update();
        };
    }

    public void Start() { wanted = true; Update(); }
    public void Stop() { wanted = false; Update(); }

    void Update()
    {
        bool on = wanted && IsVisible && window?.WindowState != WindowState.Minimized;
        if (on == active) return;
        active = on;
        if (on)
        {
            seen = drawn = -1;
            AudioAnalyzer.Shared.Start();
            if (ByTimer)
            {
                timer = new DispatcherTimer(TimeSpan.FromSeconds(1 / MostFrames), DispatcherPriority.Render, (_, _) => Draw(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, 1 / MostFrames), Dispatcher);
                timer.Start();
            }
            else CompositionTarget.Rendering += Tick;
        }
        else
        {
            timer?.Stop();
            timer = null;
            CompositionTarget.Rendering -= Tick;
            AudioAnalyzer.Shared.Stop();
        }
    }

    void Tick(object? s, EventArgs e)
    {
        double now = ((RenderingEventArgs)e).RenderingTime.TotalSeconds;
        if (now == seen) return; // WPF can ask twice for the same frame
        double gap = now - seen;
        if (seen >= 0 && gap is > .002 and < .1) refresh += (gap - refresh) * (gap < refresh ? .3 : .02); // the shortest gaps are the screen's own
        seen = now;
        double every = Math.Max(1, Math.Ceiling(1 / (MostFrames * refresh) - .15)) * refresh; // 143 Hz: every 2nd refresh for a limit of 90
        if (drawn >= 0 && now - drawn < every - refresh / 2) return;
        Draw(now, every);
    }

    void Draw(double now, double every)
    {
        double dt = drawn < 0 ? every : Math.Min(now - drawn, .1);
        drawn = now;
        AudioAnalyzer.Shared.UpdateFor(now);
        Frames++;
        Frame(dt, AudioAnalyzer.Shared.Sound);
    }
}

/// <summary>
/// A picture the graphics card draws by itself, at full resolution. For every frame it gets a few numbers and a small table
/// (ValleyShape, WavesShape), and a pixel shader turns those into the picture. The shaders are in Shaders/*.hlsl; the
/// compiled .ps files next to them are made with tests/tools/shaderlab.
/// </summary>
public abstract class Scene : Moving
{
    sealed class Drawing : ShaderEffect
    {
        static readonly DependencyProperty TableProperty = RegisterPixelShaderSamplerProperty("Table", typeof(Drawing), 0, SamplingMode.NearestNeighbor);
        static readonly DependencyProperty[] Constants = Enumerable.Range(0, 9).Select(i => DependencyProperty.Register("C" + i, typeof(Point4D), typeof(Drawing), new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(i)))).ToArray();

        public Drawing(string shader, Brush table)
        {
            PixelShader = new PixelShader { UriSource = new Uri($"pack://application:,,,/Nocturne;component/Shaders/{shader}.ps"), ShaderRenderMode = ShaderRenderMode.HardwareOnly };
            SetValue(TableProperty, table);
            UpdateShaderValue(TableProperty);
            foreach (var c in Constants) UpdateShaderValue(c);
        }

        public void Set(Vector4[] n) { for (int i = 0; i < n.Length; i++) SetValue(Constants[i], new Point4D(n[i].X, n[i].Y, n[i].Z, n[i].W)); }
    }

    readonly string shader;
    readonly uint[] data;
    readonly Vector4[] numbers;
    readonly int columns;
    WriteableBitmap? table;
    Drawing? drawing;
    /// <summary>Draw without the graphics card (a remote desktop, a virtual machine, a broken driver): the same shapes in a simpler look.</summary>
    protected bool Plain { get; private set; }
    /// <summary>For the tests: use the simple look even though the graphics card could do better.</summary>
    public static bool ForcePlain;

    protected Scene(string shader, uint[] data, int columns, Vector4[] numbers) => (this.shader, this.data, this.columns, this.numbers) = (shader, data, columns, numbers);

    protected override double MostFrames => Plain ? 30 : 90;
    protected abstract void Step(double dt, Spectrum sound, int width, int height);
    protected abstract void DrawPlain(DrawingContext dc, double width, double height);

    protected override void Frame(double dt, Spectrum sound)
    {
        bool plain = ForcePlain || !RenderCapability.IsPixelShaderVersionSupported(3, 0);
        if (plain != Plain || (!plain && drawing == null))
        {
            Plain = plain;
            if (plain) { Effect = null; drawing = null; table = null; }
            else
            {
                table = new WriteableBitmap(columns, data.Length / columns, 96, 96, PixelFormats.Pbgra32, null);
                Effect = drawing = new Drawing(shader, AsIs(table));
            }
            InvalidateVisual();
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        Step(dt, sound, Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX)), Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY)));
        if (plain) { InvalidateVisual(); return; }
        table!.WritePixels(new Int32Rect(0, 0, columns, data.Length / columns), data, columns * 4, 0);
        drawing!.Set(numbers);
    }

    /// <summary>
    /// A table for a shader, handed over untouched. An ImageBrush won't do: WPF first stretches that to the size of the whole
    /// element and blends neighbouring entries on the way. A cached visual goes to the graphics card just as it is.
    /// </summary>
    internal static Brush AsIs(BitmapSource table)
    {
        var v = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.NearestNeighbor); // on a screen with 150% the cache is 150% too
        using (var dc = v.RenderOpen()) dc.DrawImage(table, new Rect(0, 0, table.PixelWidth, table.PixelHeight));
        return new BitmapCacheBrush { Target = v, BitmapCache = new BitmapCache(1) };
    }

    /// <summary>Gives back the picture's memory once it's closed.</summary>
    public void Release() { Effect = null; drawing = null; table = null; }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        if (Plain) DrawPlain(dc, ActualWidth, ActualHeight);
        else dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, ActualWidth, ActualHeight)); // the shader fills this
    }

    protected static double Bits(uint v) => (v & 0xFFFF) / 32767.5 - .25;
    protected static Color Rgb(Vector4 c) => Color.FromScRgb(1, Linear(c.X), Linear(c.Y), Linear(c.Z));
    static float Linear(float v) => (float)Math.Pow(Math.Clamp(v, 0, 1), 2.2);
}

/// <summary>"Valley": a flight over a glowing landscape, in a new random colour for every song (see <see cref="ValleyShape"/>).</summary>
public sealed class ValleyScene : Scene
{
    readonly ValleyShape shape;
    public ValleyScene() : this(new ValleyShape()) { }
    ValleyScene(ValleyShape s) : base("Valley", s.Data, ValleyShape.Columns, s.Numbers) => shape = s;

    /// <summary>Fades to a random new colour.</summary>
    public void NewColor() => shape.NewColor(Random.Shared.NextDouble());
    protected override void Step(double dt, Spectrum sound, int width, int height) => shape.Step(dt, sound, width, height);

    protected override void DrawPlain(DrawingContext dc, double w, double h)
    {
        var n = shape.Numbers;
        Color Mix(Vector4 a, Vector4 b, float k) => Rgb(Vector4.Lerp(Vector4.Lerp(a, b, k), n[7], n[0].Z));
        dc.DrawRectangle(new LinearGradientBrush(Mix(n[1], n[2], 0), Mix(n[1], n[2], 1), new Point(0, 0), new Point(0, .3)), null, new Rect(0, 0, w, h));
        for (int k = ValleyShape.Steps - 1; k > 20; k -= 5) // from far to near, each layer over the ones behind it
        {
            var ground = new StreamGeometry();
            using (var g = ground.Open())
            {
                g.BeginFigure(new Point(0, h), true, true);
                for (int c = 0; c < ValleyShape.Columns; c += 5) g.LineTo(new Point(c * w / (ValleyShape.Columns - 1), Bits(shape.Data[k * ValleyShape.Columns + c] >> 8) * h), false, false);
                g.LineTo(new Point(w, h), false, false);
            }
            float far = k / (float)ValleyShape.Steps;
            dc.DrawGeometry(new SolidColorBrush(Mix(n[3], n[2], far * far)), new Pen(new SolidColorBrush(Mix(n[3], n[5], .35f)), 1), ground);
        }
    }
}

/// <summary>"Waves": three ribbons, one each for bass, middle and treble, that carry every beat along (see <see cref="WavesShape"/>).</summary>
public sealed class WavesScene : Scene
{
    readonly WavesShape shape;
    public WavesScene() : this(new WavesShape()) { }
    WavesScene(WavesShape s) : base("Waves", s.Data, WavesShape.Columns, s.Numbers) => shape = s;

    protected override void Step(double dt, Spectrum sound, int width, int height) => shape.Step(dt, sound, width, height, DateTime.Now);

    protected override void DrawPlain(DrawingContext dc, double w, double h)
    {
        var month = shape.Numbers[1] with { W = 1 };
        dc.DrawRectangle(new LinearGradientBrush(Rgb(month * .6f * shape.Numbers[0].W), Rgb(month * .1f), 90), null, new Rect(0, 0, w, h));
        for (int r = 2; r >= 0; r--)
        {
            Point At(int c, bool lower) { uint t = shape.Data[r * 2 * WavesShape.Columns + c]; return new(c * w / (WavesShape.Columns - 1), Bits(lower ? t << 8 | t >> 24 : t >> 8) * h); }
            var cloth = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var g = cloth.Open())
            {
                g.BeginFigure(At(0, false), true, true);
                for (int c = 5; c < WavesShape.Columns; c += 5) g.LineTo(At(c, false), true, true);
                for (int c = WavesShape.Columns - 2; c >= 0; c -= 5) g.LineTo(At(c, true), c < WavesShape.Columns - 6, true);
            }
            var pale = Vector4.Lerp(month, Vector4.One, .6f);
            dc.DrawGeometry(new SolidColorBrush(Rgb(Vector4.Lerp(month * .4f, pale, .2f + .4f * shape.Numbers[2].X))) { Opacity = .7 }, new Pen(new SolidColorBrush(Rgb(pale)), 1.6), cloth);
        }
    }
}
