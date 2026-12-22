# Publishes the version in GlassPlayer.csproj on Nocturne's GitHub page. Everyone who has Nocturne then gets the update popup.
#   1. raise <Version> in GlassPlayer\GlassPlayer.csproj (say 1.0.1 for a fix, 1.1.0 for something new)
#   2. put a "## 1.0.1" heading with what changed on top of CHANGELOG.md: that text is what people see in the popup
#   3. powershell -ExecutionPolicy Bypass -File publish.ps1 [-Try]     (-Try does everything except putting it online)
# Needs GitHub's own tool in tools\gh, signed in once with: tools\gh\gh.exe auth login
#      -Signed adds a last line to the commit message, such as a Co-Authored-By.
param([switch]$Try, [string]$Signed)
$ErrorActionPreference = "Stop"; $here = $PSScriptRoot; $gh = "$here\tools\gh\gh.exe"
function Run($what) { & $what; if ($LASTEXITCODE) { throw "failed: $what" } }
$repo = [regex]::Match([IO.File]::ReadAllText("$here\GlassPlayer\Updates.cs"), 'Repo = "([^"]+)"').Groups[1].Value
$version = [regex]::Match([IO.File]::ReadAllText("$here\GlassPlayer\GlassPlayer.csproj"), '<Version>([\d.]+)</Version>').Groups[1].Value; $tag = "v$version"
$log = [IO.File]::ReadAllText("$here\CHANGELOG.md") -replace "`r"
$m = [regex]::Match($log, "(?ms)^## $([regex]::Escape($version))[^\n]*\n(.*?)(?=^## |\z)"); $changes = $m.Groups[1].Value.Trim(); if (-not $changes) { throw "CHANGELOG.md says nothing about $version" }

# the zip, and the source exactly as it is in there (without anything personal: pack.ps1 checks that)
$out = "$([Environment]::GetFolderPath('Desktop'))\Nocturne.zip"; & "$here\pack.ps1" -Out $out
$work = "$env:TEMP\NocturnePublish"; if (Test-Path $work) { Remove-Item $work -Recurse -Force }; [void](New-Item -ItemType Directory $work)
$me = if ($Try) { [pscustomobject]@{ login = "try"; id = 0 } } else { Run { & $gh api user } | ConvertFrom-Json }
if (-not $Try -and $repo -notlike "$($me.login)/*") { throw "GitHub's tool is signed in as $($me.login), but the page is $repo." }
if ($Try) { Run { git clone -q $here "$work\repo" } } else { Run { git clone -q "https://github.com/$repo.git" "$work\repo" } }
$ErrorActionPreference = "Continue"   # git reports its progress as if it were errors
Set-Location "$work\repo"
Get-ChildItem -Force | ? { $_.Name -ne ".git" } | Remove-Item -Recurse -Force
Copy-Item "$env:TEMP\NocturnePack\src\*" . -Recurse; [IO.File]::WriteAllText("$PWD\.gitignore", "bin/`nobj/`ntools/gh/`n")
git config user.name $me.login; git config user.email "$($me.id)+$($me.login)@users.noreply.github.com"   # GitHub's stand-in address, so your own isn't published
git config core.autocrlf false; git add -A; [IO.File]::WriteAllText("$work\message.txt", "Nocturne $version`n`n$changes`n$(if ($Signed) { "`n$Signed`n" })"); [IO.File]::WriteAllText("$work\changes.md", $changes)
git commit -q -F "$work\message.txt"; if ($LASTEXITCODE) { "(the source hasn't changed)" }
"{0} files in the source, {1}" -f @(git ls-files).Count, (git log -1 --format="%h %an <%ae> %s")
if ($Try) { "Nothing was put online. This would be the text of ${tag}:"; $changes; Set-Location $here; return }
git -c credential.helper= -c "credential.helper=!'$($gh -replace '\\', '/')' auth git-credential" push -q origin HEAD:main; if ($LASTEXITCODE) { throw "the source couldn't be uploaded" }
& $gh release create $tag $out --repo $repo --title "Nocturne $version" --notes-file "$work\changes.md" --target main; if ($LASTEXITCODE) { throw "the release couldn't be made" }
Set-Location $here; "Done: https://github.com/$repo/releases/tag/$tag"
