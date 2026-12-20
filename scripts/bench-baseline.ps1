#requires -Version 7.2
# Passive by default. Only -SweepDirectory opts into live wallpaper changes.
[CmdletBinding()]
param(
    [ValidateSet('Installed','Repository','Rust')] [string]$Baseline = 'Installed',
    [ValidateRange(1,3600)] [int]$Samples = 10,
    [switch]$InventoryOnly,
    [string]$SweepDirectory,
    [ValidateRange(1,13)] [int[]]$Indices = (1..13),
    [string]$OutputPath,
    [string]$DataRoot = "$env:LOCALAPPDATA\WallpaperTurbo",
    [string]$SettingsPath = "$env:LOCALAPPDATA\WallpaperTurbo\appsettings.json"
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$version = switch ($Baseline) { 'Installed' { '2.1.0' } 'Repository' { '2.1.5' } 'Rust' { '0.1.0-rust' } }
$expected = @(
    '0E79DE715315E2F3','11CA6C85FE4A3370','1E2363C52F00B2E2','472FF4835DCE5091',
    '49CFD39D798F3641','51670E33538E0FDF','5ED2E388230DA489','68D7740FC5CEF3CC',
    '820D36B90433EF56','9C4E27A514677EFB','A555E24AC92A26C7','B3D1ED626B62E699','DEF141F657CF74AF'
)
function Read-BaselineJson($Name) {
    Get-Content -Raw -LiteralPath (Join-Path $DataRoot $Name) | ConvertFrom-Json
}
function Get-BaselineState {
    $state = Read-BaselineJson active_state.json
    if ($state.ProcessId -ne $engine.Id -or !$state.IsReady -or
        [Math]::Abs(([DateTimeOffset]::UtcNow - [DateTimeOffset]$state.UpdatedAtUtc).TotalMinutes) -gt 5) {
        throw 'Engine identity, freshness or first-frame readiness check failed.'
    }
    return $state
}
function Get-GpuPeak($Rows, $Kind) {
    $values = @($Rows | Where-Object { $_.Name.EndsWith("_engtype_$Kind") })
    if ($values.Count) { ($values | Measure-Object UtilizationPercentage -Maximum).Maximum }
}
function Get-ProcessSample($Process) {
    $Process.Refresh()
    $counter = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$($Process.Id)"
    if ($null -eq $counter.WorkingSetPrivate) { throw "Missing counters for $($Process.Id)" }
    $gpu = try {
        Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine -Filter "Name LIKE 'pid_$($Process.Id)_%'" |
            Where-Object { $_.Name.StartsWith("pid_$($Process.Id)_") }
    } catch { $null }
    [ordered]@{
        privateWorkingSetBytes = $counter.WorkingSetPrivate
        privateCommitBytes = $counter.PrivateBytes
        handles = $counter.HandleCount
        cpuMachinePercent = [math]::Round($counter.PercentProcessorTime / [Environment]::ProcessorCount, 3)
        gpu3DPeakPercent = Get-GpuPeak $gpu '3D'
        gpuDecodePeakPercent = Get-GpuPeak $gpu 'VideoDecode'
    }
}

function Invoke-BenchmarkCommand([string]$Command) {
    if ($engine.HasExited) { throw 'Benchmark engine exited.' }
    $client = [IO.Pipes.NamedPipeClientStream]::new('.', $state.IpcPipeName, 'InOut', 'Asynchronous')
    try {
        $client.Connect(150)
        $writer = [IO.StreamWriter]::new($client)
        $writer.WriteLine($Command)
        $writer.Flush()
        $reader = [IO.StreamReader]::new($client)
        $reply = $reader.ReadLineAsync()
        if (!$reply.Wait(1500)) { throw "IPC timeout for $Command" }
        $reply.Result
    } finally { $client.Dispose() }
}
function Set-BenchmarkWallpaper([int]$Index) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $reply = Invoke-BenchmarkCommand "swap $Index"
    if ($reply -ne 'success') { throw "Swap failed for $Index. $reply" }
    do {
        Start-Sleep -Milliseconds 50
        $reply = Invoke-BenchmarkCommand "is-ready $Index"
        # The pipe can become ready just before the first-frame state file is replaced.
        $current = Read-BaselineJson active_state.json
        if ($timer.ElapsedMilliseconds -gt 10000) { throw "First frame timeout for $Index" }
    } until ($reply -eq "ready $Index" -and $current.IsReady -and $current.ActiveWallpaperIndex -eq $Index)
    $current = Get-BaselineState
    if ($current.ActiveWallpaperIndex -ne $Index -or $current.ActiveWallpaperTitle -ne $library[$Index-1].title) {
        throw 'First frame and active state disagree.'
    }
    $timer.ElapsedMilliseconds
}
function Measure-FixtureWindow([int]$Index, [int]$Count) {
    # Prime rate counters after the four-second warmup. Keep CIM queries out of this loop.
    $procCounterName = if ($Baseline -eq 'Rust') { 'turbo-daemon' } else { 'WallpaperTurbo.AppRunner' }
    $private = [Diagnostics.PerformanceCounter]::new('Process','Working Set - Private',$procCounterName)
    $supPrivate = $null
    if ($Baseline -eq 'Rust' -and $supervisor -and !$supervisor.HasExited) {
        try {
            $supPrivate = [Diagnostics.PerformanceCounter]::new('Process','Working Set - Private','turbo-supervisor')
            [void]$supPrivate.NextValue()
        } catch { $supPrivate = $null }
    }
    $category = [Diagnostics.PerformanceCounterCategory]::new('GPU Engine')
    $counters = [Collections.Generic.List[Diagnostics.PerformanceCounter]]::new()
    try {
        foreach ($name in $category.GetInstanceNames()) {
            if ($name -match "^pid_$($engine.Id)_.*_engtype_(3D|VideoDecode)$") {
                $counter = [Diagnostics.PerformanceCounter]::new('GPU Engine','Utilization Percentage',$name)
                $counters.Add($counter)
                [void]$counter.NextValue()
            }
        }
        $engine.Refresh()
        $prev = $engine.TotalProcessorTime.TotalMilliseconds
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $t = 0
        for ($j=1; $j -le $Count; $j++) {
            Start-Sleep -Milliseconds 1000
            $engine.Refresh()
            $cpu = $engine.TotalProcessorTime.TotalMilliseconds
            $elapsed = $clock.Elapsed.TotalMilliseconds
            $gpu = @{}
            foreach ($counter in $counters) {
                $kind = $counter.InstanceName.Split('_')[-1]
                $gpu[$kind] = [math]::Max([double]$gpu[$kind], [double]$counter.NextValue())
            }
            $current = Get-BaselineState
            if ($current.ActiveWallpaperIndex -ne $Index -or !$current.IsPlaying) { throw "Playback changed on $Index" }
            $row = [ordered]@{
                utc = [datetime]::UtcNow.ToString('o')
                elapsedMs = [int]$elapsed
                privateWorkingSetBytes = [long]$private.NextValue()
                privateCommitBytes = $engine.PrivateMemorySize64
                handles = $engine.HandleCount
                cpuMachinePercent = 100*($cpu-$prev)/($elapsed-$t)/[Environment]::ProcessorCount
                gpu3DPeakPercent = $gpu['3D']
                gpuDecodePeakPercent = $gpu['VideoDecode']
            }
            if ($supPrivate) {
                $supervisor.Refresh()
                $row.supervisorPrivateWorkingSetBytes = [long]$supPrivate.NextValue()
                $row.supervisorCommitBytes = $supervisor.PrivateMemorySize64
                $row.supervisorHandles = $supervisor.HandleCount
            }
            $row
            $prev = $cpu
            $t = $elapsed
        }
    } finally {
        foreach ($counter in $counters) { $counter.Dispose() }
        if ($supPrivate) { $supPrivate.Dispose() }
        $private.Dispose()
    }
}
function Invoke-FixtureSweep {
    $allowClosedCheck = ($Baseline -ne 'Rust') -or !(Get-Process WallpaperTurbo.UI -ErrorAction SilentlyContinue)
    if ($offset -or $library.Count -ne 13 -or !$settings.PauseOnMaximized -or !$state.IsPlaying -or
        !$settings.MuteAudio -or !$allowClosedCheck) {
        throw 'Sweep requires the 13 user fixtures only, closed UI, muted playback and pause on maximized enabled.'
    }
    if ((Invoke-BenchmarkCommand ping) -ne 'pong') { throw 'Engine ping failed.' }
    $dir = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SweepDirectory))
    foreach ($i in $Indices) {
        if (Test-Path -LiteralPath (Join-Path $dir.FullName "$($fixtures[$i-1].key).json")) { throw "Existing result for $i" }
    }
    $startIndex = $state.ActiveWallpaperIndex
    try {
        if ((Invoke-BenchmarkCommand 'pause-mode None') -ne 'success') { throw 'Could not disable visibility pause.' }
        foreach ($i in $Indices) {
            if (Get-Process WallpaperTurbo.UI -ErrorAction SilentlyContinue) { throw 'UI reopened during sweep.' }
            $fixture = $fixtures[$i-1]
            $duration = & ffprobe.exe -v error -show_entries format=duration -of csv=p=0 -i $library[$i-1].video
            if ($LASTEXITCODE -or [double]$duration -le 0) { throw "Invalid duration for $i" }
            $result.durationSeconds = [double]$duration
            $result.readyMs = Set-BenchmarkWallpaper $i
            $result.activeKey = $fixture.key
            $result.mode = 'engine-only'
            Start-Sleep -Seconds 4
            $n = [int][math]::Max(90.0, [math]::Ceiling([double]$duration + 4))
            $result.observations = @(Measure-FixtureWindow $i $n)
            if ($Baseline -eq 'Rust') {
                $telRaw = Invoke-BenchmarkCommand telemetry
                $result.telemetryEnd = $telRaw | ConvertFrom-Json
            }
            $result.recordedUtc = $result.observations[0].utc
            $file = Join-Path $dir.FullName "$($fixture.key).json"
            $result | ConvertTo-Json -Depth 8 | Out-File -LiteralPath $file -Encoding utf8NoBOM -NoClobber
            Write-Host "Completed $Baseline fixture $i ($n samples)"
        }
    } finally {
        if (!$engine.HasExited) {
            try {
                $last = Read-BaselineJson active_state.json
                if ($last.ProcessId -eq $engine.Id -and $last.ActiveWallpaperIndex -eq $i -and
                    $startIndex -ne $i -and !(Get-Process WallpaperTurbo.UI -ErrorAction SilentlyContinue)) {
                    [void](Set-BenchmarkWallpaper $startIndex)
                }
            }
            finally {
                if ((Invoke-BenchmarkCommand 'pause-mode Maximized') -ne 'success') { throw 'Failed to restore pause mode.' }
            }
        }
    }
}
if ($SweepDirectory -and ($OutputPath -or $InventoryOnly -or $PSBoundParameters.ContainsKey('Samples') -or ($Baseline -ne 'Rust' -and $PSBoundParameters.ContainsKey('DataRoot')))) {
    throw 'Sweep mode requires the live library and controls its own sample count and output files.'
}
if ($OutputPath -and (Test-Path -LiteralPath $OutputPath)) { throw 'Output already exists. Choose a new name.' }
$settings = Get-Content -Raw -LiteralPath $SettingsPath | ConvertFrom-Json
if ($settings.Layout -ne 'Minimal') { throw 'Baseline requires Minimal.' }
$supervisor = $null
if (!$InventoryOnly) {
    if ($Baseline -eq 'Rust') {
        $engine = Get-Process 'turbo-daemon' -ErrorAction SilentlyContinue
        if (@($engine).Count -ne 1 -or !$engine) { throw 'Expected one active turbo-daemon.' }
        if (!$engine.Path.StartsWith("$repo\", [StringComparison]::OrdinalIgnoreCase)) {
            throw "Expected Rust turbo-daemon under $repo. Found $($engine.Path)."
        }
        if ($engine.Path -match '\\debug\\') { throw 'Use a Release build.' }
        $supList = @(Get-Process 'turbo-supervisor' -ErrorAction SilentlyContinue)
        if ($supList.Count -eq 1) { $supervisor = $supList[0] }
    } else {
        $engine = Get-Process WallpaperTurbo.AppRunner -ErrorAction SilentlyContinue
        if (@($engine).Count -ne 1 -or !$engine) { throw 'Expected one active AppRunner.' }
        $root = if ($Baseline -eq 'Installed') { "$env:ProgramFiles\Wallpaper Turbo" } else { $repo }
        if ($engine.ProductVersion -ne $version -or !$engine.Path.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) {
            throw "Expected $Baseline $version under $root. Found $($engine.ProductVersion) at $($engine.Path)."
        }
        if ($engine.Path -match '\\Debug\\') { throw 'Use a Release build.' }
    }
}
$library = @((Read-BaselineJson WallpaperManifest.json).wallpapers)
$fixtures = @(
    for ($i=0; $i -lt $library.Count; $i++) {
        $path = $library[$i].video
        if (![IO.Path]::IsPathRooted($path)) { $path = Join-Path $DataRoot $path }
        $key = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.Substring(0,16)
        if ($key -notin $expected) { continue }
        $raw = & ffprobe.exe -v error -select_streams v:0 -show_entries stream=codec_name,width,height,avg_frame_rate,pix_fmt -of json -i $path
        if ($LASTEXITCODE) { throw "ffprobe failed for $key" }
        $stream = ($raw -join ' ' | ConvertFrom-Json).streams[0]
        if (!$stream.codec_name) { throw "Missing video stream for $key" }
        [pscustomobject]@{ key=$key; userIndex=$i+1; stream=$stream }
    }
)
if ($fixtures.Count -ne 13 -or (Compare-Object $expected @($fixtures.key))) {
    throw 'Expected the original 13 distinct SHA-256 fixture prefixes. Check the library.'
}
$result = [ordered]@{
    recordedUtc=[datetime]::UtcNow.ToString('o')
    mode=$(if ($InventoryOnly) {'inventory'} else {'passive'})
    layout=$settings.Layout
    gpuPreference=$settings.GpuPreference
    hardwareAcceleration=$settings.UseHardwareAcceleration
    osBuild=[Environment]::OSVersion.Version.Build
    adapters=@(Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,CurrentHorizontalResolution,CurrentVerticalResolution,CurrentRefreshRate)
    fixtures=$fixtures
    observations=@()
}
if (!$InventoryOnly) {
    $dir = Split-Path $engine.Path -Parent
    $bundled = Join-Path $dir 'Assets\WallpaperManifest.json'
    $offset = 0
    if (Test-Path $bundled) { $offset = @((Get-Content $bundled -Raw | ConvertFrom-Json).wallpapers).Count }
    $state = Get-BaselineState
    $index = $state.ActiveWallpaperIndex - $offset
    $fixture = @($fixtures | Where-Object userIndex -eq $index)
    if ($fixture.Count -ne 1 -or $library[$index-1].title -ne $state.ActiveWallpaperTitle) { throw 'Unconfirmed active fixture.' }
    $result.baseline = $Baseline
    $result.version = $version
    $result.activeKey = $fixture[0].key
    $result.engineSha256 = (Get-FileHash -LiteralPath $engine.Path).Hash
    $result.engineBytes = (Get-Item -LiteralPath $engine.Path).Length
    if ($supervisor) {
        $result.supervisorSha256 = (Get-FileHash -LiteralPath $supervisor.Path).Hash
        $result.supervisorBytes = (Get-Item -LiteralPath $supervisor.Path).Length
    }
    $result.engineDirectoryBytes = (Get-ChildItem -LiteralPath $dir -File -Recurse | Measure-Object Length -Sum).Sum
    $installer = Join-Path $repo 'setup\Wallpaper_Turbo_Setup.exe'
    $result.installerBytes = $null
    if ((Test-Path $installer) -and (Test-Path "$repo\setup\update.json")) {
        $update = Get-Content "$repo\setup\update.json" -Raw | ConvertFrom-Json
        if ($update.version -eq $version -and $update.sha256 -eq (Get-FileHash $installer).Hash) {
            $result.installerBytes = (Get-Item $installer).Length
        }
    }
    if ($SweepDirectory) {
        Invoke-FixtureSweep
        return
    }
    for ($i=0; $i -lt $Samples; $i++) {
        Start-Sleep -Seconds 1
        $ui = Get-Process WallpaperTurbo.UI -ErrorAction SilentlyContinue
        if ($ui -and (@($ui).Count -ne 1 -or $ui.ProductVersion -ne $version)) { throw 'Ambiguous or mixed UI version.' }
        $sample = [ordered]@{
            utc = [datetime]::UtcNow.ToString('o')
            engine = Get-ProcessSample $engine
            supervisor = $(if ($supervisor -and !$supervisor.HasExited) { Get-ProcessSample $supervisor })
            ui = $(if ($ui) { Get-ProcessSample $ui })
        }
        $now = Get-BaselineState
        if ($now.ActiveWallpaperIndex -ne $state.ActiveWallpaperIndex -or $now.IsPlaying -ne $state.IsPlaying) {
            throw 'Playback state changed during observation. Repeat the run.'
        }
        $sample.reportedPlaying = $now.IsPlaying
        $result.observations += $sample
    }
}
$json = $result | ConvertTo-Json -Depth 8
if ($OutputPath) {
    $stream = [IO.File]::Open($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath), 'CreateNew')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($json)
        $stream.Write($bytes,0,$bytes.Length)
    } finally { $stream.Dispose() }
} else { $json }
