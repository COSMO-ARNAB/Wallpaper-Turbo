# Run only for an authorized release, from the tagged signing checkout.
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion -ge [version]'7.4') {
    $PSNativeCommandUseErrorActionPreference = $true
}
Set-Location (Join-Path $PSScriptRoot '..')
$repo = 'COSMO-ARNAB/Wallpaper-Turbo'
$version = & ./scripts/get-release-version.ps1
$tag = "v$version"
$dirty = git status --porcelain
if ($LASTEXITCODE -ne 0) { throw 'git status failed.' }
if ($dirty) { throw 'Build and publish from a clean tagged checkout.' }
$head = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'git rev-parse HEAD failed.' }
$remote = gh api "repos/$repo/commits/$tag" --jq .sha
if ($LASTEXITCODE -ne 0 -or $head -ne $remote) { throw 'Remote tag does not match the signing checkout.' }

$installer = 'setup/Wallpaper_Turbo_Setup.exe'
$manifest = 'setup/update.json'
& ./scripts/validate-release.ps1 -Version $version -InstallerPath $installer -ManifestPath $manifest -PublishDir publish
$draft = gh release view $tag --repo $repo --json databaseId,isDraft,isPrerelease,assets | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Failed to query release $tag." }
if (-not $draft.isDraft -or $draft.assets.Count -ne 0 -or $draft.isPrerelease -ne $version.Contains('-')) {
    throw 'Expected an empty draft with the correct release channel.'
}

gh release upload $tag $installer $manifest --repo $repo
if ($LASTEXITCODE -ne 0) { throw 'gh release upload failed.' }
$url = "repos/$repo/releases/$($draft.databaseId)"
$release = gh api $url | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Failed to re-read draft release $tag." }
if (-not $release.draft -or $release.tag_name -ne $tag -or $release.assets.Count -ne 2) { throw 'Draft changed.' }
foreach ($path in @($installer, $manifest)) {
    $asset = @($release.assets | Where-Object name -eq (Split-Path -Leaf $path))
    if ($asset.Count -ne 1 -or $asset[0].digest -ne "sha256:$((Get-FileHash $path).Hash)") {
        throw "GitHub digest mismatch for $path. Leaving draft unpublished."
    }
}
gh api --method PATCH $url -F draft=false --jq .html_url
if ($LASTEXITCODE -ne 0) { throw 'Failed to publish GitHub release.' }
