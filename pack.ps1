# Makes the zip you can give to friends: Nocturne with everything it needs, so nothing has to be installed.
#   powershell -ExecutionPolicy Bypass -File pack.ps1 [-Out "C:\somewhere\Nocturne.zip"]
# It takes the .NET runtime from this PC (nothing is downloaded that a normal build wouldn't) and leaves out debug files,
# which would contain this PC's folder names.
# The version is the one in GlassPlayer.csproj; -TestVersion makes a package that only claims to be another one (for testing updates).
param([string]$Out = "$([Environment]::GetFolderPath('Desktop'))\Nocturne.zip", [string]$TestVersion)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot; $work = "$env:TEMP\NocturnePack$TestVersion"; $box = "$work\out\Nocturne"; $app = "$box\app"
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
[void](New-Item -ItemType Directory -Force "$work\src", $app, "$box\Licences")
function Copy-Tree($from, $to, [string[]]$skip) { robocopy $from $to /E /XD $skip /NFL /NDL /NJH /NJS /NP | Out-Null; if ($LASTEXITCODE -ge 8) { throw "copying $from failed" } }

# 1. the source, as it is now: built from here, and also put in the package (the GPL asks for that)
Copy-Tree "$here\GlassPlayer" "$work\src\GlassPlayer" "bin", "obj"
Copy-Tree "$here\tests\tools" "$work\src\tests\tools" "bin", "obj"
Copy-Tree "$here\packaging" "$work\src\packaging" @()
Copy-Item "$here\LICENSE", "$here\README.md", "$here\pack.ps1", "$here\publish.ps1", "$here\CHANGELOG.md" "$work\src"
# everyone sets up their own Spotify app (Settings shows how), so nobody's Client ID goes along
[IO.File]::WriteAllText("$work\src\GlassPlayer\config.json", "{`n  `"SPOTIFY_CLIENT_ID`": `"`"`n}`n")
$repo = [regex]::Match([IO.File]::ReadAllText("$here\GlassPlayer\Updates.cs"), 'Repo = "([^"]+)"').Groups[1].Value
if (-not $TestVersion -and $repo -like "OWNER/*") { throw "Updates.cs doesn't say yet which GitHub page Nocturne has." }
$bad = @(Get-ChildItem "$work\src" -Recurse -File | ? { ([IO.File]::ReadAllText($_.FullName) -replace [regex]::Escape($repo)) -match [regex]::Escape($env:USERNAME) } | % { $_.FullName }); if ($bad) { throw "Not packed: these mention you:`n$($bad -join "`n")" }
Compress-Archive "$work\src\*" "$box\Source code.zip"
dotnet build "$work\src\GlassPlayer\GlassPlayer.csproj" -c Release -nodeReuse:false -p:UseSharedCompilation=false -p:DebugType=none -p:DebugSymbols=false $(if ($TestVersion) { "-p:Version=$TestVersion" }) -v:q -nologo -o "$work\build"
if ($LASTEXITCODE) { throw "Nocturne didn't build" }

# 2. the .NET runtime this PC has, then Nocturne on top of it, all in "app"
$net = Join-Path $env:ProgramFiles "dotnet"
$ver = Get-ChildItem "$net\shared\Microsoft.WindowsDesktop.App" -Directory | % { $_.Name } | ? { $_ -match '^8\.0\.\d+$' -and (Test-Path "$net\shared\Microsoft.NETCore.App\$_") -and (Test-Path "$net\host\fxr\$_") } | sort { [version]$_ } | select -Last 1
if (-not $ver) { throw "This PC has no complete .NET 8 desktop runtime to take along." }
$leave = "createdump.exe", "mscordaccore*", "mscordbi.dll", "Microsoft.DiaSymReader*", "*.json"   # only for debugging, or replaced below
foreach ($part in "Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App") { Get-ChildItem "$net\shared\$part\$ver\*" -File -Exclude $leave | Copy-Item -Destination $app -Force }
Copy-Item "$net\host\fxr\$ver\hostfxr.dll" $app
Copy-Item "$work\build\*.dll", "$work\build\config.json" $app -Force
Copy-Item "$work\build\runtimes\win-x64\native\WebView2Loader.dll" $app
Copy-Tree "$work\build\libvlc" "$app\libvlc" @()
# "includedFrameworks" tells .NET to use what lies next to it and not look for an installed one
$rc = Get-Content "$work\build\Nocturne.runtimeconfig.json" -Raw | ConvertFrom-Json
$fw = @($rc.runtimeOptions.frameworks | % { [pscustomobject]@{ name = $_.name; version = $ver } })
$rc.runtimeOptions.PSObject.Properties.Remove("frameworks"); $rc.runtimeOptions | Add-Member includedFrameworks $fw
[IO.File]::WriteAllText("$app\Nocturne.runtimeconfig.json", ($rc | ConvertTo-Json -Depth 9))

# 3. Nocturne.exe stands alone at the top. It holds the name of the program to start in a 1024-byte field: point that into "app".
$exe = [IO.File]::ReadAllBytes("$work\build\Nocturne.exe"); $latin = [Text.Encoding]::GetEncoding(28591); $text = $latin.GetString($exe)
$at = $text.IndexOf("Nocturne.dll`0"); if ($at -lt 0 -or $text.IndexOf("Nocturne.dll`0", $at + 1) -ge 0) { throw "Nocturne.exe looks different than expected" }
$new = $latin.GetBytes("app\Nocturne.dll`0"); for ($i = 0; $i -lt $new.Length; $i++) { if ($i -gt 12 -and $exe[$at + $i]) { throw "no room for the path in Nocturne.exe" } }
[Array]::Copy($new, 0, $exe, $at, $new.Length); [IO.File]::WriteAllBytes("$box\Nocturne.exe", $exe)

# 4. the guide and the licences
Copy-Item "$here\packaging\Read me first.txt" $box
Copy-Item "$here\LICENSE" "$box\Licences\Nocturne (GNU GPL 3).txt"; Copy-Item "$here\packaging\Other software.txt" "$box\Licences"
Copy-Item "$here\packaging\licences\*" "$box\Licences"
Copy-Item "$net\LICENSE.txt" "$box\Licences\Microsoft .NET licence.txt"; Copy-Item "$net\ThirdPartyNotices.txt" "$box\Licences\Microsoft .NET third-party notices.txt"
$wv = Get-ChildItem "$env:USERPROFILE\.nuget\packages\microsoft.web.webview2" -Directory | sort { [version]$_.Name } | select -Last 1
Copy-Item "$($wv.FullName)\LICENSE.txt" "$box\Licences\WebView2 licence.txt"

# 5. nothing personal may go out: this PC's user name, or a sign-in or settings file
$bad = @(foreach ($f in Get-ChildItem $box -Recurse -File) {
  if ($f.Name -match '^(settings|session)\.json$|cookies|spotify-v\d|\.pdb$|\.log$') { $f.FullName; continue }
  $b = $latin.GetString([IO.File]::ReadAllBytes($f.FullName)); foreach ($r in $repo, (-join ($repo.ToCharArray() | % { "$_`0" }))) { $b = $b.Replace($r, "") }   # the name of the page itself is public
  foreach ($n in $env:USERNAME, (-join ($env:USERNAME.ToCharArray() | % { "$_`0" }))) { if ($b.IndexOf($n, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $f.FullName; break } } })
if ($bad) { throw "Not packed: these mention you or this PC:`n$($bad -join "`n")" }

Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $Out) { Remove-Item $Out }
[IO.Compression.ZipFile]::CreateFromDirectory("$work\out", $Out, "Optimal", $false)
"{0}: {1:N0} MB, {2:N0} MB unpacked, {3} files, .NET {4}" -f $Out, ((Get-Item $Out).Length / 1MB), ((Get-ChildItem $box -Recurse -File | measure Length -Sum).Sum / 1MB), @(Get-ChildItem $box -Recurse -File).Count, $ver
