#requires -Version 7.2
<#
.SYNOPSIS
    Runs isolated Phase 3 reliability, pause-latency, Explorer recovery, 1,000-swap leak, and soak checks
    against sandboxed turbo-supervisor.exe + turbo-daemon.exe without modifying installed Wallpaper Turbo state.
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [int]$PauseTrials = 5,
    [int]$RecoveryTrials = 3,
    [int]$Swaps = 1000,
    [int]$SampleEvery = 50,
    [int]$SoakSeconds = 0,
    [switch]$SkipPauseLatency,
    [switch]$SkipRecovery,
    [switch]$SkipSwapStress,
    [string]$OutDir = '.codex-build/phase3-results'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$bin = Join-Path $root '.codex-build/phase3-bin'
$state = Join-Path $bin 'test-state'
$assets = Join-Path $root '.codex-build/phase3-assets'
$resultsDir = if ([IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $root $OutDir }
New-Item -ItemType Directory -Force $bin, $state, $assets, $resultsDir | Out-Null

if (!$SkipBuild) {
    Write-Host 'Building sandbox turbo-bridge and turbo-bench (Release)...'
    cargo build --manifest-path "$root/rust/Cargo.toml" -p turbo-bridge --features sandbox --release --locked --target-dir "$root/.codex-build/phase3-cargo"
    if ($LASTEXITCODE -ne 0) { throw 'cargo build turbo-bridge failed' }
    cargo build --manifest-path "$root/rust/Cargo.toml" -p turbo-bench --release --locked --target-dir "$root/.codex-build/phase3-cargo"
    if ($LASTEXITCODE -ne 0) { throw 'cargo build turbo-bench failed' }
    Copy-Item "$root/.codex-build/phase3-cargo/release/turbo-daemon.exe" $bin -Force
    Copy-Item "$root/.codex-build/phase3-cargo/release/turbo-supervisor.exe" $bin -Force
    Copy-Item "$root/.codex-build/phase3-cargo/release/turbo-bench.exe" $bin -Force
}

$benchExe = Join-Path $bin 'turbo-bench.exe'
$supExe = Join-Path $bin 'turbo-supervisor.exe'

# Build synthetic static PNG (1920x1080) and animated 4-frame GIF for mixed-media swap testing.
$pngPath = Join-Path $assets 'still-1080p.png'
$gifPath = Join-Path $assets 'anim-4frame.gif'
if (!(Test-Path $pngPath)) {
    Add-Type -AssemblyName System.Drawing
    $bmp = [System.Drawing.Bitmap]::new(1920, 1080)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $gfx.Clear([System.Drawing.Color]::FromArgb(255, 22, 48, 86))
    $gfx.Dispose()
    $bmp.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}
if (!(Test-Path $gifPath)) {
    # Minimal valid 4-frame 16x16 animated GIF89a with NETSCAPE2.0 loop extension.
    $bytes = [System.Collections.Generic.List[byte]]::new()
    $bytes.AddRange([Text.Encoding]::ASCII.GetBytes('GIF89a'))
    # Logical screen descriptor: 16x16, global color table (4 colors = 2^(1+1)), bg=0, aspect=0
    $bytes.AddRange([byte[]]@(16,0, 16,0, 0x91, 0, 0))
    # Global color table (4 RGB triplets)
    $bytes.AddRange([byte[]]@(20,40,80, 40,120,180, 180,80,40, 60,160,90))
    # NETSCAPE2.0 infinite loop application extension
    $bytes.AddRange([byte[]]@(0x21,0xFF,0x0B))
    $bytes.AddRange([Text.Encoding]::ASCII.GetBytes('NETSCAPE2.0'))
    $bytes.AddRange([byte[]]@(3,1,0,0,0))
    foreach ($colorIdx in 0..3) {
        # Graphic Control Extension (delay 50ms = 5 centiseconds)
        $bytes.AddRange([byte[]]@(0x21,0xF9,4, 0x04, 5,0, 0, 0))
        # Image Descriptor: 16x16 at (0,0)
        $bytes.AddRange([byte[]]@(0x2C, 0,0, 0,0, 16,0, 16,0, 0))
        # LZW min code size = 2; uncompressed clear+literal stream for 16*16=256 pixels in 4-pixel blocks
        # Simplest valid LZW for 2x2 sub-image at (0,0) works cleanly and updates canvas.
        $bytes.RemoveRange($bytes.Count - 5, 5)
        $bytes.AddRange([byte[]]@(2,0, 2,0, 0))
        # Min code size 2 -> clear=4, end=5. Codes (3-bit): 4, c, c, c, c, 5 => 18 bits = 3 bytes
        $c = [byte]$colorIdx
        $bits = 4 -bor ($c -shl 3) -bor ($c -shl 6) -bor ($c -shl 9) -bor ($c -shl 12) -bor (5 -shl 15)
        $b0 = [byte]($bits -band 0xFF)
        $b1 = [byte](($bits -shr 8) -band 0xFF)
        $b2 = [byte](($bits -shr 16) -band 0xFF)
        $bytes.AddRange([byte[]]@(2, 3, $b0, $b1, $b2, 0))
    }
    $bytes.Add(0x3B) # Trailer
    [IO.File]::WriteAllBytes($gifPath, $bytes.ToArray())
}

# Build mixed manifest from existing user fixtures (read-only) + PNG + GIF.
$userManifestPath = "$env:LOCALAPPDATA\WallpaperTurbo\WallpaperManifest.json"
$entries = [System.Collections.Generic.List[object]]::new()
if (Test-Path $userManifestPath) {
    $userLib = @((Get-Content $userManifestPath -Raw | ConvertFrom-Json).wallpapers)
    # Pick representative codecs: 4K30 H.264 (#1), 4K30 HEVC (#3), 1080p25 H.264 (#9), 4K60 HEVC (#10)
    foreach ($idx in @(0, 2, 8, 9)) {
        if ($idx -lt $userLib.Count -and (Test-Path $userLib[$idx].video)) {
            $w = $userLib[$idx]
            $entries.Add(@{ id = $w.id; title = $w.title; video = $w.video; layout = 0 })
        }
    }
}
if ($entries.Count -eq 0) {
    $entries.Add(@{ id = 'a'; title = 'Test A'; video = (Resolve-Path "$root/.codex-build/a.mp4").Path; layout = 0 })
    $entries.Add(@{ id = 'b'; title = 'Test B'; video = (Resolve-Path "$root/.codex-build/b.mp4").Path; layout = 0 })
}
$entries.Add(@{ id = 'still-png'; title = 'Synthetic 1080p PNG'; video = $pngPath; layout = 0 })
$entries.Add(@{ id = 'anim-gif'; title = 'Synthetic Animated GIF'; video = $gifPath; layout = 0 })

@{ wallpapers = $entries } | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $state 'WallpaperManifest.json') -Encoding utf8NoBOM
Write-Host "Prepared mixed sandbox manifest with $($entries.Count) items (videos + PNG + GIF)."

