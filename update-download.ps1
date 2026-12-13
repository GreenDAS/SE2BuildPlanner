# Refreshes the Download\ folder: the ready-to-use files that players download from GitHub, so
# they never have to build the plugin themselves.
#
# Run this after changing the code, then commit Download\ together with the code, so the DLL in
# the repo always matches the source next to it.
#
# What it does:
#   1. Builds Release. Release builds are deterministic and make no .pdb, so the DLL carries no
#      paths or user name from this PC (see the PathMap comment in the .csproj).
#   2. Empties Download\ and copies in only what a player needs:
#        SE2BuildPlanner.dll           the plugin itself
#        0Harmony.dll           Harmony, the patching library the plugin loads; it must sit next
#                               to the plugin DLL
#        0Harmony-LICENSE.txt   Harmony's MIT licence, which has to travel with 0Harmony.dll
#        launch.cmd, launch.ps1, find-game.ps1, built-for.txt
#                               the double-click launcher and the game build it needs
#   3. Checks that nothing from the game ended up in Download\. The game's DLLs are referenced
#      from the player's own install (Private=false in the .csproj), so they are never copied
#      to bin, but this guards against a future reference change.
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

# 2. Start from an empty Download\ so a file dropped from the list doesn't linger.
$out = Join-Path $repo "Download"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $out | Out-Null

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
if ($gameFiles) { throw "Game files found in Download\ - remove them before committing: $($gameFiles.Name -join ', ')" }

Write-Host "Download\ refreshed:"
Get-ChildItem $out -File | ForEach-Object { Write-Host ("  {0,-24} {1,9:N0} bytes" -f $_.Name, $_.Length) }

