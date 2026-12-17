# Starts Space Engineers 2 (retail, Steam) with the SE2BuildPlanner.dll sitting next to this script.
# A plugin needs the game build it was made for or newer - an older game refuses it. package.ps1
# records that build in built-for.txt; if Steam's install is older, update the game in Steam.
$ErrorActionPreference = "Stop"
$plugin = Join-Path $PSScriptRoot "SE2BuildPlanner.dll"
if (-not (Test-Path $plugin)) { throw "SE2BuildPlanner.dll not found next to this script." }
# SE2BuildPlanner needs greensutil (GreensUtil.dll), which is NOT in this zip: install it separately from
# https://github.com/GreenDAS/GreensUtil/releases/latest. Looked for next to this script, then in a
# GreensUtil folder beside this plugin's folder. It must come FIRST in -plugins:.
$greens = @((Join-Path $PSScriptRoot "GreensUtil.dll"),
            (Join-Path (Split-Path $PSScriptRoot -Parent) "GreensUtil\GreensUtil.dll")) |
          Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $greens) {
    throw "GreensUtil.dll not found. Download GreensUtil.zip from https://github.com/GreenDAS/GreensUtil/releases/latest and unzip it next to this script, or into a GreensUtil folder beside this plugin's folder."
}
$minVersion = [version]"0.0"
$builtFor = Join-Path $PSScriptRoot "built-for.txt"
if (Test-Path $builtFor) { [void][version]::TryParse((Get-Content $builtFor -Raw).Trim(), [ref]$minVersion) }

# Judge by output, not $LASTEXITCODE: a script that succeeds without calling exit leaves it unset,
# and in a fresh PowerShell an unset (null) exit code is -ne 0.
$line = & (Join-Path $PSScriptRoot "find-game.ps1") | Select-Object -First 1
if ($line -notmatch '^Steam\|') { throw "$line" }
$p = $line -split '\|'
$gameDir = $p[1]
$version = $null
[void][version]::TryParse($p[2], [ref]$version)
if ($version -and $version -lt $minVersion) {
    throw "This plugin needs Space Engineers 2 $minVersion or newer; Steam has $version installed. Update the game in Steam and run again."
}

$gameExe = Join-Path $gameDir "SpaceEngineers2.exe"
Write-Host "Game:   $gameExe ($version)"
Write-Host "Plugin: $plugin"
Write-Host "Needs:  $greens"
Write-Host "Log:    $env:APPDATA\SpaceEngineers2\BuildPlanner\"
# Launching the exe directly is fine: the game asks Steam to relaunch it and -plugins: survives.
Start-Process $gameExe -WorkingDirectory $gameDir -ArgumentList "`"-plugins:$greens;$plugin`""
