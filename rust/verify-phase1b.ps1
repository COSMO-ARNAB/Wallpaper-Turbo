#requires -Version 7.2
# Run on an interactive desktop. Fixtures are generated locally with FFmpeg.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReportDirectory,[ValidateRange(20,500)][int]$Switches=20)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$PSScriptRoot/target/release/turbo-player.exe").Path
$dir = (New-Item -ItemType Directory -Path $ReportDirectory).FullName
function New-Fixture([string]$Name,[string]$Source,[string[]]$Options) {
    & ffmpeg -v error -f lavfi -i $Source @Options -y "$dir/$Name"
    if ($LASTEXITCODE) { throw "FFmpeg failed for $Name" }
}
New-Fixture red.png 'color=red:s=640x360' @('-frames:v','1')
New-Fixture blue.png 'color=blue:s=640x360' @('-frames:v','1')
New-Fixture loop.mp4 'color=red:s=640x360:r=30:d=1' @('-c:v','libx264','-pix_fmt','yuv420p')
New-Fixture test.mkv 'testsrc2=s=640x360:r=25:d=1' @('-c:v','libx264')
New-Fixture unknown.mkv 'color=red:s=320x180:d=1' @('-c:v','ffv1')
New-Fixture profile.mp4 'testsrc2=s=320x180:d=1' @('-c:v','libx264','-pix_fmt','yuv444p10le')
New-Fixture anim.gif 'testsrc2=s=320x180:r=8:d=1' @()
Set-Content "$dir/bad.mp4" 'malformed'
function Test-Clip([string]$Name,[string[]]$Flags,[string[]]$Patterns,[switch]$Reject) {
    $out = (& $exe @Flags 2>&1 | Out-String)
    $exit = $LASTEXITCODE
    Set-Content -LiteralPath "$dir/$Name.log" -Value $out
    if (($exit -ne 0) -ne [bool]$Reject -or [regex]::Matches($out,'destroyed=true').Count -lt 2) { throw $out }
    foreach ($pattern in $Patterns) { if ($out -notmatch $pattern) { throw "$pattern missing from $out" } }
    Write-Host "$Name passed"
}
Push-Location $dir
try {
    Test-Clip fade @('loop.mp4','--loops','3','--next','blue.png','--fade-ms','1000') @('decoded=90','fade_ms=1000 draws=[1-9]','image=wic','next_presented=1')
    Test-Clip cut @('red.png','--next','blue.png','--simulate-pressure','--fade-ms','300') @('next_presented=1 total_dxgi=2')
    Test-Clip software @('loop.mp4','--software') @('decode=software_upload','decoded=30')
    Test-Clip gif @('anim.gif','--loops','2') @('image=gif','decoded=16')
    Test-Clip mkv @('test.mkv') @('import=mkv','decoded=25')
    Test-Clip reset @('loop.mp4','--simulate-loss','10','--trace') @('rebuild position=[1-9]','decoded=21','(?s)rebuild position=(\d+).*?frame,1,\1,0,')
    Test-Clip codec @('unknown.mkv') @('unsupported_media') -Reject
    Test-Clip profile @('profile.mp4') @('unsupported_media') -Reject
    Test-Clip malformed @('bad.mp4') @('unsupported_media') -Reject
    Test-Clip fallback @('loop.mp4','--next','bad.mp4') @('preload_failed=','loops=2','decoded=60')
} finally { Pop-Location }


# Exercise the real window message path without changing the user's display.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TurboDisplayProbe {
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr w,uint msg,IntPtr wp,IntPtr lp);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr w,out uint pid);
}
'@
$info = [Diagnostics.ProcessStartInfo]::new($exe)
$info.WorkingDirectory = $dir
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardError = $true
$info.Arguments = 'loop.mp4 --loops 10 --listen --next test.mkv --fade-ms 300'
$proc = [Diagnostics.Process]::Start($info)
$records = [Collections.Generic.List[string]]::new()
function Wait-PlayerEvent([string]$Pattern) {
    $until = [datetime]::UtcNow.AddSeconds(12)
    while ([datetime]::UtcNow -lt $until) {
        $line = $proc.StandardError.ReadLineAsync()
        if (!$line.Wait(8000) -or $null -eq $line.Result) { break }
        $records.Add($line.Result)
        if ($line.Result -match $Pattern) { return $line.Result }
    }
    throw "Missing event $Pattern"
}
try {
    $null = Wait-PlayerEvent 'first_present_ms'
    $proc.StandardInput.WriteLine("bad.mp4`nanim.gif`nblue.png")
    $null = Wait-PlayerEvent 'preload_cancelled'
    $null = Wait-PlayerEvent 'cut=ready size=\(640, 360\)'
    $samples = foreach ($i in 1..$Switches) {
        $proc.StandardInput.WriteLine(@('blue.png','red.png')[$i % 2])
        $null = Wait-PlayerEvent 'cut=ready'
        Start-Sleep -Milliseconds 80
        $proc.Refresh()
        [pscustomobject]@{switch=$i;handles=$proc.HandleCount;commitMiB=[math]::Round($proc.PrivateMemorySize64/1MB,2);threads=$proc.Threads.Count}
    }
    $samples | Export-Csv "$dir/resources.csv"
    $warm = $samples | Select-Object -Skip 5
    if ($samples[-1].handles -gt $warm[0].handles+8 -or $samples[-1].commitMiB -gt $warm[0].commitMiB+16 -or $samples[-1].threads -gt $warm[0].threads+3) { throw 'Resource growth after warm-up' }
    $videos = foreach ($i in 1..20) {
        $proc.StandardInput.WriteLine("test.mkv")
        $null = Wait-PlayerEvent 'import=mkv'
        $null = Wait-PlayerEvent 'cut=ready'
        Start-Sleep -Milliseconds 80
        $proc.Refresh()
        [pscustomobject]@{switch=$i;handles=$proc.HandleCount;commitMiB=[math]::Round($proc.PrivateMemorySize64/1MB,2);threads=$proc.Threads.Count}
    }
    $videos | Export-Csv "$dir/video-resources.csv"
    if ($videos[-1].handles -gt $videos[5].handles+8 -or $videos[-1].commitMiB -gt $videos[5].commitMiB+16) { throw 'Video resource growth after warm-up' }
    $child = $records | Where-Object { $_ -match '^child=' } | Select-Object -Last 1
    if ($child -notmatch '0x([a-fA-F0-9]+)') { throw 'No test HWND' }
    $hwnd = [IntPtr]::new([Convert]::ToInt64($Matches[1],16))
    [uint32]$owner = 0
    [void][TurboDisplayProbe]::GetWindowThreadProcessId($hwnd,[ref]$owner)
    if ($owner -ne $proc.Id -or ![TurboDisplayProbe]::PostMessageW($hwnd,126,0,0)) { throw 'Display simulation failed' }
    $null = Wait-PlayerEvent 'rebuild position='
    $null = Wait-PlayerEvent 'first_present_ms'
    if (!$proc.WaitForExit(8000) -or $proc.ExitCode) { throw 'Playback failed after display event' }
    $records.Add($proc.StandardError.ReadToEnd())
    Write-Host "Rapid switch, $Switches fades, resource check and display recovery passed"
} finally {
    if (!$proc.HasExited) { $proc.Kill(); $proc.WaitForExit() }
    $records | Set-Content "$dir/switch.log"
    $proc.Dispose()
}
