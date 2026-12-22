using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace GlassPlayer;

/// <summary>
/// Remembers library and playlist track lists on disk (song names and links only, never audio),
/// so they show instantly next time while a fresh copy loads in the background.
/// </summary>
static class ListCache
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassPlayer", "lists");

    static string PathFor(string key) =>
        Path.Combine(Dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24] + ".json");

    public static T? Get<T>(string key)
    {
        try { var p = PathFor(key); return File.Exists(p) ? JsonSerializer.Deserialize<T>(File.ReadAllText(p)) : default; }
        catch { return default; }
    }

    public static void Set<T>(string key, T value)
    {
        try { SafeFile.Write(PathFor(key), JsonSerializer.Serialize(value)); } catch { }
    }
}
