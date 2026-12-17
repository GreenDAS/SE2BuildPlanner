# Publishes a GitHub Release of this plugin, so players can download it ready to use without
# the source code. The README's download link (releases/latest/download/SE2BuildPlanner.zip) always
# points at the newest release.
#
# Usage, in PowerShell in this folder:
#   .\publish-release.ps1 -Version 0.2.0            build, zip and publish release v0.2.0
#   .\publish-release.ps1 -Version 0.2.0 -ZipOnly   only make dist\SE2BuildPlanner.zip (nothing uploaded)
#
# Commit and push your code first. The release is tagged on the commit that is on GitHub, so
# the DLL in the release always matches the source there; the script stops if they differ.
#
# What it does:
#   1. Builds Release. Release builds are deterministic and make no .pdb, so the DLL carries no
#      paths or user name from this PC (see the PathMap comment in the .csproj).
#   2. Collects only what a player needs in a temporary folder:
#        SE2BuildPlanner.dll           the plugin itself
#        0Harmony.dll           Harmony, the patching library the plugin loads; it must sit next
#                               to the plugin DLL
#        0Harmony-LICENSE.txt   Harmony's MIT licence, which has to travel with 0Harmony.dll
#        launch.cmd, launch.ps1, find-game.ps1, built-for.txt
#                               the double-click launcher and the game build it needs
#        README.txt             this repo's README as plain text, so the instructions travel
#                               with the zip (players may have nothing that shows Markdown)
#        LICENSE.txt            the plugin's MIT licence
#        THIRD-PARTY-NOTICES.txt  Keen's MIT licence for SE2Core, which is compiled into the DLL
#   3. Checks that nothing from the game ended up in it. The game's DLLs are referenced from
#      the player's own install (Private=false in the .csproj), so they are never copied to
#      bin, but this guards against a future reference change.
#   4. Zips the files into dist\SE2BuildPlanner.zip (dist\ is git-ignored).
#   5. Creates the release v<Version> on GitHub and uploads the zip to it. It signs in with the
#      GitHub sign-in git already saved on this PC (Git Credential Manager), read through
#      "git credential fill". The token stays in memory and is only sent to GitHub.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [switch]$ZipOnly,
    # Optional "what's new" text, put at the top of the release notes.
    [string]$Notes = ""
)
$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
$name = "SE2BuildPlanner"

# Whether to include the double-click launcher. The launcher finds the retail game through
# Steam, so multiplayer-playtest copies leave it out: they are started from the playtest's own
# Steam launch options instead (see README).
$withLauncher = $true

# Players may not have anything that shows Markdown nicely, so notes in the zip are plain
# .txt files. This turns README.md into readable plain text: headings get an underline,
# links become "text (address)", and Markdown marks (**, `, code fences) are dropped.
function ConvertTo-PlainText([string]$markdown) {
    $lines = foreach ($line in ($markdown -replace "`r`n", "`n") -split "`n") {
        if ($line -match '^\s*```') { continue }
        $line = [regex]::Replace($line, '\[([^\]]+)\]\((#[^)]*)\)', '$1')        # links inside this page
        $line = [regex]::Replace($line, '\[([^\]]+)\]\(([^)]+)\)', '$1 ($2)')    # other links
        $line = $line.Replace('**', '').Replace('`', '')
        if ($line -match '^(#{1,6})\s+(.*)$') {
            $title = $Matches[2]
            $title
            $(if ($Matches[1].Length -eq 1) { '=' } else { '-' }) * $title.Length
        } else { $line }
    }
    # CRLF line endings so old Notepad shows the lines correctly too.
    return ($lines -join "`r`n")
}
# Before building anything for a release, make sure the code here is exactly what is on GitHub.
if (-not $ZipOnly) {
    if (git -C $repo status --porcelain) { throw "There are uncommitted changes. Commit and push them first." }
    git -C $repo fetch -q origin main
    if ((git -C $repo rev-parse HEAD) -ne (git -C $repo rev-parse origin/main)) {
        throw "This folder and GitHub's main branch differ. Push (or pull) first."
    }
}

# 1. Build Release.
dotnet build $repo -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Release build failed" }
$bin = Join-Path $repo "bin\Release"

# 2. Collect the files in an empty temporary folder, so nothing left over gets zipped.
$dist = Join-Path $repo "dist"
$stage = Join-Path $dist "release-stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory $stage | Out-Null

Copy-Item (Join-Path $bin "$name.dll") $stage
Copy-Item (Join-Path $bin "0Harmony.dll") $stage
# GreensUtil.dll is NOT bundled (Dan's rule, 2026-12-17): players install greensutil separately
# from https://github.com/GreenDAS/GreensUtil/releases/latest and load it first in -plugins:.
$harmonyLicense = Join-Path $repo "tools\0Harmony-LICENSE.txt"
if (-not (Test-Path $harmonyLicense)) { throw "tools\0Harmony-LICENSE.txt is missing; it must ship with 0Harmony.dll." }
Copy-Item $harmonyLicense $stage
$readme = ConvertTo-PlainText (Get-Content (Join-Path $repo "README.md") -Raw -Encoding UTF8)
[IO.File]::WriteAllText((Join-Path $stage "README.txt"), $readme, (New-Object Text.UTF8Encoding $false))
Copy-Item (Join-Path $repo "LICENSE") (Join-Path $stage "LICENSE.txt")
Copy-Item (Join-Path $repo "THIRD-PARTY-NOTICES.txt") $stage

