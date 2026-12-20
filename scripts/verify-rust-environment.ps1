#requires -Version 7.2
# Read-only. Report each phase separately. Missing future tools never block the C# baseline.
[CmdletBinding()]
param([ValidateSet('Baseline','Engine','Frontend')] [string]$Require = 'Baseline',
      [switch]$Json)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Run this check on Windows x64.' }
$checks = [Collections.Generic.List[object]]::new()
function Add-EnvironmentCheck($Phase, $Name, $Ready, $Detail) {
    $checks.Add([pscustomobject]@{Phase=$Phase; Name=$Name; Ready=[bool]$Ready; Detail="$Detail"})
}
function Find-Executable($Name) {
    (Get-Command "$Name.exe" -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
}
Add-EnvironmentCheck Baseline 'PowerShell x64' ([Environment]::Is64BitProcess) $PSVersionTable.PSVersion
$probe = Find-Executable ffprobe
Add-EnvironmentCheck Baseline ffprobe ($probe -and (& $probe -version | Select-Object -First 1) -match 'ffprobe version') "$probe (FFmpeg bin)"
try {
    $counter = Get-CimInstance Win32_PerfFormattedData_PerfProc_Process -Filter "IDProcess=$PID"
    Add-EnvironmentCheck Baseline 'Process counters' ($null -ne $counter.WorkingSetPrivate) 'Windows CIM'
} catch { Add-EnvironmentCheck Baseline 'Process counters' $false $_ }
try {
    $gpu = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine | Select-Object -First 1
    Add-EnvironmentCheck Optional 'GPU counters' $gpu 'Unavailable counters are recorded as null'
} catch { Add-EnvironmentCheck Optional 'GPU counters' $false $_ }
$dotnet = Find-Executable dotnet
$sdks = if ($dotnet) { & $dotnet --list-sdks }
Add-EnvironmentCheck Build '.NET SDK 8' ($sdks -match '^8\.') ($sdks -join ', ')
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$msvc = if (Test-Path $vswhere) {
    foreach ($vs in (& $vswhere -products '*' -prerelease -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)) {
        Get-ChildItem "$vs\VC\Tools\MSVC\*\bin\Hostx64\x64\link.exe" -ErrorAction SilentlyContinue |
            Where-Object { Test-Path (Join-Path $_.DirectoryName 'cl.exe') }
    }
}
Add-EnvironmentCheck Engine 'MSVC x64' $msvc "$($msvc.FullName -join ', ') (VS C++ build tools)"
$kits = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -ErrorAction SilentlyContinue).KitsRoot10
$sdk = if ($kits) {
    Get-ChildItem "$kits\Lib" -Directory -ErrorAction SilentlyContinue | Where-Object {
        (Test-Path "$($_.FullName)\um\x64\kernel32.lib") -and
        (Test-Path "$($_.FullName)\ucrt\x64\ucrt.lib") -and
        (Test-Path "$kits\Include\$($_.Name)\um\Windows.h")
    }
}
Add-EnvironmentCheck Engine 'Windows SDK' $sdk "$($sdk.Name -join ', ') (x64 headers and libs)"
$bin = if ($env:CARGO_HOME) { Join-Path $env:CARGO_HOME bin } else { "$HOME\.cargo\bin" }
$version = [version]'0.0'
foreach ($tool in 'rustc','cargo','rustup','rustfmt','cargo-clippy') {
    $exe = Find-Executable $tool
    $ok = $false
    $detail = "Missing. Check $bin"
    if ($exe) {
        $outputText = (& $exe --version 2>&1 | Out-String).Trim()
        $ok = $LASTEXITCODE -eq 0
        $detail = "$exe $outputText"
        if ($tool -eq 'rustc' -and $ok) {
            if ($outputText -match 'rustc (\d+\.\d+\.\d+)') { $version = [version]$Matches[1] }
            $targetLib = & $exe --print target-libdir --target x86_64-pc-windows-msvc
            $ok = $version -ge [version]'1.85' -and $targetLib -and (Test-Path "$targetLib\libstd-*.rlib")
            $detail += ' (requires 1.85+ with x86_64-pc-windows-msvc std)'
        }
    } elseif (Test-Path "$bin\$tool.exe") { $detail = "Found off PATH. Add $bin" }
    Add-EnvironmentCheck $(if ($tool -eq 'rustup') {'Optional'} else {'Engine'}) $tool $ok $detail
}
Add-EnvironmentCheck Frontend 'Rust 1.95+' ($version -ge [version]'1.95') 'windows-canvas and windows-window 0.101.0'
$phases = @('Baseline')
if ($Require -ne 'Baseline') { $phases += 'Engine' }
if ($Require -eq 'Frontend') { $phases += 'Frontend' }
$missing = @($checks | Where-Object { $_.Phase -in $phases -and !$_.Ready })
if ($Json) { ConvertTo-Json -InputObject $checks } else { $checks | Format-Table -AutoSize -Wrap }
if ($missing.Count) { exit 1 }
exit 0
