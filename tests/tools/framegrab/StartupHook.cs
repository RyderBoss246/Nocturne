using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// For tests only, and not part of the app: takes a picture of a test copy as its graphics card drew it. On a hidden desktop
/// Windows keeps no picture of a window, and WPF's own snapshots leave out what only a graphics card can draw (the visualizers).
/// .NET loads this into the test copy by itself when DOTNET_STARTUP_HOOKS names this file. It then waits for the event
/// "NocturneGrab-(process id)-ask", copies the next picture WPF hands to the screen into the file named in
/// NOCTURNE_GRAB (a text file holding the path), and answers with "NocturneGrab-(process id)-done".
/// </summary>
internal static unsafe class StartupHook
{
    [DllImport("d3d9.dll")] static extern int Direct3DCreate9Ex(uint sdk, out IntPtr d3d);
    [DllImport("kernel32.dll")] static extern bool VirtualProtect(IntPtr p, nint size, uint now, out uint before);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);

    [StructLayout(LayoutKind.Sequential)]
    struct Parameters { public uint W, H, Format, Count, Ms, MsQ, Swap; public IntPtr Hwnd; public int Windowed, AutoDepth; public uint DepthFormat, Flags, Hz, Interval; }
    [StructLayout(LayoutKind.Sequential)] struct Locked { public int Pitch; public IntPtr Bits; }
    [StructLayout(LayoutKind.Sequential)] struct Desc { public int Format, Type; public uint Usage; public int Pool, Ms; public uint MsQ, W, H; }

    static delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, uint, int> present;
    static string? wanted;
    static volatile string answer = "";
    static readonly ManualResetEventSlim taken = new();

    static IntPtr Fn(IntPtr o, int i) => (*(IntPtr**)o)[i];
    static void Ok(int hr, string what) { if (hr < 0) throw new Exception($"{what} failed: 0x{hr:x8}"); }
    static void Release(IntPtr o) { if (o != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Fn(o, 2))(o); }

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable("NOCTURNE_GRAB") is { Length: > 0 } note) new Thread(() => Serve(note)) { IsBackground = true, Name = "framegrab" }.Start();
    }

    static void Serve(string note)
    {
        using var ask = new EventWaitHandle(false, EventResetMode.AutoReset, $"NocturneGrab-{Environment.ProcessId}-ask");
        using var done = new EventWaitHandle(false, EventResetMode.AutoReset, $"NocturneGrab-{Environment.ProcessId}-done");
        while (ask.WaitOne())
        {
            try
            {
                if (present == null) Listen();
                taken.Reset();
                answer = "nothing was drawn";
                Volatile.Write(ref wanted, File.ReadAllText(note).Trim());
                taken.Wait(4000);
                Volatile.Write(ref wanted, null);
            }
            catch (Exception e) { answer = e.Message; }
            File.WriteAllText(note + ".answer", answer);
            done.Set();
        }
    }

    /// <summary>All Direct3D 9 swap chains in a process share one table of functions: ours goes in front of "Present".</summary>
    static void Listen()
    {
        var hwnd = CreateWindowExW(0, "STATIC", "framegrab", 0, 0, 0, 16, 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); // never shown
        Ok(Direct3DCreate9Ex(32, out var d3d), "Direct3D");
        var pp = new Parameters { W = 16, H = 16, Count = 1, Swap = 1, Hwnd = hwnd, Windowed = 1, Interval = 0x80000000 };
        IntPtr dev, chain;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr, uint, Parameters*, IntPtr, IntPtr*, int>)Fn(d3d, 20))(d3d, 0, 1, hwnd, 0x40 | 0x4 | 0x2, &pp, IntPtr.Zero, &dev), "device");
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Fn(dev, 14))(dev, 0, &chain), "swap chain");
        var slot = *(IntPtr**)chain + 3;
        present = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, uint, int>)*slot;
        if (!VirtualProtect((IntPtr)slot, 8, 0x40, out var before)) throw new Exception("the function table is locked");
        *slot = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, uint, int>)&Present;
        VirtualProtect((IntPtr)slot, 8, before, out _);
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    static int Present(IntPtr chain, IntPtr from, IntPtr to, IntPtr hwnd, IntPtr dirty, uint flags)
    {
        if (Interlocked.Exchange(ref wanted, null) is { } file)
        {
            try { answer = Copy(chain, file); } catch (Exception e) { answer = e.Message; }
            taken.Set();
        }
        return present(chain, from, to, hwnd, dirty, flags);
    }

    static string Copy(IntPtr chain, string file)
    {
        IntPtr dev, back = default, copy = default;
        Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Fn(chain, 8))(chain, &dev), "device");
        try
        {
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, IntPtr*, int>)Fn(chain, 5))(chain, 0, 0, &back), "picture");
            Desc d;
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, Desc*, int>)Fn(back, 12))(back, &d), "size");
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int, int, IntPtr*, IntPtr, int>)Fn(dev, 36))(dev, d.W, d.H, d.Format, 2, &copy, IntPtr.Zero), "room for the copy");
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)Fn(dev, 32))(dev, back, copy), "copy");
            Locked l;
            Ok(((delegate* unmanaged[Stdcall]<IntPtr, Locked*, IntPtr, uint, int>)Fn(copy, 13))(copy, &l, IntPtr.Zero, 0x10), "read");
            SavePng(file, (byte*)l.Bits, l.Pitch, (int)d.W, (int)d.H);
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Fn(copy, 14))(copy);
            return $"ok {d.W}x{d.H}";
        }
        finally { Release(copy); Release(back); Release(dev); }
    }

    static void SavePng(string file, byte* bits, int pitch, int w, int h)
    {
        var rows = new MemoryStream();
        using (var z = new ZLibStream(rows, CompressionLevel.Fastest, true))
        {
            var row = new byte[1 + w * 3];
            for (int y = 0; y < h; y++)
            {
                var p = bits + y * (long)pitch;
                for (int x = 0; x < w; x++, p += 4) (row[1 + x * 3], row[2 + x * 3], row[3 + x * 3]) = (p[2], p[1], p[0]);
                z.Write(row);
            }
        }
        using var f = File.Create(file);
        f.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10 });
        var head = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, w);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), h);
        (head[8], head[9]) = (8, 2);
        foreach (var (name, data) in new[] { ("IHDR", head), ("IDAT", rows.ToArray()), ("IEND", Array.Empty<byte>()) })
        {
            var chunk = new byte[12 + data.Length];
            BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
            for (int i = 0; i < 4; i++) chunk[4 + i] = (byte)name[i];
            data.CopyTo(chunk, 8);
            uint crc = 0xFFFFFFFF;
            for (int i = 4; i < 8 + data.Length; i++) { crc ^= chunk[i]; for (int b = 0; b < 8; b++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1; }
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), ~crc);
            f.Write(chunk);
        }
    }
}
