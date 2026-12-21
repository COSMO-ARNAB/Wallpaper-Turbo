#requires -Version 7.2
<#
Exercise the actual Inno [Files] rules in disposable directories. This is a
payload test, not the production installer. Never launch the packaged UI or
change startup registration, shortcuts, the live AppId or the user's library.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [string]$InstalledBaseline = "$env:ProgramFiles\Wallpaper Turbo",
    [string]$RepositoryBaseline = "$PSScriptRoot\..\.codex-build\rustyturbo-215",
    [string]$Compiler = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$ErrorActionPreference = 'Stop'
$payload = (Resolve-Path -LiteralPath $PublishDir).Path
$production = (Resolve-Path "$PSScriptRoot\..\src\WallpaperTurbo.Installer\installer.iss").Path
$names = 'WallpaperTurbo.UI.exe','WallpaperTurbo.AppRunner.exe','turbo-daemon.exe','turbo-supervisor.exe'
$vlc = 'libvlc\win-x64'
foreach ($file in $names + @('wt_glass.dll',"$vlc\libvlc.dll","$vlc\libvlccore.dll","$vlc\plugins\plugins.dat")) {
    if ((Get-Item -LiteralPath (Join-Path $payload $file)).Length -le 0) { throw "Empty $file" }
}
$version = (Get-Item -LiteralPath "$payload\WallpaperTurbo.UI.exe").VersionInfo.ProductVersion
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Unexpected product version $version" }
& $Compiler /Q /O- "/DMyAppVersion=$version" "/DPublishRoot=$payload" $production
if ($LASTEXITCODE) { throw 'Production installer compile check failed' }

$rules = @(Get-Content -LiteralPath $production | Where-Object { $_.StartsWith('Source: "{#PublishRoot}\') })
if ($rules.Count -ne 5 -or ($rules | Where-Object { !$_.Contains('DestDir: "{app}";') })) {
    throw 'Inspect the new file rules before running the disposable test.'
}
$id = [Guid]::NewGuid().ToString('N')
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "wt-payload-$id")).FullName
$target = Join-Path $work 'app'
$files = Get-ChildItem -LiteralPath $payload -Recurse -File
$bytes = ($files | Measure-Object Length -Sum).Sum
$fallback = (Get-Item "$payload\WallpaperTurbo.AppRunner.exe").Length +
    (Get-ChildItem "$payload\libvlc" -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ('Published {0:N2} MiB, including {1:N2} MiB for AppRunner and LibVLC' -f ($bytes / 1MB), ($fallback / 1MB))

function Invoke-PayloadFixture([string]$Executable, [string]$Log) {
    $process = Start-Process -FilePath $Executable -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=""$work\$Log.log""" -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode) { throw "Fixture failed ($Log), see $work\$Log.log" }
}

# Compile a new unregistered test product. No production [Code], [Run],
# [Registry], mutexes or [Icons] sections are included.
@"
#define PublishRoot "$payload"
#define MyAppExeName "WallpaperTurbo.UI.exe"
[Setup]
AppId=PayloadTest$id
AppName=Wallpaper Turbo payload test
AppVersion=$version
DefaultDirName=$target
UsePreviousAppDir=no
PrivilegesRequired=lowest
CreateUninstallRegKey=no
DisableProgramGroupPage=yes
CloseApplications=no
RestartApplications=no
Compression=none
OutputDir=$work
OutputBaseFilename=fixture
[Files]
$($rules -join [Environment]::NewLine)
"@ | Set-Content -LiteralPath "$work\fixture.iss" -Encoding utf8BOM
& $Compiler /Q "$work\fixture.iss"
if ($LASTEXITCODE) { throw "Fixture compilation failed in $work" }

foreach ($case in 'clean','2.1.0','2.1.5') {
    if (Test-Path -LiteralPath $target) { throw "Unexpected leftovers at $target" }
    if ($case -ne 'clean') {
        $source = if ($case -eq '2.1.0') { $InstalledBaseline } else { $RepositoryBaseline }
        New-Item -ItemType Directory -Path $target | Out-Null
        foreach ($exe in $names[0..1]) {
            $item = Get-Item -LiteralPath "$source\$exe"
            if ($item.VersionInfo.ProductVersion -ne $case) { throw "Wrong baseline for $exe" }
            Copy-Item -LiteralPath $item.FullName -Destination $target
        }
        Copy-Item -LiteralPath "$source\libvlc" -Destination $target -Recurse
    }
    Invoke-PayloadFixture "$work\fixture.exe" "install-$case"
    foreach ($file in $files) {
        $installed = Join-Path $target ([IO.Path]::GetRelativePath($payload,$file.FullName))
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $installed).Hash) {
            throw "Payload mismatch for $installed"
        }
    }
    Invoke-PayloadFixture "$target\unins000.exe" "uninstall-$case"
    if (Test-Path -LiteralPath $target) {
        if (Get-ChildItem -LiteralPath $target -File -Recurse) { throw "Files left after uninstall in $target" }
        Remove-Item -LiteralPath $target -Recurse
    }
    Write-Host "$case passed $($files.Count) file comparisons and uninstall"
}
if ($work -eq (Join-Path ([IO.Path]::GetTempPath()) "wt-payload-$id")) {
    Remove-Item -LiteralPath $work -Recurse -Force
}
