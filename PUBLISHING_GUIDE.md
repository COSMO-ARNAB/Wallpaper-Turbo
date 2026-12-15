# Publishing Wallpaper Turbo

## Prepare the release

Directory.Build.props supplies the version. Both build-installer.bat and the release workflow use scripts/get-release-version.ps1 and pass the resolved value to Inno Setup as `/DMyAppVersion=<version>`. The tag must match it exactly.

Follow AGENTS.md for version and popup approval. Use a clean checkout of the release commit on the Windows signing machine. Run `dotnet test tests/WallpaperTurbo.Tests/WallpaperTurbo.Tests.csproj -c Release`, then `build-installer.bat`. Keep the installer and update.json together. Keep the private signing key in the Windows certificate store. Never commit it or upload it to CI.

The client verifies an RSA signature over the version, channel, size and installer digest before offering a newer build. The extra JSON field preserves compatibility with older clients. Windows trust for the setup executable is separate. Rotate the pinned key through a release signed with the current key before replacing it. A new self-signed certificate with the same subject will fail verification.

## Publish once

Only tag or publish when explicitly requested. Push a fresh v-prefixed version tag from the tested commit. Never move a published tag. CI compiles and validates an unsigned test build, then creates an empty draft. Check the workflow result, release notes and prerelease flag. Keep the draft private until the final pair is verified.

Run `pwsh -File scripts/publish-signed-release.ps1` from the clean tagged checkout to verify and upload both signed files and publish the draft. A failed upload leaves a draft. Inspect and remove incomplete draft assets before retrying. Never replace public assets. Enable immutable releases in the repository settings when available.

On an isolated Windows installation, confirm that an older client downloads the release, closes, shows setup progress and reopens with its settings. Older clients retain their original launch arguments until upgraded.

## Updater implementation

### 3.1. Core State Machine & Transitions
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

### 3.2. Background Auto-Downloading & Periodic Checks
1. **Startup Check**: On startup, if both `CheckOnStartup` and `AutoUpdateEnabled` are true, `UpdaterViewModel.RunStartupCheckAsync()` checks for updates.
2. **Auto-Downloading**: If an update is detected and `AutoUpdateEnabled` is `true`, the UI event handler automatically triggers a background download without requiring user interaction:
   ```csharp
   if (_settings.AutoUpdateEnabled)
   {
       _ = Task.Run(async () => await _coordinator.DownloadUpdateAsync());
   }
   ```
3. **Periodic Checks**: While the application remains running in the tray, a background timer ticks every **12 hours**. If `AutoUpdateEnabled` is true, it silently queries GitHub for updates.

### 3.3. Local Configuration Settings
Updater configuration is stored in `%LOCALAPPDATA%\WallpaperTurbo\updater_settings.json`:
* **`ReleaseChannel`**: Supports `Stable` (major), `Preview` (Beta), and `Nightly` (Dev).
* **`AutoUpdateEnabled`**: Enables background checks and downloading.
* **`CheckOnStartup`**: Controls whether to run check on startup.

---

## 4. Troubleshooting Update Errors

| Error Symptom | Potential Cause | Solution |
| :--- | :--- | :--- |
| Installer digest mismatch | Damaged or inconsistent assets | Retry, then prepare a corrected release under a new tag if needed. |
| `Security Validation Failed. The selected update channel requires stronger signature...` | The client's channel requires `Authenticode` signature verification, but the manifest `min_signature_required` was set to `sha256-only` or not signed. | Ensure the installer is signed before running `build-update-manifest.ps1` and make sure the release channel requirements are aligned. |
| `Cannot verify: Downloaded file is missing.` | The installer did not download correctly or was deleted. | Check network connectivity, examine `updater_diagnostic.log`, and clear the updates cache directory: `%TEMP%\WallpaperTurboUpdates`. |

---

## 5. Logs & Diagnostics
To inspect updater behavior, refer to the following log file:
* **Diagnostic Log Path**: `%LOCALAPPDATA%\WallpaperTurbo\updater_diagnostic.log`
