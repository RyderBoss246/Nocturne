using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace GlassPlayer;

public enum AsciiMode { Background, Spectrum }

/// <summary>
/// Shows ASCII art that moves with the music: the picture behind the panels (one of the scenes in <see cref="AsciiArt"/>),
/// or the strip of bars under the controls. The graphics card draws the characters (Shaders/Ascii.hlsl); the processor only
/// decides, some 20 times a second, which character goes where.
/// </summary>
public sealed class AsciiCanvas : Moving
{
    sealed class Characters : ShaderEffect
    {
        static readonly PixelShader Shader = new() { UriSource = new Uri("pack://application:,,,/Nocturne;component/Shaders/Ascii.ps") };
        static readonly DependencyProperty CellsProperty = RegisterPixelShaderSamplerProperty("Cells", typeof(Characters), 0, SamplingMode.NearestNeighbor);
        static readonly DependencyProperty GlyphsProperty = RegisterPixelShaderSamplerProperty("Glyphs", typeof(Characters), 1, SamplingMode.NearestNeighbor);
        static readonly DependencyProperty GridProperty = DependencyProperty.Register("Grid", typeof(Point4D), typeof(Characters), new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(0)));
        static readonly DependencyProperty FromProperty = DependencyProperty.Register("From", typeof(Point), typeof(Characters), new UIPropertyMetadata(new Point(), PixelShaderConstantCallback(1)));

