param([string]$First='.codex-build/a.mp4',[string]$Second='.codex-build/b.mp4',[switch]$SkipBuild,[switch]$Heartbeat)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$bin="$root/.codex-build/phase2-bin"
$src="$root/.codex-build/phase2-cs"
$state="$bin/test-state"
New-Item -ItemType Directory -Force $src,$state | Out-Null
if (!$SkipBuild) {
    cargo build --manifest-path "$root/rust/Cargo.toml" -p turbo-bridge --features sandbox --release --locked --target-dir "$root/.codex-build/phase2-cargo"
    if ($LASTEXITCODE) {throw 'cargo build'}
    $runner="$root/src/WallpaperTurbo.AppRunner"
    (Get-Content "$runner/Program.cs" -Raw).Replace('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)','AppContext.BaseDirectory').Replace('"WallpaperTurbo"','"test-state"').Replace('"WallpaperTurbo_AppRunner_Mutex"','"TestPhase2_WallpaperTurbo_AppRunner_Mutex"') | Set-Content "$src/Program.cs"
    (Get-Content "$runner/WallpaperTurbo.AppRunner.csproj" -Raw).Replace('..\WallpaperTurbo.Core','..\..\src\WallpaperTurbo.Core') | Set-Content "$src/WallpaperTurbo.AppRunner.csproj"
    dotnet build "$src/WallpaperTurbo.AppRunner.csproj" -c Release -p:Platform=x64 -r win-x64 -o $bin
    if ($LASTEXITCODE) {throw 'dotnet build'}
    dotnet build "$root/tests/WallpaperTurbo.Tests" -c Release -p:Platform=x64
    if ($LASTEXITCODE) {throw 'test build'}
    Copy-Item "$root/.codex-build/phase2-cargo/release/turbo-*.exe" $bin
}
$a=@{id='a';title='Test A';video=(Resolve-Path $First).Path}
$b=@{id='b';title='Test B';video=(Resolve-Path $Second).Path}
@{wallpapers=@($a,$b)} | ConvertTo-Json | Set-Content "$state/WallpaperManifest.json"
$pipeName="WallpaperTurbo_IPC_${PID}_$([Guid]::NewGuid().ToString('N'))"
function Read-BridgeState { Get-Content "$state/active_state.json" -Raw | ConvertFrom-Json }
function Wait-BridgeEngine($exe,$index) {
    for ($i=0;$i -lt 150;$i++) {
        if ($owner.HasExited) {throw "Exited $(Get-Content "$state/bridge-fault.json")"}
        if (Test-Path "$state/bridge-status.json") {
            $status=Get-Content "$state/bridge-status.json" -Raw | ConvertFrom-Json
            if ($status.supervisor -eq $owner.Id -and $status.engine -eq $exe -and $status.pid -ne $script:lastPid) {
                $engine=Get-Process -Id $status.pid
                $snapshot=Read-BridgeState
                if ($snapshot.ProcessId -ne $engine.Id -or !$snapshot.IsReady -or $snapshot.ActiveWallpaperIndex -ne $index -or $snapshot.IpcPipeName -ne $pipeName -or $engine.Path -ne [IO.Path]::GetFullPath("$bin/$exe")) {throw "bad state $snapshot"}
                $script:lastPid=$engine.Id
                Write-Host "$exe ready $index PID $lastPid"
                return $engine
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'Readiness failed'
}
function Test-Reopen {
    $env:WT_TEST_BRIDGE_DIR=[IO.Path]::GetFullPath($bin)
    try {
        dotnet test "$root/tests/WallpaperTurbo.Tests" --no-build -c Release -p:Platform=x64 --filter FullyQualifiedName~ReopenIsolatedBridge
        if ($LASTEXITCODE) {throw 'WPF adoption failed'}
    } finally {Remove-Item Env:WT_TEST_BRIDGE_DIR}
}
function Test-Command($line,$expected='success') {
    $client=[IO.Pipes.NamedPipeClientStream]::new('.',$pipeName,'InOut','Asynchronous')
    try {
        $client.Connect(150)
        $writer=[IO.StreamWriter]::new($client)
        $writer.WriteLine($line)
        $writer.Flush()
        $task=[IO.StreamReader]::new($client).ReadLineAsync()
        if (!$task.Wait(1500) -or $task.Result -ne $expected) {throw "$line failed $($task.Result)"}
    } finally {$client.Dispose()}
}
$owner=Start-Process "$bin/turbo-supervisor.exe" -ArgumentList "--wallpaper 1 --silent --pipe-name $pipeName --pause-mode None --mute-audio true" -PassThru -WindowStyle Hidden
try {
    $engine=Wait-BridgeEngine turbo-daemon.exe 1
    Test-Command ping pong
    Test-Command 'is-ready 1' 'ready 1'
    Test-Command 'is-ready 2' loading
    Test-Command capabilities 'v1 telemetry power-policy arrangement audio'
    Test-Command 'power-policy false' 'ack: power-policy'
    foreach ($line in 'pause','mem','play','swap 2','layout Fit','arrangement span','arrangement duplicate','volume 50','audio-auto-mute false','audio-auto-mute true','mute false','pause-mode None',"ui-pid $PID") {Test-Command $line}
    $client=[IO.Pipes.NamedPipeClientStream]::new('.',$pipeName,'InOut','Asynchronous')
    try {
        $client.Connect(150)
        $w=[IO.StreamWriter]::new($client); $w.WriteLine('telemetry'); $w.Flush()
        $t=[IO.StreamReader]::new($client).ReadLineAsync()
        if (!$t.Wait(1500)) {throw 'telemetry timeout'}
        $tel=$t.Result | ConvertFrom-Json
        if ($tel.engine -ne 'rust' -or $tel.arrangement -ne 'duplicate' -or $tel.volume -ne 50 -or !$tel.audio_auto_mute -or $tel.monitors -lt 1) {throw "bad telemetry $($t.Result)"}
    } finally {$client.Dispose()}
    $memory=Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$($owner.Id)"
    Write-Host "Supervisor private bytes resident $($memory.WorkingSetPrivate)"
    if (!$memory -or $memory.WorkingSetPrivate -gt 2MB) {throw 'Supervisor exceeds budget'}
    $duplicate=Start-Process "$bin/turbo-supervisor.exe" -PassThru -WindowStyle Hidden
    if (!$duplicate.WaitForExit(3000) -or $duplicate.ExitCode -ne 2 -or $engine.HasExited) {throw 'Duplicate owner'}
    if ($Heartbeat) {
        $before=(Read-BridgeState).UpdatedAtUtc
        Start-Sleep -Seconds 62
        if ((Read-BridgeState).UpdatedAtUtc -le $before) {throw 'Heartbeat failed'}
    }
    @{wallpapers=@($b,$a)} | ConvertTo-Json | Set-Content "$state/WallpaperManifest.json"
    $engine.Kill()
    $engine=Wait-BridgeEngine turbo-daemon.exe 1
    $current=Read-BridgeState
    if ($current.WallpaperId -ne 'b' -or $current.Layout -ne 1 -or $current.Mute -or $current.Volume -ne 50 -or $current.Arrangement -ne 'duplicate') {throw "Wrong recovery $current"}
    Test-Reopen
    $engine.Kill()
    $engine=Wait-BridgeEngine WallpaperTurbo.AppRunner.exe 1
    $fallback=Read-BridgeState
    if ($fallback.Layout -ne 1 -or $fallback.Mute -or $fallback.ActiveWallpaperTitle -ne 'Test B') {throw "Wrong fallback $fallback"}
    Test-Command ping pong
    Test-Command 'is-ready 1' 'ready 1'
    Test-Reopen
} finally {
    if (!$owner.HasExited) {
        $stop=[Threading.EventWaitHandle]::OpenExisting('TestPhase2_WallpaperTurbo_Supervisor_Stop')
        try {[void]$stop.Set()} finally {$stop.Dispose()}
        if (!$owner.WaitForExit(4000)) {throw 'Stop timeout'}
    }
}
if (!$engine.HasExited -or $owner.ExitCode -ne 0) {throw 'Intentional stop failed'}
# Force a missed first-frame deadline. The sandbox-only hook stalls Rust, leaving legacy usable.
$env:WT_TEST_TIMEOUT='1'
$clock=[Diagnostics.Stopwatch]::StartNew()
try {
    $owner=Start-Process "$bin/turbo-supervisor.exe" -ArgumentList "--wallpaper 1 --pipe-name $pipeName --pause-mode None" -PassThru -WindowStyle Hidden
} finally {Remove-Item Env:WT_TEST_TIMEOUT}
try {
    $engine=Wait-BridgeEngine WallpaperTurbo.AppRunner.exe 1
    if ($clock.Elapsed.TotalSeconds -lt 10) {throw 'Early timeout'}
    Test-Command ping pong
    Write-Host "Deadline fallback after $($clock.Elapsed.TotalSeconds) seconds"
    $engine.Kill()
    if (!$owner.WaitForExit(4000) -or $owner.ExitCode -ne 1) {throw 'Unbounded legacy retry'}
    if ((Get-Content "$state/bridge-fault.json" -Raw | ConvertFrom-Json).reason -notmatch 'legacy failed.*readiness deadline') {throw 'Missing fault'}
} finally {
    if (!$owner.HasExited) {
        Start-Process "$bin/turbo-supervisor.exe" -ArgumentList '--stop' -Wait -WindowStyle Hidden
        [void]$owner.WaitForExit(4000)
    }
}
# A corrupt swap must relinquish the old decoder and attempt the requested ID once.
Set-Content "$state/invalid.mp4" 'invalid'
$bad=@{id='bad';title='Broken';video=[IO.Path]::GetFullPath("$state/invalid.mp4")}
@{wallpapers=@($b,$bad)} | ConvertTo-Json | Set-Content "$state/WallpaperManifest.json"
$owner=Start-Process "$bin/turbo-supervisor.exe" -ArgumentList "--wallpaper 1 --pipe-name $pipeName --pause-mode None" -PassThru -WindowStyle Hidden
try {
    $engine=Wait-BridgeEngine turbo-daemon.exe 1
    Test-Command 'swap 2' 'error: legacy fallback pending'
    if (!$owner.WaitForExit(15000) -or $owner.ExitCode -ne 1) {throw 'Broken media retry'}
    if ((Get-Content "$state/bridge-fault.json" -Raw | ConvertFrom-Json).reason -notmatch 'legacy failed.*Rust exit') {throw 'Missing decode failure'}
} finally {
    if (!$owner.HasExited) {
        Start-Process "$bin/turbo-supervisor.exe" -ArgumentList '--stop' -Wait -WindowStyle Hidden
        [void]$owner.WaitForExit(4000)
    }
}
Write-Host 'Bridge smoke passed' 
