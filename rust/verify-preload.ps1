#requires -Version 7.2
# Interactive smoke test. Supply two short local hardware-decodable MP4s.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Current,
    [Parameter(Mandatory)] [string]$Next
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path "$PSScriptRoot/target/release/turbo-player.exe").Path
$first = (Resolve-Path -LiteralPath $Current).Path
$second = (Resolve-Path -LiteralPath $Next).Path
$bad = Join-Path ([IO.Path]::GetTempPath()) ("turbo-" + [guid]::NewGuid() + ".mp4")
try {
    Set-Content -LiteralPath $bad -Value 'malformed video'
    foreach ($file in $second,$bad) {
        $log = (& $exe $first --next $file 2>&1 | Out-String)
        if ($LASTEXITCODE -or [regex]::Matches($log,'destroyed=true').Count -ne 2 -or
            $log -notmatch 'loops=(\d+) seconds=[\d.]+ decoded=\d+ presented=(\d+) dxgi=(\d+)' -or
            $Matches[2] -ne $Matches[3]) { throw $log }
        $passes = [int]$Matches[1]
        $shown = [long]$Matches[2]
        if ($file -eq $second) {
            if ($passes -ne 1 -or $log -notmatch 'cut=ready' -or
                $log -notmatch 'next_presented=(\d+) total_dxgi=(\d+)' -or
                [long]$Matches[1] -lt 1 -or $shown + [long]$Matches[1] -ne [long]$Matches[2]) { throw $log }
            Write-Output "Prepared cut passed with $shown + $($Matches[1]) presents"
        } else {
            if ($passes -ne 2 -or $log -notmatch 'preload_failed=.*continuing=current' -or
                $log -match 'cut=ready') { throw $log }
            Write-Output "Malformed preload kept current playback for $passes passes"
        }
    }
} finally {
    Remove-Item -LiteralPath $bad -ErrorAction SilentlyContinue
}
