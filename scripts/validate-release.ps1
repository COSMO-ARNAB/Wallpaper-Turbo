param(
    [switch] $UnsignedValidationOnly,
    [Parameter(Mandatory = $true)][string] $Version,
    [Parameter(Mandatory = $true)][string] $InstallerPath,
    [Parameter(Mandatory = $true)][string] $ManifestPath,
    [Parameter(Mandatory = $true)][string] $PublishDir
)

$ErrorActionPreference = "Stop"

function Normalize-Version([string] $value) {
    return ($value -replace '^v', '').Trim()
}

$expected = Normalize-Version $Version
if ($expected -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
    throw "Invalid release version: $Version"
}

foreach ($path in @($InstallerPath, $ManifestPath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing release artifact: $path" }
}

$uiPath = Join-Path $PublishDir "WallpaperTurbo.UI.exe"
$runnerPath = Join-Path $PublishDir "WallpaperTurbo.AppRunner.exe"
$daemonPath = Join-Path $PublishDir "turbo-daemon.exe"
$supervisorPath = Join-Path $PublishDir "turbo-supervisor.exe"
$executables = @($uiPath, $runnerPath, $daemonPath, $supervisorPath)
$cachePath = Join-Path $PublishDir 'libvlc\win-x64\plugins\plugins.dat'
if (!(Test-Path -LiteralPath $cachePath -PathType Leaf) -or (Get-Item -LiteralPath $cachePath).Length -eq 0) {
    throw "Missing or empty VLC plugin cache: $cachePath"
}
foreach ($path in $executables + @(
    (Join-Path $PublishDir 'libvlc\win-x64\libvlc.dll'),
    (Join-Path $PublishDir 'libvlc\win-x64\libvlccore.dll'),
    (Join-Path $PublishDir 'wt_glass.dll')
)) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "Missing or empty hybrid payload file: $path"
    }
}

$manifest = Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json
$installer = Get-Item -LiteralPath $InstallerPath
$installerHash = (Get-FileHash -LiteralPath $InstallerPath -Algorithm SHA256).Hash.ToLowerInvariant()
$installerVersion = Normalize-Version $installer.VersionInfo.ProductVersion

$checks = @(
    @{ Name = "manifest version"; Actual = Normalize-Version ([string]$manifest.version); Expected = $expected },
    @{ Name = "manifest download URL"; Actual = [string]$manifest.download_url; Expected = "https://github.com/COSMO-ARNAB/Wallpaper-Turbo/releases/download/v$expected/Wallpaper_Turbo_Setup.exe" },
    @{ Name = "installer product version"; Actual = $installerVersion; Expected = $expected },
    @{ Name = "manifest installer hash"; Actual = ([string]$manifest.sha256).ToLowerInvariant(); Expected = $installerHash },
    @{ Name = "manifest installer size"; Actual = [int64]$manifest.file_size_bytes; Expected = [int64]$installer.Length }
)

foreach ($check in $checks) {
    if ($check.Actual -ne $check.Expected) {
        throw "Release integrity check failed for $($check.Name): expected '$($check.Expected)', got '$($check.Actual)'."
    }
}

foreach ($path in @($uiPath, $runnerPath)) {
    $actual = Normalize-Version (Get-Item -LiteralPath $path).VersionInfo.ProductVersion
    if ($actual -ne $expected) { throw "Published executable version mismatch for ${path}: expected '$expected', got '$actual'." }
}

if (-not $UnsignedValidationOnly) {
    $sig = Get-AuthenticodeSignature -LiteralPath $InstallerPath
    if ($sig.SignerCertificate.Thumbprint -ne '2C8B32077E239B40FA046C24694A28B6A561DA6D' -or
        $sig.Status -notin @('Valid','UnknownError','NotTrusted')) { throw 'Unexpected installer signer or damaged signature.' }
    foreach ($path in $executables) {
        $binarySignature = Get-AuthenticodeSignature -LiteralPath $path
        if ($binarySignature.SignerCertificate.Thumbprint -ne $sig.SignerCertificate.Thumbprint -or
            $binarySignature.Status -notin @('Valid','UnknownError','NotTrusted')) {
            throw "Unexpected signer or damaged hybrid executable: $path"
        }
    }
    $key = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($sig.SignerCertificate)
    try {
        $payload = "WallpaperTurbo/v1|$expected|$($manifest.channel)|$($installer.Length)|$installerHash"
        if (-not $key.VerifyData([Text.Encoding]::UTF8.GetBytes($payload),
            [Convert]::FromBase64String($manifest.publisher_signature),
            [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)) { throw 'Invalid publisher signature.' }
    } finally { $key.Dispose() }
}

Write-Host "Release integrity validation passed for v$expected."
