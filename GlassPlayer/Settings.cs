using System;
using System.IO;
using System.Text.Json;

namespace GlassPlayer;

class AppSettings
{
    public bool Autoplay { get; set; } = true;
    public bool LaunchSpotify { get; set; } = true;
    public bool AmbientGlow { get; set; } = true;
    public bool RememberVolume { get; set; } = true;
    public bool AutoVisualizer { get; set; } = false;
    public int CrossfadeSec { get; set; } = 6;
    /// <summary>When the queue runs out, keep going with songs like the last one (from the same service).</summary>
    public bool Radio { get; set; } = true;
    public bool Shuffle { get; set; }
    public string VisStyle { get; set; } = "Liquid";
    // the ASCII background (see AsciiLook)
    public string AsciiStyle { get; set; } = "Drift";
    public string AsciiChars { get; set; } = "Classic";
    public string AsciiColour { get; set; } = "Accent";
    public double AsciiSize { get; set; } = 8;
    public double AsciiLight { get; set; } = .6;
    public double AsciiSpeed { get; set; } = 1;
    public bool AsciiMusic { get; set; } = true;
    /// <summary>How much of the background shows through the panels, 0 to 0.5.</summary>
    public double SeeThrough { get; set; } = .18;
    public string Accent { get; set; } = "#E0334C";
    public bool Topmost { get; set; } = false;
    public bool Tray { get; set; } = false;
    public bool RememberWindow { get; set; } = true;
    public double? WinLeft { get; set; }
    public double? WinTop { get; set; }
    public double WinWidth { get; set; } = 1300;
    public double WinHeight { get; set; } = 760;
    public bool WinMaximized { get; set; }
    public bool SpotifyApp { get; set; } = false;
    public string? SoundCloudProfile { get; set; }
    /// <summary>The Client ID of the Spotify app to sign in through (not a password). Kept here so a new version doesn't lose it.</summary>
    public string? SpotifyClientId { get; set; }
    /// <summary>Name each new song on a small card in the corner of the screen while another window is in front.</summary>
    public bool SongCard { get; set; }
    /// <summary>Look once a day whether a newer Nocturne is out.</summary>
    public bool CheckUpdates { get; set; } = true;
    public double Volume { get; set; } = 0.8;
    /// <summary>Playback speed for YouTube Music, SoundCloud and files (Spotify songs always play at 1×).</summary>
    public double Speed { get; set; } = 1;
    /// <summary>At other speeds, keep voices at their natural pitch (VLC's time-stretching).</summary>
    public bool KeepPitch { get; set; } = true;
    /// <summary>"Off", "All" or "One".</summary>
    public string Repeat { get; set; } = "Off";
    /// <summary>Bring back the queue, the song and the place in it the next time Nocturne opens.</summary>
    public bool RememberSession { get; set; } = true;
    public bool EqOn { get; set; }
    /// <summary>One of <see cref="AudioEq.Presets"/>, or "Custom" for <see cref="EqCustom"/>.</summary>
    public string EqPreset { get; set; } = "Flat";
    /// <summary>Your own equalizer curve: dB for each band.</summary>
    public double[]? EqCustom { get; set; }
    /// <summary>2 = Volume is a slider position on <see cref="VolumeCurve"/>. Missing = older file holding a raw amplitude.</summary>
    public int? VolumeCurveVersion { get; set; }

    static readonly string File_ = TestMode.Background
        ? Environment.GetEnvironmentVariable("NOCTURNE_SETTINGS") is { Length: > 0 } f ? f : Path.Combine(Path.GetTempPath(), "nocturne-test-settings.json") // a test run never changes your settings
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GlassPlayer", "settings.json");

    /// <summary>A file next to the settings, so a test run has its own copy of that too.</summary>
    public static string Beside(string name) => Path.Combine(Path.GetDirectoryName(File_)!, name);

    public static AppSettings Load()
    {
        AppSettings s;
        try { s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(File_)) ?? new() { VolumeCurveVersion = 2 }; }
        catch { s = new() { VolumeCurveVersion = 2 }; } // first run (or unreadable file): defaults already use the new curve
        if (s.VolumeCurveVersion is null or < 2)
        {
            // Saved before the loudness curve: the number was a raw amplitude (that is how Spotify's player used it).
            // Convert it so the music stays exactly as loud as it was.
            s.Volume = VolumeCurve.FromAmplitude(s.Volume);
            s.VolumeCurveVersion = 2;
            s.Save();
        }
        return s;
    }

    public void Save()
    {
        try { SafeFile.Write(File_, JsonSerializer.Serialize(this)); } catch { }
    }
}