        public Characters(Brush cells, Brush glyphs, Point4D grid, Point from)
        {
            PixelShader = Shader;
            SetValue(CellsProperty, cells);
            SetValue(GlyphsProperty, glyphs);
            SetValue(GridProperty, grid);
            SetValue(FromProperty, from);
            foreach (var p in new[] { CellsProperty, GlyphsProperty, GridProperty, FromProperty }) UpdateShaderValue(p);
        }
    }

    public AsciiMode Mode { get; set; }
    /// <summary>Start drawing as soon as the control appears (off when the user turned the backdrop off).</summary>
    public bool AutoStart { get; set; } = true;

    /// <summary>How the background looks; changes show at once.</summary>
    public static readonly AsciiLook Look = new();
    public static Color Accent { get; private set; } = Color.FromRgb(0xE0, 0x33, 0x4C);
    /// <summary>Recolours every ASCII view (called when you pick an accent colour).</summary>
    public static void SetAccent(Color c) => Accent = c;
    /// <summary>Whether this PC has a font with the Japanese signs of the "Rain" style.</summary>
    public static readonly bool HasKana = new Typeface("MS Gothic").TryGetGlyphTypeface(out var g) && g.CharacterToGlyphMap.ContainsKey('ｱ');

    readonly AsciiArt art = new();
    WriteableBitmap? table;
    int cellW, cellH, dotsW, dotsH;

    public AsciiCanvas()
    {
        Loaded += (_, _) => { if (AutoStart) Start(); };
        Unloaded += (_, _) => { Effect = null; table = null; };
    }

    /// <summary>For the tests: size of the grid, and how many characters are showing.</summary>
    internal string Describe() => $"{art.Cols}x{art.Rows}|{art.Cells.Count(c => c >> 24 != 0)}";

    protected override double MostFrames => Mode == AsciiMode.Spectrum ? 30 : 20;
    protected override bool ByTimer => true;

    protected override void Frame(double dt, Spectrum sound)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = (int)Math.Round(ActualWidth * dpi.DpiScaleX), h = (int)Math.Round(ActualHeight * dpi.DpiScaleY);
        if (w < 8 || h < 8) return;
        int cw = Mode == AsciiMode.Spectrum ? Math.Max(3, h / 8) : Math.Max(4, (int)Math.Round(Look.Size * dpi.DpiScaleX)), ch = Mode == AsciiMode.Spectrum ? h / 4 : cw * 2;
        if (table == null || w != dotsW || h != dotsH || cw != cellW || ch != cellH)
        {
            (dotsW, dotsH, cellW, cellH) = (w, h, cw, ch);
            int cols = (w + cw - 1) / cw, rows = Mode == AsciiMode.Spectrum ? h / ch : (h + ch - 1) / ch;
            art.Resize(cols, rows);
            table = new WriteableBitmap(cols, rows, 96, 96, PixelFormats.Pbgra32, null);
            // the last row sits right on the lower edge
            Effect = new Characters(Scene.AsIs(table), Glyphs(cw, ch), new Point4D(w / (double)cw, h / (double)ch, 1.0 / cols, 1.0 / rows), new Point(0, rows - h / (double)ch));
        }
        if (Mode == AsciiMode.Spectrum) art.Bars(sound, Accent.R, Accent.G, Accent.B);
        else art.Step(dt, sound, Look, Accent.R, Accent.G, Accent.B);
        table.WritePixels(new Int32Rect(0, 0, art.Cols, art.Rows), art.Cells, art.Cols * 4, 0);
    }

    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // the shader fills this

    // ---- the picture with all characters ----
    static Brush? glyphs;
    static (int, int) glyphsFor;

    static Brush Glyphs(int cw, int ch)
    {
        if (glyphs != null && glyphsFor == (cw, ch)) return glyphs;
        var mono = new Typeface(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var kana = new Typeface("MS Gothic");
        double em = cw / new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, mono, 100, Brushes.White, 1).WidthIncludingTrailingWhitespace * 100;
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
            for (int i = 1; i < AsciiGlyphs.All.Length; i++)
            {
                char c = AsciiGlyphs.All[i];
                double x = i % 16 * cw, y = i / 16 * ch;
                dc.PushClip(new RectangleGeometry(new Rect(x, y, cw, ch)));
                if (!DrawShape(dc, c, x, y, cw, ch))
                {
                    var t = new FormattedText(c.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, c >= 'ｱ' ? kana : mono, em, Brushes.White, 1);
                    dc.DrawText(t, new Point(x + (cw - t.WidthIncludingTrailingWhitespace) / 2, Math.Round(y + (ch - t.Height) / 2)));
                }
                dc.Pop();
            }
        var b = new RenderTargetBitmap(16 * cw, 16 * ch, 96, 96, PixelFormats.Pbgra32);
        b.Render(v);
        b.Freeze();
        glyphsFor = (cw, ch);
        return glyphs = Scene.AsIs(b);
    }

    /// <summary>Blocks, dots and pipes: drawn to fit a cell exactly, so that neighbours join without gaps.</summary>
    static bool DrawShape(DrawingContext dc, char c, double x, double y, int cw, int ch)
    {
        void Box(double l, double t, double w, double h) => dc.DrawRectangle(Brushes.White, null, new Rect(x + l, y + t, w, h));
        int thick = Math.Max(2, cw / 3), mx = (cw - thick) / 2, my = (ch - thick) / 2, dot = "░▒▓".IndexOf(c);
        if (c is >= '\uE000' and <= '\uE005') { double r = cw * (.12 + .085 * (c - '\uE000')); dc.DrawEllipse(Brushes.White, null, new Point(x + cw / 2.0, y + ch / 2.0), r, r); return true; }
        if (c == '\uE006') { Box(0, 0, cw, ch); return true; }
        if (c is > '\u2800' and <= '\u28FF')
        {
            double r = cw * .14;
            for (int i = 0; i < 8; i++) // the order of the eight dots in Unicode
                if ((c - 0x2800 >> i & 1) != 0) dc.DrawEllipse(Brushes.White, null, new Point(x + cw * (i is 3 or 4 or 5 or 7 ? .73 : .27), y + ch * (i switch { 0 or 3 => .14, 1 or 4 => .38, 2 or 5 => .62, _ => .86 })), r, r);
            return true;
        }
        if (dot >= 0) { dc.PushOpacity(new[] { .28, .52, .78 }[dot]); Box(0, 0, cw, ch); dc.Pop(); return true; }
        switch (c)
        {
            case '█': Box(0, 0, cw, ch - 1); return true;
            case '▄': Box(0, ch / 2, cw, ch - ch / 2 - 1); return true;
            case '▀': Box(0, 0, cw, ch / 2); return true;
            case '━': Box(0, my, cw, thick); return true;
            case '┃': Box(mx, 0, thick, ch); return true;
            case '┏': Box(mx, my, cw - mx, thick); Box(mx, my, thick, ch - my); return true;
            case '┓': Box(0, my, mx + thick, thick); Box(mx, my, thick, ch - my); return true;
            case '┗': Box(mx, my, cw - mx, thick); Box(mx, 0, thick, my + thick); return true;
            case '┛': Box(0, my, mx + thick, thick); Box(mx, 0, thick, my + thick); return true;
        }
        return false;
    }
}
