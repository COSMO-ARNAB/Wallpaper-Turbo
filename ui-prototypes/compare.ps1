#requires -Version 7.2
param([ValidateRange(1,20)][int]$Rounds=3,[string[]]$Modes=@('solid','mica','acrylic','glass'),[string]$DataRoot="$env:LOCALAPPDATA/WallpaperTurbo")
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/..").Path
$bin="$PSScriptRoot/target/release"
$build="$root/.codex-build"
$work="$build/phase5-host"
$state="$work/test-state"
New-Item -ItemType Directory -Force $state | Out-Null
Push-Location "$root/rust"
try {
    cargo build --locked --release -p turbo-bridge --bin turbo-daemon --features sandbox --target-dir "$build/phase3-cargo"
    if($LASTEXITCODE){throw 'Sandbox build failed'}
} finally {Pop-Location}
Copy-Item "$build/phase3-cargo/release/turbo-daemon.exe" $work -Force
$inventory=& "$root/scripts/bench-baseline.ps1" -InventoryOnly -DataRoot $DataRoot -SettingsPath "$DataRoot/appsettings.json" | ConvertFrom-Json
$videos=(Get-Content "$DataRoot/WallpaperManifest.json" -Raw|ConvertFrom-Json).wallpapers
$entries=foreach($fixture in ($inventory.fixtures|Sort-Object key)){
    $path=$videos[$fixture.userIndex-1].video
    if(![IO.Path]::IsPathRooted($path)){$path=Join-Path $DataRoot $path}
    @{id=$fixture.key;title='Preview';video=(Get-Item -LiteralPath $path).FullName;layoutMode='Fill'}
}
if($entries.Count -ne 13){throw 'Expected 13 videos'}
@{wallpapers=$entries}|ConvertTo-Json -Depth 4|Set-Content "$state/WallpaperManifest.json"
function Get-TreeStats($appId){
    $all=Get-CimInstance Win32_Process -Property ParentProcessId,ProcessId
    $ids=@($appId)
    do {
        $next=@($all|Where-Object {$_.ParentProcessId -in $ids -and $_.ProcessId -notin $ids}|ForEach-Object ProcessId)
        $ids+=$next
    }while($next.Count)
    $rows=@(Get-CimInstance Win32_PerfFormattedData_PerfProc_Process|Where-Object IDProcess -In $ids)
    if($rows.Count -ne $ids.Count){throw "Incomplete counters for $appId"}
    [pscustomobject]@{count=$ids.Count;private=[Math]::Round(($rows|Measure-Object WorkingSetPrivate -Sum).Sum/1MB,2);ws=[Math]::Round(($rows|Measure-Object WorkingSet -Sum).Sum/1MB,2)}
}
function Start-Candidate($candidate,$mode){
    $info=[Diagnostics.ProcessStartInfo]::new("$bin/minimal-$candidate.exe")
    $info.UseShellExecute=$false
    $info.RedirectStandardError=$true
    $info.Environment['WT_PHASE5_PID']=[string]$daemon.Id
    $info.Environment['WT_PHASE5_SOURCE']=(Get-Content "$state/preview-hwnd" -Raw).Trim()
    $info.Environment['WT_PHASE5_PIPE']=$pipe
    $info.Environment['WT_PHASE5_MATERIAL']=$mode
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $app=[Diagnostics.Process]::Start($info)
    $marker=Join-Path ([IO.Path]::GetTempPath()) "wt-p5-$($app.Id).ready"
    try{
        while(![IO.File]::Exists($marker)){
            if($app.HasExited){throw "Exit $($app.ExitCode) $($app.StandardError.ReadToEnd())"}
            if($watch.Elapsed.TotalSeconds -gt 12){throw 'No interactive marker'}
            Start-Sleep -Milliseconds 5
        }
        $launch=$watch.ElapsedMilliseconds
        Start-Sleep -Milliseconds 1500
        $stats=Get-TreeStats $app.Id
        $watch.Restart()
        if(!$app.CloseMainWindow() -or !$app.WaitForExit(2500)){throw 'Window did not close'}
        $exit=$watch.ElapsedMilliseconds
        if($app.ExitCode){throw "Exit $($app.ExitCode) $($app.StandardError.ReadToEnd())"}
        [pscustomobject]@{candidate=$candidate;mode=$mode;round=$round;startMs=$launch;privateMiB=$stats.private;workingMiB=$stats.ws;processes=$stats.count;exitMs=$exit}
    }finally{
        if(!$app.HasExited){$app.Kill($true);$app.WaitForExit()}
        [IO.File]::Delete($marker)
    }
}
$pipe="Phase5_$([Guid]::NewGuid().ToString('N'))"
$info=[Diagnostics.ProcessStartInfo]::new("$work/turbo-daemon.exe","--wallpaper 1 --silent --pipe-name $pipe --pause-mode None --mute-audio true")
$info.UseShellExecute=$false
$info.CreateNoWindow=$true
$info.Environment['WT_PHASE5_PREVIEW']='1'
$info.RedirectStandardError=$true
$daemon=[Diagnostics.Process]::Start($info)
try{
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do{
        Start-Sleep -Milliseconds 100
        if($daemon.HasExited){throw "Daemon exited $($daemon.ExitCode) $($daemon.StandardError.ReadToEnd())"}
        if($timer.Elapsed.TotalSeconds -gt 10){throw 'Sandbox timeout'}
        $status=Get-Content "$state/active_state.json" -Raw -ErrorAction Ignore|ConvertFrom-Json
    }until($status.IsReady -and $status.ProcessId -eq $daemon.Id -and $status.IpcPipeName -eq $pipe)
    $csv="$work/run-$pipe.csv"
    Write-Host $csv
    foreach($round in 1..$Rounds){
        foreach($mode in $Modes){
            $order=if($round%2){'native','webview'}else{'webview','native'}
            foreach($candidate in $order){
                Write-Host "$round $candidate $mode"
                $row=Start-Candidate $candidate $mode
                $row|Export-Csv $csv -Append
                $row
            }
        }
    }
}finally{
    if(!$daemon.HasExited){$daemon.Kill();$daemon.WaitForExit()}
    [IO.File]::Delete("$state/WallpaperManifest.json")
}
