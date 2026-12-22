using System.Runtime.InteropServices;
using System.Text;

namespace ShaderLab;

/// <summary>
/// Just enough Direct3D 9 (what WPF itself draws with) to run a pixel shader on a real graphics card without a visible window:
/// compile it, fill a picture with it, read the picture back and time it.
/// </summary>
static unsafe class Compiler
{
    [DllImport("d3dcompiler_47.dll")]
    static extern int D3DCompile(byte[] source, nint size, [MarshalAs(UnmanagedType.LPStr)] string name, IntPtr defines, IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entry, [MarshalAs(UnmanagedType.LPStr)] string target, uint flags1, uint flags2, out IntPtr code, out IntPtr errors);
    [DllImport("d3dcompiler_47.dll")]
    static extern int D3DDisassemble(byte[] code, nint size, uint flags, IntPtr comments, out IntPtr text);

    static byte[] Take(IntPtr blob)
    {
        if (blob == IntPtr.Zero) return Array.Empty<byte>();
        var vt = *(IntPtr**)blob;
        var p = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vt[3])(blob);
        var n = ((delegate* unmanaged[Stdcall]<IntPtr, nint>)vt[4])(blob);
        var a = new byte[n];
        Marshal.Copy(p, a, 0, (int)n);
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vt[2])(blob);
        return a;
    }

    /// <summary>Highest optimisation; for ps_3_0 the 512-instruction check is left to the graphics card.</summary>
    public static byte[] Compile(string source, string name, string target)
    {
        var src = Encoding.UTF8.GetBytes(source);
        int hr = D3DCompile(src, src.Length, name, IntPtr.Zero, IntPtr.Zero, "main", target, 0x8000 /* optimisation level 3 */, 0, out var code, out var err);
        var text = Encoding.UTF8.GetString(Take(err)).TrimEnd('\0', '\n');
        if (hr < 0) throw new Exception($"{name}: {text}");
        if (text.Length > 0) Console.WriteLine(text);
        return Take(code);
    }

    public static string Size(byte[] code)
    {
        D3DDisassemble(code, code.Length, 0, IntPtr.Zero, out var t);
        var s = Encoding.UTF8.GetString(Take(t));
        return s.Split('\n').FirstOrDefault(l => l.Contains("approximately"))?.Trim(' ', '/', '\r') ?? "?";
    }
}

