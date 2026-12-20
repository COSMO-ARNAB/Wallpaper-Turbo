#requires -Version 7.2
# Run from an interactive desktop after building the Release CLI. No settings or IPC writes.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$ReportDirectory,
    [string]$BaselineDirectory,
    [string]$Manifest = "$env:LOCALAPPDATA\WallpaperTurbo\WallpaperManifest.json"
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$PSScriptRoot\target\release\turbo-player.exe").Path
$dir = (New-Item -ItemType Directory -Path $ReportDirectory).FullName
$library = (Get-Content -Raw -LiteralPath $Manifest | ConvertFrom-Json).wallpapers
$cases = [ordered]@{
    '5ED2E388230DA489' = 'fill'     # HEVC 60
    'DEF141F657CF74AF' = 'fit'      # H.264 30
    '9C4E27A514677EFB' = 'stretch'  # HEVC 30
    '49CFD39D798F3641' = 'fill'     # H.264 25
}
function Get-MedianMiB($Samples, $Property) {
    $values = @($Samples | ForEach-Object { [long]$_.$Property } | Sort-Object)
    if ($values.Count -lt 3) { throw "Too few samples for $Property" }
    $mid = $values.Count -shr 1
    return [math]::Round(($values[$mid] + $values[($values.Count - 1 - $mid)]) / 2MB, 2)
}
function Test-PlaybackTrace([string]$Trace, [int]$Rate, [int]$ExpectedFrames) {
    $count = 0
    $pass = 1
    $previous = -1L
    foreach ($line in [IO.File]::ReadLines($Trace)) {
        if ($line.StartsWith('loops=')) {
            return ($pass -eq 2 -and $line -match '^loops=2 seconds=[\d.]+ decoded=(\d+) presented=(\d+) dxgi=(\d+) dropped=(\d+) fps=([\d.]+)$' -and
                [long]$Matches[1] -eq $ExpectedFrames -and $count + [long]$Matches[4] -eq $ExpectedFrames -and
                [long]$Matches[2] -eq $count -and [long]$Matches[3] -eq $count -and
                [math]::Abs([double]$Matches[5] - $Rate) -lt 0.5)
        }
        $frame = $line.Split(',')
        if ($frame.Count -ne 7 -or $frame[0] -ne 'frame' -or [long]$frame[6] -ne ($count + 1) -or
            [long]$frame[3] -le $previous -or ($count -eq 0 -and $frame[1] -ne '1') -or
            [int]$frame[1] -lt $pass -or [int]$frame[1] -gt 2) { return $false }
        if ($count -gt 0 -and [int]$frame[1] -eq $pass -and [long]$frame[2] -le $lastPts) { return $false }
        $lastPts = [long]$frame[2]
        $previous = [long]$frame[3]
        $pass = [int]$frame[1]
        $count++
    }
    return $false
}
$expected = @{ '5ED2E388230DA489'=940; 'DEF141F657CF74AF'=846; '9C4E27A514677EFB'=1252; '49CFD39D798F3641'=6000 }
$files = @{}
foreach ($item in $library) {
    $key = (Get-FileHash -LiteralPath $item.video).Hash.Substring(0,16)
    $files[$key] = $item.video
}
$rows = foreach ($key in $cases.Keys) {
    if (!$files[$key]) { throw "Missing baseline fixture $key" }
    $out = "$dir\$key.trace"
    $log = "$dir\$key.log"
    $p = Start-Process -FilePath $exe -ArgumentList @(
        ('"'+$files[$key]+'"'), '--loops','2','--trace','--layout',$cases[$key],'--gpu','integrated'
    ) -PassThru -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $log
    $stats = @()
    try {
        $timeout = [datetime]::UtcNow.AddMinutes(6)
        while (!$p.WaitForExit(1000)) {
            if ([datetime]::UtcNow -gt $timeout) { throw "Timeout on $key" }
            $pidFilter = "pid_$($p.Id)_"
            $gpu = @(Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -Filter "Name LIKE '$pidFilter%'" |
                Where-Object { $_.Name.StartsWith($pidFilter) })
            $mem = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$($p.Id)"
            if ($null -ne $mem.WorkingSetPrivate) {
                $stats += [pscustomobject]@{
                    utc = [datetime]::UtcNow.ToString('o')
                    privateBytes = $mem.WorkingSetPrivate
                    commitBytes = $mem.PrivateBytes
                    decode = ($gpu | Where-Object Name -Like '*_VideoDecode' | Measure-Object UtilizationPercentage -Maximum).Maximum
                    gpu3D = ($gpu | Where-Object Name -Like '*_3D' | Measure-Object UtilizationPercentage -Maximum).Maximum
                }
            }
        }
        $p.WaitForExit()
        $stats | Export-Csv "$dir\$key.csv"
        if ($p.ExitCode) { throw "$key failed. See $log" }
        $summary = Get-Content $out -Tail 1
        $messages = Get-Content $log -Raw
        if ($messages -notmatch 'rate=(\d+)/1 ' -or !(Test-PlaybackTrace $out $Matches[1] $expected[$key]) -or
            $messages -notmatch 'visible=true foreground_unchanged=true hit_test=-1' -or
            [regex]::Matches($messages,'destroyed=true').Count -ne 2 -or
            $messages -notmatch 'surface=NV12 .+cpu_access=0' -or !($stats | Where-Object decode -gt 0)) {
            throw "Frame, GPU or host verification failed on $key. See $dir"
        }
        $ws = Get-MedianMiB $stats privateBytes
        $commit = Get-MedianMiB $stats commitBytes
        if ($BaselineDirectory -and $key -eq 'DEF141F657CF74AF') {
            $before = Import-Csv -LiteralPath (Join-Path $BaselineDirectory "$key.csv")
            if ($ws -ge (Get-MedianMiB $before privateBytes) -or $commit -ge (Get-MedianMiB $before commitBytes)) {
                throw "4K H.264 must reduce both private working set and commit relative to the original build"
            }
        }
        Write-Host "$key $summary WS=$ws MiB commit=$commit MiB"
        [pscustomobject]@{fixture=$key;layout=$cases[$key];summary=$summary;privateWSMiB=$ws;commitMiB=$commit}
    } finally {
        if (!$p.HasExited) { $p.Kill(); $p.WaitForExit() }
        $p.Dispose()
    }
}
$rows | Export-Csv "$dir\summary.csv"
