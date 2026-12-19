# Publishing Wallpaper Turbo

For a **local installer**, complete step 1 and stop. Tagging and publishing require an explicit release request. Run each PowerShell block from the repository root on the Windows signing machine.

## 1. Build and verify locally

For a local build, use the current version in [Directory.Build.props](../Directory.Build.props) and skip to **Build on Windows**.

### Design a new What's New popup for every release

1. Update [Directory.Build.props](../Directory.Build.props) and follow the What's New popup approval process below. Review [Blue Dawn](whats-new/blue-dawn-dashboard.png) and [Sunset Dusk](whats-new/sunset-dusk-popup.png). Choose fresh panoramic artwork and a distinct accent palette for each version.
2. Use imagegen to create a PNG showing only the popup. Fade the panorama into a dark panel. Include matching icons, a close control, a full release notes link and a compact **Got it** button. Show the version once and summarize three actual changes with short headings and one plain-language sentence each.
3. Show the preview inline and wait for explicit approval for this version. If changes are requested, regenerate and show the revision. Keep alternatives separate from the approved reference, as with [Autumn Moon (alternate)](whats-new/v2.1.0-autumn-moon.png) and [Aurora Ice (approved)](whats-new/v2.1.0-popup.png).
4. Save the approved preview as `docs/whats-new/v<version>-popup.png`. Implement it with separate wallpaper artwork and live WPF text and controls. Commit the version, preview, artwork and implementation together before testing and building.

### Build on Windows

Use a clean checkout with the .NET 8 SDK, Inno Setup 6 and the original signing certificate with its private key in `Cert:\CurrentUser\My`. Check the thumbprint in [build-update-manifest.ps1](../scripts/build-update-manifest.ps1). Keep private keys off GitHub and CI.

```powershell
dotnet test tests/WallpaperTurbo.Tests/WallpaperTurbo.Tests.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
.\build-installer.bat
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
```

The [build script](../build-installer.bat) signs the application, uninstaller and setup executable, then creates and validates the manifest. Keep `publish/`, `setup/Wallpaper_Turbo_Setup.exe` and `setup/update.json` from this build together through publication. Rebuild if the source changes.

The updater verifies an RSA signature covering version, channel, installer size and digest. Windows trust in the executable is separate. A new certificate with the same subject cannot substitute for the pinned key. To rotate keys, first ship the new pin in a release signed with the current key.

## 2. Create the GitHub draft

Confirm that `origin` points to `COSMO-ARNAB/Wallpaper-Turbo` and that GitHub CLI has release write access. Run this only for an authorized release from the tested commit.

```powershell
gh auth status
if ($LASTEXITCODE -ne 0) { throw 'Check GitHub authentication.' }
$changes = git status --porcelain
if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Expected a clean checkout.' }
$version = & .\scripts\get-release-version.ps1
if (-not $version) { throw 'Version resolution failed.' }
$tag = "v$version"
git tag $tag HEAD
if ($LASTEXITCODE -ne 0) { throw 'Check for an existing tag.' }
git push origin "refs/tags/$tag"
```

Wait for the [release workflow](../.github/workflows/release.yml) to succeed. It checks the tag against the central version, runs tests, validates an unsigned build and creates an **empty draft** with generated notes. Review and edit the notes while the release is private. Confirm the prerelease checkbox is selected exactly when the version contains a hyphen. Leave the asset list empty.

## 3. Publish the signed files

**This command makes the release public.** Run it from the same clean checkout after reviewing the draft.

```powershell
pwsh -NoProfile -File .\scripts\publish-signed-release.ps1
```

The [publisher](../scripts/publish-signed-release.ps1) checks that the remote tag resolves to HEAD, validates the local build and checks the draft. It uploads both files and compares GitHub's SHA-256 digests with the local files before publishing. Open the returned URL and verify both assets are present.

## 4. Test the upgrade

On an isolated Windows installation, start an older client on the intended channel. Confirm it offers the correct version, downloads the installer, closes, shows setup progress and reopens with settings preserved. Older clients use their original installer arguments until upgraded.

## Recover from a failed release

- **Tag push or workflow failed.** Check the remote tag and workflow logs before retrying. Never move a published tag.
- **Upload, digest check or publication failed.** Check GitHub's actual release state first. If still a draft, inspect any uploaded assets, resolve the failure and remove incomplete or unverified draft assets before retrying step 3 with an empty draft.
- **Already public.** Never replace public assets. Ship corrections under a new version and tag. Enable immutable releases in repository settings when available.

## Updater implementation

### Core State Machine & Transitions
The updater is state-driven and coordinated. The client transitions through these states during updates:

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Checking : CheckForUpdatesAsync
    Checking --> UpToDate : No New Version
    Checking --> UpdateAvailable : New Version Found
    Checking --> Failed : Error

    UpdateAvailable --> Downloading : DownloadUpdateAsync / Auto-Download
    Downloading --> Downloaded : Bytes Complete
    Downloading --> Failed : Error / Cancel

    Downloaded --> Verifying : VerifyUpdateAsync
    Verifying --> ReadyToInstall : Hash & Signature Match
    Verifying --> Failed : Verification Fail

    ReadyToInstall --> ShuttingDown : InstallUpdateAsync
    ShuttingDown --> Installing : Process Closed
    ShuttingDown --> Failed : Lock Error
    Installing --> [*] : Launch Installer & Exit
```

### Background Auto-Downloading & Periodic Checks
1. **Startup Check**: On startup, if both `CheckOnStartup` and `AutoUpdateEnabled` are true, `UpdaterViewModel.RunStartupCheckAsync()` checks for updates.
2. **Auto-Downloading**: If an update is detected and `AutoUpdateEnabled` is `true`, the UI event handler automatically triggers a background download without requiring user interaction.
3. **Periodic Checks**: While the application remains running in the tray, a background timer ticks every **12 hours**. If `AutoUpdateEnabled` is true, it silently queries GitHub for updates.

### Local Configuration Settings
Updater configuration is stored in `%LOCALAPPDATA%\WallpaperTurbo\updater_settings.json`:
* **`ReleaseChannel`**: Supports `Stable` (major), `Preview` (Beta), and `Nightly` (Dev).
* **`AutoUpdateEnabled`**: Enables background checks and downloading.
* **`CheckOnStartup`**: Controls whether to run check on startup.

---

## Troubleshooting Update Errors

| Error Symptom | Potential Cause | Solution |
| :--- | :--- | :--- |
| Installer digest mismatch | Damaged or inconsistent assets | Retry, then prepare a corrected release under a new tag if needed. |
| Signature verification failed | Wrong signing key or mismatched files | Check the pinned certificate and validate the original signed pair with `scripts/validate-release.ps1`. |
| `Cannot verify: Downloaded file is missing.` | The installer did not download correctly or was deleted. | Check network connectivity, examine `updater_diagnostic.log`, and clear the updates cache directory: `%TEMP%\WallpaperTurboUpdates`. |

---

## Logs & Diagnostics
To inspect updater behavior, refer to the following log file:
* **Diagnostic Log Path**: `%LOCALAPPDATA%\WallpaperTurbo\updater_diagnostic.log`
