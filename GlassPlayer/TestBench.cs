using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace GlassPlayer;

// Background test runs only (see TestMode): how smoothly the test copy draws, and what its memory is made of.

/// <summary>Counts the frames WPF draws and how evenly they come, and how busy the window's own thread is meanwhile.</summary>
static class TestBench
{
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited, out long kernel, out long user);

    static readonly List<double> times = new();
    static readonly Stopwatch clock = new();
    static double cpu0;
    static TimeSpan all0;

    static double ThreadMs() { GetThreadTimes(GetCurrentThread(), out _, out _, out var k, out var u); return (k + u) / 10000.0; }

    static void Frame(object? s, EventArgs e)
    {
        double t = ((RenderingEventArgs)e).RenderingTime.TotalMilliseconds;
        if (times.Count == 0 || times[^1] != t) times.Add(t);
    }

    public static void Start()
    {
        CompositionTarget.Rendering -= Frame;
        times.Clear();
        CompositionTarget.Rendering += Frame;
        clock.Restart();
        cpu0 = ThreadMs();
        all0 = Process.GetCurrentProcess().TotalProcessorTime;
    }

    /// <summary>frames per second | middle, 95% and longest gap in ms | the window's thread, and the whole process, in ms of work per second</summary>
    public static string Stop()
    {
        CompositionTarget.Rendering -= Frame;
        double sec = clock.Elapsed.TotalSeconds, ui = ThreadMs() - cpu0, all = (Process.GetCurrentProcess().TotalProcessorTime - all0).TotalMilliseconds;
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).OrderBy(g => g).ToList();
        double At(double q) => gaps.Count == 0 ? 0 : gaps[Math.Min(gaps.Count - 1, (int)(gaps.Count * q))];
        return FormattableString.Invariant($"{times.Count / sec:0.0}|{At(.5):0.0}|{At(.95):0.0}|{At(1):0.0}|{ui / sec:0.0}|{all / sec:0.0}");
    }

    /// <summary>What the graphics side can do here: 2 = hardware, 0 = software only; and the pixel shader versions.</summary>
    public static string Graphics() => FormattableString.Invariant($"tier {RenderCapability.Tier >> 16}, ps2 {RenderCapability.IsPixelShaderVersionSupported(2, 0)}, ps3 {RenderCapability.IsPixelShaderVersionSupported(3, 0)}, ps3 slots {RenderCapability.MaxPixelShaderInstructionSlots(3, 0)}, software ps2 {RenderCapability.IsPixelShaderVersionSupportedInSoftware(2, 0)}");

    /// <param name="tidy">Collect everything first, to see what is really in use.</param>
    public static string Memory(bool tidy)
    {
        if (tidy) { GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce; GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        var i = GC.GetGCMemoryInfo(GCKind.Any);
        double M(long b) => b / 1048576.0;
        using var p = Process.GetCurrentProcess();
        return FormattableString.Invariant($"managed in use {M(GC.GetTotalMemory(false)):0.0} MB, heap {M(i.HeapSizeBytes):0.0}, committed {M(i.TotalCommittedBytes):0.0}, collections {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, private {M(p.PrivateMemorySize64):0}, working set {M(p.WorkingSet64):0}, server {GCSettings.IsServerGC}, {GCSettings.LatencyMode}");
    }
}