$pipeName = "WallpaperTurbo_IPC_${PID}_$([Guid]::NewGuid().ToString('N'))"
$owner = Start-Process $supExe -ArgumentList "--wallpaper 1 --silent --pipe-name $pipeName --pause-mode None --mute-audio true" -PassThru -WindowStyle Hidden
$daemonPid = 0
try {
    # Wait for turbo-daemon readiness
    for ($i = 0; $i -lt 150; $i++) {
        if ($owner.HasExited) {
            $fault = if (Test-Path "$state/bridge-fault.json") { Get-Content "$state/bridge-fault.json" -Raw } else { 'no fault file' }
            throw "Supervisor exited early: $fault"
        }
        if (Test-Path "$state/bridge-status.json") {
            $st = Get-Content "$state/bridge-status.json" -Raw | ConvertFrom-Json
            if ($st.supervisor -eq $owner.Id -and $st.engine -eq 'turbo-daemon.exe') {
                $as = Get-Content "$state/active_state.json" -Raw | ConvertFrom-Json
                if ($as.ProcessId -eq $st.pid -and $as.IsReady) {
                    $daemonPid = [int]$st.pid
                    Write-Host "Sandboxed turbo-daemon ready: daemon PID $daemonPid, supervisor PID $($owner.Id)"
                    break
                }
            }
        }
        Start-Sleep -Milliseconds 100
    }
    if ($daemonPid -eq 0) { throw 'Timed out waiting for sandboxed turbo-daemon readiness' }

    if (!$SkipPauseLatency) {
        Write-Host "`n--- Running pause-latency ($PauseTrials trials) ---"
        & $benchExe pause-latency --pipe $pipeName --daemon-pid $daemonPid --trials $PauseTrials --cover-secs 3 --out (Join-Path $resultsDir 'pause-latency.json')
        if ($LASTEXITCODE -ne 0) { throw 'pause-latency check failed' }
    }

    if (!$SkipRecovery) {
        Write-Host "`n--- Running explorer-recovery ($RecoveryTrials trials) ---"
        & $benchExe explorer-recovery --pipe $pipeName --daemon-pid $daemonPid --trials $RecoveryTrials --out (Join-Path $resultsDir 'explorer-recovery.json')
        if ($LASTEXITCODE -ne 0) { throw 'explorer-recovery check failed' }
    }

    if (!$SkipSwapStress) {
        Write-Host "`n--- Running swap-stress ($Swaps mixed swaps, sample every $SampleEvery) ---"
        & $benchExe swap-stress --pipe $pipeName --daemon-pid $daemonPid --supervisor-pid $owner.Id --count $entries.Count --swaps $Swaps --sample-every $SampleEvery --warmup ([math]::Min(100, [math]::Max(10, [int]($Swaps / 10)))) --out (Join-Path $resultsDir 'swap-stress.json')
        if ($LASTEXITCODE -ne 0) { throw 'swap-stress check failed' }
    }

    if ($SoakSeconds -gt 0) {
        Write-Host "`n--- Running soak ($SoakSeconds seconds) ---"
        $interval = [math]::Max(5, [math]::Min(60, [int]($SoakSeconds / 4)))
        & $benchExe soak --pipe $pipeName --daemon-pid $daemonPid --supervisor-pid $owner.Id --count $entries.Count --duration-secs $SoakSeconds --sample-every-secs $interval --out (Join-Path $resultsDir 'soak.json')
        if ($LASTEXITCODE -ne 0) { throw 'soak check failed' }
    }

    Write-Host "`nAll requested Phase 3 reliability checks PASSED."
} finally {
    if (!$owner.HasExited) {
        Start-Process $supExe -ArgumentList '--stop' -Wait -WindowStyle Hidden
        if (!$owner.WaitForExit(5000)) {
            $owner.Kill()
        }
    }
}