if ($withLauncher) {
    Copy-Item (Join-Path $repo "tools\launch.cmd") $stage
    Copy-Item (Join-Path $repo "tools\launch.ps1") $stage
    Copy-Item (Join-Path $repo "tools\find-game.ps1") $stage
    # The game build the DLL was compiled against, read from this PC's Game2Dir. The launcher
    # refuses to start an older game, which would fail to load the plugin anyway.
    $props = Join-Path $repo "Game2Dir.local.props"
    if (Test-Path $props) {
        $game2 = ([xml](Get-Content $props -Raw)).Project.PropertyGroup.Game2Dir
        $sim = Join-Path $game2 "Game2.Simulation.dll"
        if (Test-Path $sim) {
            Set-Content (Join-Path $stage "built-for.txt") (Get-Item $sim).VersionInfo.FileVersion -Encoding ascii
        }
    }
}

# 3. Never publish game files: stop if a game assembly slipped in.
$gameFiles = Get-ChildItem $stage -File | Where-Object { $_.Name -match '^(Game2|VRage|Avalonia|SpaceEngineers)' }
if ($gameFiles) { throw "Game files found - they must never be published: $($gameFiles.Name -join ', ')" }
# greensutil is its own release: stop if a copy slipped in.
if (Test-Path (Join-Path $stage "GreensUtil.dll")) { throw "GreensUtil.dll must not be in the zip: players install greensutil separately." }

# 4. Zip. Entry names are plain file names: Compress-Archive in Windows PowerShell 5.1 writes
#    backslashes, which non-Windows unzip tools treat as part of the file name.
$zip = Join-Path $dist "$name.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($f in Get-ChildItem $stage -File) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $f.Name) | Out-Null
    }
} finally { $archive.Dispose() }
Write-Host "$zip made with:"
Get-ChildItem $stage -File | ForEach-Object { Write-Host ("  {0,-24} {1,9:N0} bytes" -f $_.Name, $_.Length) }
Remove-Item $stage -Recurse -Force
if ($ZipOnly) { return }

# 5. Publish. "owner/repo" comes from the origin remote, e.g. https://github.com/GreenDAS/SE2BuildPlanner.git
$remote = git -C $repo remote get-url origin
if ($remote -notmatch 'github\.com[/:]([^/]+/[^/]+?)(\.git)?$') { throw "origin is not a GitHub repo: $remote" }
$slug = $Matches[1]

# Ask git for the saved GitHub sign-in. The request goes to git from a small temporary file
# (it holds no secret), because text piped from Windows PowerShell reaches git with an
# encoding marker in front, and git then rejects the request.
$request = [IO.Path]::GetTempFileName()
[IO.File]::WriteAllText($request, "protocol=https`nhost=github.com`n`n", (New-Object Text.ASCIIEncoding))
$cred = cmd /c "git credential fill < `"$request`""
Remove-Item $request
$token = ($cred | Where-Object { $_ -like 'password=*' } | Select-Object -First 1) -replace '^password=', ''
if (-not $token) { throw "No saved GitHub sign-in found. Push once with git so it signs you in, then try again." }

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$headers = @{ Authorization = "token $token"; Accept = "application/vnd.github+json"; "User-Agent" = "$name-publish-release" }
$tag = "v$Version"
$body = @{
    tag_name         = $tag
    target_commitish = (git -C $repo rev-parse HEAD)
    name             = "$name $tag"
    body             = $(if ($Notes) { "$Notes`n`n" } else { "" }) +
                       "Ready to use: download **$name.zip** below, unzip it, and follow the steps in README.txt. You don't need the source code files.`n`n" +
                       "GreensUtil is NOT included: install it separately from https://github.com/GreenDAS/GreensUtil/releases/latest and load GreensUtil.dll first in ``-plugins:``.`n`n" +
                       "Plugins should ideally not be used in Keen's playtests, because they can interfere with the data Keen collects there. Use them there at your own discretion."
} | ConvertTo-Json
$release = Invoke-RestMethod -Method Post -Uri "https://api.github.com/repos/$slug/releases" -Headers $headers -Body $body -ContentType "application/json"
Invoke-RestMethod -Method Post -Uri "https://uploads.github.com/repos/$slug/releases/$($release.id)/assets?name=$name.zip" `
    -Headers $headers -InFile $zip -ContentType "application/zip" | Out-Null
Write-Host "Published $($release.html_url)"