sealed unsafe class Gpu : IDisposable
{
    [DllImport("d3d9.dll")] static extern int Direct3DCreate9Ex(uint sdk, out IntPtr d3d);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);

    [StructLayout(LayoutKind.Sequential)]
    struct Present { public uint W, H, Format, Count, Ms, MsQ, Swap; public IntPtr Hwnd; public int Windowed, AutoDepth; public uint DepthFormat, Flags, Hz, Interval; }
    [StructLayout(LayoutKind.Sequential)] struct Locked { public int Pitch; public IntPtr Bits; }

    readonly IntPtr d3d, dev;
    readonly List<IntPtr> textures = new();
    IntPtr target, copy, query, vs, ps;
    public readonly int W, H;
    public readonly string Name;

    static IntPtr Fn(IntPtr o, int i) => (*(IntPtr**)o)[i];
    static void Ok(int hr, string what) { if (hr < 0) throw new Exception($"{what} failed: 0x{hr:x8}"); }
    static void Release(IntPtr o) { if (o != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Fn(o, 2))(o); }

    /// <summary>The graphics card behind each screen.</summary>
    public static string[] Names()
    {
        Ok(Direct3DCreate9Ex(32, out var d), "Direct3D");
        uint n = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Fn(d, 4))(d);
        var a = new string[n];
        for (uint i = 0; i < n; i++) a[i] = NameOf(d, i);
        Release(d);
        return a;
    }

    static string NameOf(IntPtr d, uint i)
    {
        var id = stackalloc byte[1100];
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, byte*, int>)Fn(d, 5))(d, i, 0, id), "adapter");
        return Marshal.PtrToStringAnsi((IntPtr)(id + 512))!;
    }

    public Gpu(int adapter, int w, int h)
    {
        (W, H) = (w, h);
        var hwnd = CreateWindowExW(0, "STATIC", "shaderlab", 0, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); // never shown
        Ok(Direct3DCreate9Ex(32, out d3d), "Direct3D");
        Name = NameOf(d3d, (uint)adapter);
        var pp = new Present { W = 16, H = 16, Format = 0, Count = 1, Swap = 1, Hwnd = hwnd, Windowed = 1, Interval = 0x80000000 };
        IntPtr dv;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr, uint, Present*, IntPtr, IntPtr*, int>)Fn(d3d, 20))(d3d, (uint)adapter, 1, hwnd, 0x40 | 0x4 | 0x2, &pp, IntPtr.Zero, &dv), "device");
        dev = dv;
        IntPtr s;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, int, IntPtr*, IntPtr, int>)Fn(dev, 28))(dev, (uint)w, (uint)h, 21, 0, 0, 0, &s, IntPtr.Zero), "target");
        target = s;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, IntPtr*, IntPtr, int>)Fn(dev, 36))(dev, (uint)w, (uint)h, 21, 2, &s, IntPtr.Zero), "copy");
        copy = s;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)Fn(dev, 37))(dev, 0, target), "set target");
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Fn(dev, 118))(dev, 8, &s), "query");
        query = s;
        foreach (var (st, v) in new (int, uint)[] { (7, 0), (14, 0), (22, 1), (27, 0), (137, 0) }) ((delegate* unmanaged[Stdcall]<IntPtr, int, uint, int>)Fn(dev, 57))(dev, st, v); // no depth, culling, blending or lights
        var code = Compiler.Compile("void main(float4 p : POSITION, float2 t : TEXCOORD0, out float4 o : POSITION, out float2 u : TEXCOORD0) { o = p; u = t; }", "vertex", "vs_3_0");
        fixed (byte* c = code) Ok(((delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr*, int>)Fn(dev, 91))(dev, c, &s), "vertex shader");
        vs = s;
    }

    public void Shader(byte[] code)
    {
        Release(ps);
        IntPtr s;
        fixed (byte* c = code) Ok(((delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr*, int>)Fn(dev, 106))(dev, c, &s), "pixel shader");
        ps = s;
    }

    /// <summary>Puts a picture (4 bytes per dot: B, G, R, A) in a sampler; <paramref name="smooth"/> blends between its dots.</summary>
    public void Texture(int sampler, int w, int h, uint[] data, bool smooth)
    {
        IntPtr sys, vid;
        var make = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, IntPtr*, IntPtr, int>)Fn(dev, 23);
        Ok(make(dev, (uint)w, (uint)h, 1, 0, 21, 2, &sys, IntPtr.Zero), "texture");
        Ok(make(dev, (uint)w, (uint)h, 1, 0, 21, 0, &vid, IntPtr.Zero), "texture");
        Locked l;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, Locked*, IntPtr, uint, int>)Fn(sys, 19))(sys, 0, &l, IntPtr.Zero, 0), "lock");
        for (int y = 0; y < h; y++) new ReadOnlySpan<uint>(data, y * w, w).CopyTo(new Span<uint>((byte*)l.Bits + y * l.Pitch, w));
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Fn(sys, 20))(sys, 0);
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Fn(dev, 31))(dev, sys, vid), "upload");
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)Fn(dev, 65))(dev, (uint)sampler, vid);
        foreach (var (st, v) in new (int, uint)[] { (1, 3), (2, 3), (5, smooth ? 2u : 1u), (6, smooth ? 2u : 1u), (7, 0) }) ((delegate* unmanaged[Stdcall]<IntPtr, uint, int, uint, int>)Fn(dev, 69))(dev, (uint)sampler, st, v);
        Release(sys);
        textures.Add(vid);
        if (textures.Count > 8) { Release(textures[0]); textures.RemoveAt(0); }
    }

    /// <summary>Fills the picture <paramref name="times"/> times and waits for the card; returns ms per picture.</summary>
    public double Draw(System.Numerics.Vector4[] numbers, int times = 1)
    {
        var vt = stackalloc float[4 * 6]; // two triangles; Direct3D 9 counts from the middle of a dot, hence the half-dot shift
        float dx = -1f / W, dy = 1f / H;
        float[] q = { -1, 1, 0, 0, 1, 1, 1, 0, -1, -1, 0, 1, 1, -1, 1, 1 };
        for (int i = 0; i < 4; i++) { vt[i * 6] = q[i * 4] + dx; vt[i * 6 + 1] = q[i * 4 + 1] + dy; vt[i * 6 + 2] = .5f; vt[i * 6 + 3] = 1; vt[i * 6 + 4] = q[i * 4 + 2]; vt[i * 6 + 5] = q[i * 4 + 3]; }
        // position with 4 numbers and one texture coordinate
        var decl = stackalloc byte[24] { 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 16, 0, 1, 0, 5, 0, 0xff, 0, 0, 0, 17, 0, 0, 0 };
        IntPtr d;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, byte*, IntPtr*, int>)Fn(dev, 86))(dev, decl, &d), "declaration");
        var clock = new System.Diagnostics.Stopwatch();
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(dev, 41))(dev);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Fn(dev, 87))(dev, d);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Fn(dev, 92))(dev, vs);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Fn(dev, 107))(dev, ps);
        fixed (System.Numerics.Vector4* n = numbers) ((delegate* unmanaged[Stdcall]<IntPtr, uint, float*, uint, int>)Fn(dev, 109))(dev, 0, (float*)n, (uint)numbers.Length);
        for (int i = -1; i < times; i++)
        {
            if (i == 0 || (i == -1 && times == 1)) { Wait(); clock.Start(); } // the first one warms up
            if (i == -1 && times == 1) continue;
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, int, uint, float*, uint, int>)Fn(dev, 83))(dev, 5, 2, vt, 24), "draw");
        }
        Wait();
        clock.Stop();
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(dev, 42))(dev);
        Release(d);
        return clock.Elapsed.TotalMilliseconds / times;
    }

    void Wait()
    {
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Fn(query, 6))(query, 1);
        int done;
        while (((delegate* unmanaged[Stdcall]<IntPtr, int*, uint, uint, int>)Fn(query, 7))(query, &done, 4, 1) == 1) Thread.Sleep(0);
    }

    public byte[] Read()
    {
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Fn(dev, 32))(dev, target, copy), "read");
        Locked l;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, Locked*, IntPtr, uint, int>)Fn(copy, 13))(copy, &l, IntPtr.Zero, 0x10), "lock");
        var a = new byte[W * H * 4];
        for (int y = 0; y < H; y++) Marshal.Copy(l.Bits + y * l.Pitch, a, y * W * 4, W * 4);
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(copy, 14))(copy);
        return a;
    }

    public void Dispose()
    {
        foreach (var t in textures) Release(t);
        foreach (var o in new[] { ps, vs, query, copy, target, dev, d3d }) Release(o);
    }
}
