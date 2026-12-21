#requires -Version 7.2
param([string]$DataRoot = "$env:LOCALAPPDATA\WallpaperTurbo")
$ErrorActionPreference = 'Stop'
$out = Join-Path $PSScriptRoot '../.codex-build/phase5'
$Manifest = Join-Path $DataRoot 'WallpaperManifest.json'
$videos = @((Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json).wallpapers)
if ($videos.Count -ne 13) { throw 'Supply a manifest containing the 13 baseline videos.' }
# Use the baseline inventory's hash validation without starting or changing playback.
$inventory = & "$PSScriptRoot/../scripts/bench-baseline.ps1" -InventoryOnly -DataRoot $DataRoot -SettingsPath (Join-Path $DataRoot 'appsettings.json') | ConvertFrom-Json
New-Item -ItemType Directory -Force $out | Out-Null
$i = 0
foreach ($fixture in ($inventory.fixtures | Sort-Object key)) {
    $path = $videos[$fixture.userIndex - 1].video
    if (![IO.Path]::IsPathRooted($path)) { $path = Join-Path $DataRoot $path }
    $file = (Get-Item -LiteralPath $path -ErrorAction Stop).FullName
    $seconds = & ffprobe.exe -v error -show_entries format=duration -of csv=p=0 -i $file
    if ($LASTEXITCODE -or [double]$seconds -le 0) { throw 'Cannot read video duration' }
    foreach ($fraction in 0.1,0.35,0.6,0.85) {
        $i++
        $target = Join-Path $out ('{0:D2}.jpg' -f $i)
        $offset = ([double]$seconds * $fraction).ToString('F3',[cultureinfo]::InvariantCulture)
        $temp = Join-Path $out "$([Guid]::NewGuid()).jpg"
        try {
            & ffmpeg.exe -nostdin -v error -ss $offset -i $file -frames:v 1 -vf 'scale=640:360:force_original_aspect_ratio=increase,crop=640:360' -q:v 3 $temp
            if ($LASTEXITCODE -or !(Test-Path -LiteralPath $temp)) { throw "Could not create frame $i" }
            [IO.File]::Move($temp,$target,$true)
        } finally { [IO.File]::Delete($temp) }
    }
}
Write-Host "Prepared $i local frames for both prototypes."
