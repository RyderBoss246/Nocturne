using System;
using System.Diagnostics;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace GlassPlayer;

/// <summary>
/// Listens to whatever this PC is playing (WASAPI loopback), so it works for VLC, the Windows player and Spotify alike,
/// and keeps a <see cref="Spectrum"/> of it for everything that moves with the music. It only listens while something does.
/// </summary>
sealed class AudioAnalyzer
{
    public static readonly AudioAnalyzer Shared = new();
    public readonly Spectrum Sound = new();

    /// <summary>What the PC plays, handed over about every 20 ms (NAudio's own class waits 50 ms, which makes movement jerky).</summary>
    sealed class Loopback : WasapiCapture
    {
        public Loopback(MMDevice device) : base(device, false, 40) { }
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }

    const int Kept = 1 << 14;
    readonly float[] ring = new float[Kept], window = new float[Spectrum.Window];
    readonly object gate = new();
    long written, arrived;   // samples so far, and when the last ones came
    int rate = 48000, users, opening;
    Loopback? cap;
    string? device;
    double lastFrame = -1, retry;

    /// <summary>Only for test runs, which never listen to the PC: made-up music, as a function of seconds.</summary>
    public Func<double, float>? TestSound;

    /// <summary>Something that moves with the music has come into view. Each call needs its own <see cref="Stop"/>.</summary>
    public void Start() { if (++users == 1) Open(); }

    public void Stop() { if (--users == 0) Close(); }

    void Open()
    {
        if (TestMode.Background || opening > 0) return; // a test run never listens to what the PC is playing
        opening++;
        Task.Run(() =>
        {
            Loopback? c = null;
            string? id = null;
            try
            {
                using var all = new MMDeviceEnumerator();
                var d = all.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                id = d.ID;
                c = new Loopback(d);
                var f = c.WaveFormat;
                int ch = f.Channels, bytes = f.BitsPerSample / 8;
                bool real = f.Encoding == WaveFormatEncoding.IeeeFloat || (f.Encoding == WaveFormatEncoding.Extensible && bytes == 4);
                rate = f.SampleRate;
                c.DataAvailable += (_, e) =>
                {
                    lock (gate)
                    {
                        for (int i = 0; i + ch * bytes <= e.BytesRecorded; i += ch * bytes)
                            ring[written++ & (Kept - 1)] = real ? BitConverter.ToSingle(e.Buffer, i) : bytes == 2 ? BitConverter.ToInt16(e.Buffer, i) / 32768f : 0f;
                        if (e.BytesRecorded > 0) arrived = Stopwatch.GetTimestamp();
                    }
                };
                c.StartRecording();
            }
            catch { try { c?.Dispose(); } catch { } c = null; } // no output device: everything still drifts on its own
            lock (gate) { cap = c; device = id; opening--; }
            if (users <= 0) Close();
        });
    }

    void Close()
    {
        Loopback? c;
        lock (gate) { c = cap; cap = null; }
        if (c != null) Task.Run(() => { try { c.StopRecording(); c.Dispose(); } catch { } });
    }

    /// <summary>Brings <see cref="Sound"/> up to date, at most once per drawn frame however many ask.</summary>
    /// <param name="time">The frame's time in seconds.</param>
    public void UpdateFor(double time)
    {
        if (time == lastFrame) return;
        double dt = lastFrame < 0 || time < lastFrame ? 1 / 60.0 : Math.Min(time - lastFrame, .25); // the visualizers go by another clock
        lastFrame = time;
        if (TestSound is { } made)
            for (int i = 0; i < window.Length; i++) window[i] = made(time - (window.Length - 1 - i) / 48000.0);
        else lock (gate)
        {
            // Sound comes in packets. Reading on from the last one at a steady pace, a moment behind, keeps movement even.
            // While the PC is silent nothing comes at all: then it runs on into silence.
            double since = arrived == 0 ? 10 : Stopwatch.GetElapsedTime(arrived).TotalSeconds;
            long end = written + (long)((since < .024 ? since - .024 : since < .1 ? 0 : Math.Min(since, 1) - .1) * rate);
            for (int i = 0; i < window.Length; i++)
            {
                long at = end - window.Length + i;
                window[i] = at < 0 || at >= written ? 0 : ring[at & (Kept - 1)];
            }
            if (since > 2 && time > retry) { retry = time + 3; CheckDevice(); }
        }
        Sound.Update(window, dt);
    }

    /// <summary>Nothing has come for a while: headphones plugged in or out? Then listen to the device in use now.</summary>
    void CheckDevice()
    {
        if (TestMode.Background || users <= 0) return;
        Task.Run(() =>
        {
            try
            {
                using var all = new MMDeviceEnumerator();
                using var d = all.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (cap is { CaptureState: CaptureState.Capturing } && d.ID == device) return;
            }
            catch { return; }
            Close();
            Open();
        });
    }
}
