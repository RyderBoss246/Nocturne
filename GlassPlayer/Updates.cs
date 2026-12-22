using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>
/// New versions come from Nocturne's page on GitHub. Asking for them sends nothing about you. When you press "Update now" the
/// new zip is downloaded and checked, the new Nocturne starts from there, waits until the old one has closed, takes its place
/// (<see cref="Replace"/>) and starts again. Sign-ins and settings are kept elsewhere, so an update never touches them.
/// </summary>
static class Updates
{
    /// <summary>Whose page: "owner/name" on github.com.</summary>
    public const string Repo = "RyderBoss246/Nocturne";
    public const string Page = "https://github.com/" + Repo + "/releases/latest"; // addresses are made here, never taken from an answer
    const string Zip = "Nocturne.zip";

    /// <param name="Changes">What changed, as written on GitHub.</param>
    public sealed record Release(Version Version, string Tag, string Changes, string Sha256, long Size);

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4 << 20 };
    static readonly HttpClient Loader = new() { Timeout = Timeout.InfiniteTimeSpan }; // a slow line may take its time; see the stall check

    public static Version Mine { get; } = Tidy(typeof(Updates).Assembly.GetName().Version!);
    /// <summary>Test runs ask a pretend page, "github" (the real one), or nobody.</summary>
    static readonly string? Asked = TestMode.Background ? Environment.GetEnvironmentVariable("NOCTURNE_UPDATES") : "github";
    static readonly string? TestPage = Asked == "github" ? null : Asked;
    public static bool Possible => Asked != null;

    static readonly string Stage = TestMode.Background ? AppSettings.Beside("update")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "update");

    /// <summary>The folder with Nocturne.exe and "app" in it, or null when this copy isn't laid out like the download (built from source).</summary>
    public static string? Home
    {
        get
        {
            var app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            var home = Path.GetDirectoryName(app);
            return Path.GetFileName(app).Equals("app", StringComparison.OrdinalIgnoreCase) && home != null && File.Exists(Path.Combine(home, "Nocturne.exe")) ? home : null;
        }
    }

    /// <summary>Every version newer than this one, newest first. Throws when the page can't be reached.</summary>
    public static async Task<List<Release>> NewerAsync()
    {
        using var ask = new HttpRequestMessage(HttpMethod.Get, TestPage != null ? TestPage + "/releases" : $"https://api.github.com/repos/{Repo}/releases?per_page=15");
        ask.Headers.UserAgent.ParseAdd("Nocturne");
        ask.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var res = await Http.SendAsync(ask);
        if (res.StatusCode == HttpStatusCode.NotFound) return new();
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var list = new List<Release>();
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            static bool Yes(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var tag = Str(r, "tag_name");
            if (Yes(r, "draft") || Yes(r, "prerelease") || Read(tag) is not { } version || version <= Mine) continue;
            if (!r.TryGetProperty("assets", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            var zip = files.EnumerateArray().FirstOrDefault(f => Str(f, "name") == Zip); // not there yet while it is still being uploaded
            if (zip.ValueKind != JsonValueKind.Object || !Str(zip, "digest").StartsWith("sha256:")) continue;
            list.Add(new(version, tag, Str(r, "body"), Str(zip, "digest")[7..], zip.TryGetProperty("size", out var s) ? s.GetInt64() : 0));
        }
        return list.OrderByDescending(r => r.Version).ToList();
    }

    /// <summary>"v1.2" or "1.2.3" as a version; null for anything else.</summary>
    static Version? Read(string tag) => tag.All(c => char.IsAsciiDigit(c) || c is '.' or 'v') && Version.TryParse(tag.TrimStart('v'), out var v) ? Tidy(v) : null;
    static Version Tidy(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
    public static string Text(Version v) => v.Build == 0 ? $"{v.Major}.{v.Minor}" : v.ToString(3);

    /// <summary>Downloads and unpacks a version, and makes sure it is what GitHub says it is. Changes nothing in Nocturne's own folder.</summary>
    /// <param name="progress">0 to 1.</param>
    /// <returns>The new Nocturne.exe, ready for <see cref="Start"/>.</returns>
    public static async Task<string> FetchAsync(Release r, Action<double> progress, CancellationToken stop)
    {
        if (Home is not { } home) throw new UpdateProblem("This copy of Nocturne can't update itself.");
        if (OtherCopies(home)) throw new UpdateProblem("Nocturne is open twice. Close the other one (look near the clock too), then try again.");
        try { var probe = Path.Combine(home, "update-test.tmp"); File.WriteAllText(probe, ""); File.Delete(probe); }
        catch { throw new UpdateProblem("Nocturne may not change its own folder. Move it somewhere else, like your desktop, and try again."); }
        foreach (var place in new[] { home, Path.GetDirectoryName(Stage)! })
            if (new DriveInfo(Path.GetPathRoot(place)!).AvailableFreeSpace < Math.Max(r.Size * 8, 50 << 20)) throw new UpdateProblem("There isn't enough free space on this PC for the update.");

        Clear(Stage);
        Directory.CreateDirectory(Stage);
        var zip = Path.Combine(Stage, Zip);
        using (var stall = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            stall.CancelAfter(30000);
            try
            {
                using var res = await Loader.GetAsync(TestPage != null ? TestPage + "/" + Zip : $"https://github.com/{Repo}/releases/download/{r.Tag}/{Zip}", HttpCompletionOption.ResponseHeadersRead, stall.Token);
                res.EnsureSuccessStatusCode();
                long all = res.Content.Headers.ContentLength ?? r.Size, got = 0;
                await using var from = await res.Content.ReadAsStreamAsync(stall.Token);
                await using var to = File.Create(zip);
                var part = new byte[1 << 17];
                for (int n; (n = await from.ReadAsync(part, stall.Token)) > 0;)
                {
                    stall.CancelAfter(30000); // half a minute without anything: give up
                    await to.WriteAsync(part.AsMemory(0, n), stall.Token);
                    got += n;
                    if (all > 0) progress(Math.Min(1, got / (double)all));
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new UpdateProblem("The download stopped. Check your internet connection and try again."); }
            catch (Exception e) when (e is HttpRequestException or IOException) { throw new UpdateProblem("The download didn't work. Try again in a moment."); }
        }
        return await Task.Run(() =>
        {
            using (var f = File.OpenRead(zip))
                if (!Convert.ToHexString(SHA256.HashData(f)).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase)) throw new UpdateProblem("The download arrived damaged. Try again.");
            stop.ThrowIfCancellationRequested();
            var files = Path.Combine(Stage, "new");
            ZipFile.ExtractToDirectory(zip, files);
            File.Delete(zip);
            string exe = Path.Combine(files, "Nocturne", "Nocturne.exe"), dll = Path.Combine(files, "Nocturne", "app", "Nocturne.dll");
            if (!File.Exists(exe) || !File.Exists(dll) || Tidy(System.Reflection.AssemblyName.GetAssemblyName(dll).Version!) != r.Version) throw new UpdateProblem("The download isn't the version it should be.");
            return exe;
        }, stop);
    }

    /// <summary>Another running Nocturne from the same folder would keep its files from being replaced.</summary>
    static bool OtherCopies(string home)
    {
        var exe = Path.Combine(home, "Nocturne.exe");
        return Process.GetProcessesByName("Nocturne").Any(p => { using (p) try { return p.Id != Environment.ProcessId && exe.Equals(p.MainModule?.FileName, StringComparison.OrdinalIgnoreCase); } catch { return false; } });
    }

    /// <summary>Starts the new version, which waits for this one to close and then takes its place.</summary>
    public static void Start(string exe)
    {
        var p = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in new[] { "--replace", Home!, Environment.ProcessId.ToString(), Text(Mine) }) p.ArgumentList.Add(a);
        Process.Start(p)!.Dispose();
    }

    /// <summary>
    /// The new version, running from where it was unpacked, puts itself in place of the old one. It is copied next to it first,
    /// so the change itself is only a few renames; if any of it fails, the old version is put back and started again.
    /// </summary>
    public static void Replace(string home, int oldProcess, string oldVersion)
    {
        try { using var old = Process.GetProcessById(oldProcess); if (old.ProcessName == "Nocturne" && !old.WaitForExit(40000)) return; } // it never closed: leave everything as it is
        catch (ArgumentException) { } // already gone
        string from = Home!, app = Path.Combine(home, "app"), fresh = app + ".new", kept = app + ".old", exe = Path.Combine(home, "Nocturne.exe"), keptExe = exe + ".old";
        bool ok = false;
        try
        {
            if (!File.Exists(Path.Combine(app, "Nocturne.dll"))) throw new IOException("There is no Nocturne in " + home);
            Clear(fresh); Clear(kept); File.Delete(keptExe);
            CopyAll(Path.Combine(from, "app"), fresh);
            Again(() => Directory.Move(app, kept));
            Again(() => Directory.Move(fresh, app));
            Again(() => File.Move(exe, keptExe));
            File.Copy(Path.Combine(from, "Nocturne.exe"), exe);
            ok = true;
        }
        catch (Exception e)
        {
            Log(e);
            try { if (Directory.Exists(kept)) { if (Directory.Exists(app)) Again(() => Directory.Move(app, app + ".bad")); Again(() => Directory.Move(kept, app)); } } catch (Exception e2) { Log(e2); }
            try { if (File.Exists(keptExe)) { File.Delete(exe); File.Move(keptExe, exe); } } catch (Exception e2) { Log(e2); }
        }
        if (ok) // the guide, licences and source beside it: nice to have, never a reason to fail
            foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                try
                {
                    var rel = Path.GetRelativePath(from, f);
                    if (rel == "Nocturne.exe" || rel.StartsWith("app" + Path.DirectorySeparatorChar)) continue;
                    var to = Path.Combine(home, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(f, to, true);
                }
                catch { }
        var p = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = home };
        foreach (var a in new[] { ok ? "--updated" : "--not-updated", oldVersion }) p.ArgumentList.Add(a);
        Process.Start(p)!.Dispose();
    }

    static void Log(Exception e)
    { try { File.AppendAllText(Path.Combine(Path.GetDirectoryName(Stage)!, "update.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Message}\n"); } catch { } }

    /// <summary>After an update: removes the old version and the download, once nothing uses them any more.</summary>
    public static void Tidy()
    {
        if (Home is not { } home) return;
        for (int i = 0; i < 20; i++)
        {
            try
            {
                foreach (var d in new[] { "app.old", "app.new", "app.bad" }) Clear(Path.Combine(home, d));
                File.Delete(Path.Combine(home, "Nocturne.exe.old"));
                Clear(Stage);
                return;
            }
            catch { Thread.Sleep(1500); }
        }
    }

    static void Clear(string dir) { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

    static void CopyAll(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
    }

    /// <summary>A virus scanner or OneDrive may hold a file for a moment: tries for some seconds.</summary>
    static void Again(Action act)
    {
        for (int i = 0; ; i++)
            try { act(); return; }
            catch (Exception e) when (i < 24 && e is (IOException or UnauthorizedAccessException)) { Thread.Sleep(400); }
    }
}

/// <summary>Why an update didn't work, in words for the popup.</summary>
sealed class UpdateProblem(string message) : Exception(message);
