# Refreshes Download\SE2BuildPlanner.zip: the ready-to-use plugin that players download from GitHub
# with one click (the README links straight to it), so they never build anything and don't
# have to download the source code. The source stays available through GitHub's Code button.
#
# Run this after changing the code, then commit Download\ together with the code, so the DLL in
# the repo always matches the source next to it.
#
# What it does:
#   1. Builds Release. Release builds are deterministic and make no .pdb, so the DLL carries no
#      paths or user name from this PC (see the PathMap comment in the .csproj).
#   2. Collects only what a player needs in a temporary folder and zips it into Download\:
#        SE2BuildPlanner.dll           the plugin itself
#        0Harmony.dll           Harmony, the patching library the plugin loads; it must sit next
#                               to the plugin DLL
#        0Harmony-LICENSE.txt   Harmony's MIT licence, which has to travel with 0Harmony.dll
#        launch.cmd, launch.ps1, find-game.ps1, built-for.txt
#                               the double-click launcher and the game build it needs
#        README.md              this repo's README, so the instructions travel with the zip
#   3. Checks that nothing from the game ended up in the zip. The game's DLLs are referenced
#      from the player's own install (Private=false in the .csproj), so they are never copied
#      to bin, but this guards against a future reference change.
#   4. Zips the files into Download\SE2BuildPlanner.zip.
$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
$name = "SE2BuildPlanner"

# Extra files from the repo root that players need next to the DLL (for example default keys).
$extraFiles = @()

# Whether to include the double-click launcher. The launcher finds the retail game through
# Steam, so multiplayer-playtest copies leave it out: they are started from the playtest's own
# Steam launch options instead (see README).
$withLauncher = $true

# 1. Build Release.
dotnet build $repo -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Release build failed" }
$bin = Join-Path $repo "bin\Release"

# 2. Collect the files in an empty temporary folder (dist\ is git-ignored), so a file dropped
#    from the list doesn't linger.
$out = Join-Path $repo "dist\download-stage"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null
Copy-Item (Join-Path $repo "README.md") $out

Copy-Item (Join-Path $bin "$name.dll") $out
Copy-Item (Join-Path $bin "0Harmony.dll") $out
$harmonyLicense = Join-Path $repo "tools\0Harmony-LICENSE.txt"
if (-not (Test-Path $harmonyLicense)) { throw "tools\0Harmony-LICENSE.txt is missing; it must ship with 0Harmony.dll." }
Copy-Item $harmonyLicense $out
foreach ($f in $extraFiles) { Copy-Item (Join-Path $repo $f) $out }

if ($withLauncher) {
    Copy-Item (Join-Path $repo "tools\launch.cmd") $out
    Copy-Item (Join-Path $repo "tools\launch.ps1") $out
    Copy-Item (Join-Path $repo "tools\find-game.ps1") $out
    # The game build the DLL was compiled against, read from this PC's Game2Dir. The launcher
    # refuses to start an older game, which would fail to load the plugin anyway.
    $props = Join-Path $repo "Game2Dir.local.props"
    if (Test-Path $props) {
        $game2 = ([xml](Get-Content $props -Raw)).Project.PropertyGroup.Game2Dir
        $sim = Join-Path $game2 "Game2.Simulation.dll"
        if (Test-Path $sim) {
            Set-Content (Join-Path $out "built-for.txt") (Get-Item $sim).VersionInfo.FileVersion -Encoding ascii
        }
    }
}

# 3. Never publish game files: stop if a game assembly slipped in.
$gameFiles = Get-ChildItem $out -File | Where-Object { $_.Name -match '^(Game2|VRage|Avalonia|SpaceEngineers)' }
if ($gameFiles) { throw "Game files found - they must never be published: $($gameFiles.Name -join ', ')" }

# 4. Zip it into Download\, replacing anything that was there. Entry names use forward slashes:
#    Compress-Archive in Windows PowerShell 5.1 writes backslashes, which non-Windows unzip
#    tools treat as part of the file name.
$downloadDir = Join-Path $repo "Download"
if (Test-Path $downloadDir) { Remove-Item $downloadDir -Recurse -Force }
New-Item -ItemType Directory $downloadDir | Out-Null
$zip = Join-Path $downloadDir "$name.zip"
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($f in Get-ChildItem $out -File) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $f.Name) | Out-Null
    }
} finally { $archive.Dispose() }

Write-Host "Download\$name.zip refreshed with:"
Get-ChildItem $out -File | ForEach-Object { Write-Host ("  {0,-24} {1,9:N0} bytes" -f $_.Name, $_.Length) }
Remove-Item $out -Recurse -Force


