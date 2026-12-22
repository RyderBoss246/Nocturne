# Nocturne

A light music player for Windows that plays Spotify, YouTube Music, SoundCloud and your own files from one queue.

**[Download the newest version](../../releases/latest)** (Nocturne.zip), unpack it and open `Nocturne.exe`. Nothing to install. It needs Windows 10 (2004 or newer) or 11, 64-bit. When a newer version is out, Nocturne shows what changed and updates itself with one click.

Windows may say "Windows protected your PC", because Nocturne isn't signed by a company: click *More info*, then *Run anyway*.

## What it does

- One queue for all services, with crossfade between them, autoplay of similar songs, and drag to reorder
- Synced lyrics, equalizer, playback speed, sleep timer, keyboard shortcuts
- Two visualizers (Waves and Valley) and ten ASCII backgrounds, in any colour
- Songs stream from their service: nothing is downloaded

## Spotify

Spotify needs Spotify Premium and your own free app in the [Spotify Developer Dashboard](https://developer.spotify.com/dashboard). Settings > Spotify > *Set up your own Spotify app* walks you through it; it takes a few minutes, once. YouTube Music and SoundCloud work without an account.

## Building it

With the .NET 8 SDK on Windows: `dotnet build GlassPlayer/GlassPlayer.csproj -c Release`. `pack.ps1` makes the zip, `publish.ps1` publishes a version.

## Credits and licence

**Nocturne is a changed version of [GlassPlayer](https://github.com/Jonzu00/GlassPlayer) by Jonzu00**, changed in November and December 2026. Like GlassPlayer, it is free software under the GNU General Public License v3.0, without any warranty: see [LICENSE](LICENSE). The other software it uses is listed in [packaging/Other software.txt](packaging/Other%20software.txt).

Nocturne isn't made or approved by Spotify, YouTube or SoundCloud.
