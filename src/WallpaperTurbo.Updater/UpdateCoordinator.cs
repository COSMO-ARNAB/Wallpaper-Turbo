//UpdateCoordinator.cs

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Updates.Interfaces;
using WallpaperTurbo.Core.Updates.Models;
using WallpaperTurbo.Updater.Events;
using WallpaperTurbo.Updater.Services;

namespace WallpaperTurbo.Updater;

public sealed class UpdateCoordinator : IDisposable
{
    private readonly IUpdateService _updateService;
    private readonly IDownloadManager _downloadManager;
    private readonly ISignatureValidator _signatureValidator;
    private readonly IUpdateApplier _updateApplier;
    private readonly IProcessManager _processManager;
    private readonly string? _downloadDirectory;

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly object _ctsLock = new();
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    private UpdateState _currentState = UpdateState.Idle;
    private UpdateManifest? _currentManifest;
    private string? _downloadedFilePath;
    private bool _retryInstall;
    public bool CanRetryInstall => _currentState == UpdateState.Failed && _retryInstall;
    private ReleaseChannel _userChannel = ReleaseChannel.Stable;

    public event EventHandler<UpdateStateChangedEventArgs>? StateChanged;
    public event EventHandler<UpdateManifest>? UpdateAvailable;
    public event EventHandler<UpdateProgress>? ProgressChanged;
    public event EventHandler<UpdateErrorEventArgs>? ErrorOccurred;

    public UpdateState CurrentState => _currentState;
    public UpdateManifest? CurrentManifest => _currentManifest;

    public UpdateCoordinator(
        IUpdateService updateService,
        IDownloadManager downloadManager,
        ISignatureValidator signatureValidator,
        IUpdateApplier updateApplier,
        IProcessManager processManager,
        string? downloadDirectory = null)
    {
        _updateService = updateService;
        _downloadManager = downloadManager;
        _signatureValidator = signatureValidator;
        _updateApplier = updateApplier;
        _processManager = processManager;
        _downloadDirectory = downloadDirectory;
        UpdaterDiagnostic.Log("UpdateCoordinator.ctor", "Coordinator constructed");
    }

    private async Task<bool> TransitionStateAsync(UpdateState expectedCurrentState, UpdateState newState)
    {
        UpdateState oldState;
        await _stateLock.WaitAsync();
        try
        {
            // Only a verified installer whose handoff failed can retry from Failed.
            var retry = expectedCurrentState == UpdateState.ReadyToInstall && CanRetryInstall;
            if (_currentState != expectedCurrentState && !retry)
                return false;

            _retryInstall = false;
            oldState = _currentState;
            _currentState = newState;
        }
        finally
        {
            _stateLock.Release();
        }

        Debug.WriteLine($"[UpdateCoordinator] State Transition: {oldState} -> {newState}");
        StateChanged?.Invoke(this, new UpdateStateChangedEventArgs(oldState, newState, DateTime.UtcNow));
        return true;
    }

    private async Task ForceStateAsync(UpdateState newState)
    {
        UpdateState oldState;
        await _stateLock.WaitAsync();
        try
        {
            if (_currentState == newState) return;
            oldState = _currentState;
            _currentState = newState;
        }
        finally
        {
            _stateLock.Release();
        }

        Debug.WriteLine($"[UpdateCoordinator] Forced State Transition: {oldState} -> {newState}");
        StateChanged?.Invoke(this, new UpdateStateChangedEventArgs(oldState, newState, DateTime.UtcNow));
    }

    public async Task CheckForUpdatesAsync(ReleaseChannel channel)
    {
        UpdaterDiagnostic.Log("UpdateCoordinator.CheckForUpdatesAsync", $"Check requested for channel={channel}");
        var newCts = new CancellationTokenSource();
        UpdateState oldState;
        await _stateLock.WaitAsync();
        try
        {
            if (_currentState != UpdateState.Idle && 
                _currentState != UpdateState.Failed && 
                _currentState != UpdateState.UpToDate &&
                _currentState != UpdateState.UpdateAvailable)
            {
                newCts.Dispose();
                return;
            }
            
            oldState = _currentState;
            // Keep the last verified candidate until a same-channel recheck succeeds.
            _retryInstall = CanRetryInstall && channel == _userChannel && File.Exists(_downloadedFilePath);
            _userChannel = channel;
            _currentState = UpdateState.Checking;
            var oldCts = _activeCts;
            _activeCts = newCts;
            if (oldCts != null)
            {
                oldCts.Cancel();
                oldCts.Dispose();
            }
        }
        finally
        {
            _stateLock.Release();
        }

        Debug.WriteLine($"[UpdateCoordinator] State Transition: {oldState} -> {UpdateState.Checking}");
        StateChanged?.Invoke(this, new UpdateStateChangedEventArgs(oldState, UpdateState.Checking, DateTime.UtcNow));

        try
        {
            var token = GetActiveToken();
            var (isAvailable, manifest) = await _updateService.CheckForUpdatesAsync(channel, token)
                .WaitAsync(TimeSpan.FromSeconds(30), token);

            _retryInstall = false;
            if (isAvailable && manifest != null)
            {
                _currentManifest = manifest;
                UpdaterDiagnostic.Log("UpdateCoordinator.CheckForUpdatesAsync", $"FINAL RESULT: IsAvailable=True, manifest={manifest.Version}");
                await ForceStateAsync(UpdateState.UpdateAvailable);
                UpdateAvailable?.Invoke(this, manifest);
            }
            else
            {
                UpdaterDiagnostic.Log("UpdateCoordinator.CheckForUpdatesAsync", $"FINAL RESULT: IsAvailable=False, transitioning to UpToDate.");
                await ForceStateAsync(UpdateState.UpToDate);
            }
        }
        catch (OperationCanceledException) when (newCts.IsCancellationRequested)
        {
            Debug.WriteLine("[UpdateCoordinator] CheckForUpdatesAsync was cancelled.");
            await ForceStateAsync(_retryInstall ? UpdateState.ReadyToInstall : UpdateState.Idle);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateCoordinator] Error during check: {ex.Message}");
            newCts.Cancel();
            await HandleErrorAsync("Could not check for updates. Please try again.", ex);
        }
    }

    public async Task DownloadUpdateAsync()
    {
        if (!await TransitionStateAsync(UpdateState.UpdateAvailable, UpdateState.Downloading))
            return;

        if (_currentManifest == null)
        {
            await HandleErrorAsync("Cannot download: Manifest is null.", null);
            return;
        }

        CancellationTokenSource? oldCts;
        lock (_ctsLock)
        {
            oldCts = _activeCts;
            _activeCts = new CancellationTokenSource();
        }
        if (oldCts != null)
        {
            oldCts.Cancel();
            oldCts.Dispose();
        }
        var progress = new Progress<UpdateProgress>(p => ProgressChanged?.Invoke(this, p));

        try
        {
            var tempDir = _downloadDirectory ?? Path.Combine(Path.GetTempPath(), "WallpaperTurboUpdates");
            Directory.CreateDirectory(tempDir);
            var destinationPath = Path.Combine(tempDir, $"WallpaperTurbo_Update_{_currentManifest.Version}.exe");
            _downloadedFilePath = await _downloadManager.DownloadUpdateAsync(_currentManifest, destinationPath, progress, GetActiveToken());

            // Drop installer files from older versions so the shared temp dir
            // doesn't accumulate one dead partial per skipped release.
            CleanupStaleDownloads(tempDir, Path.GetFileName(destinationPath));

            await ForceStateAsync(UpdateState.Downloaded);
            
            // Automatic transition to Verification
            await VerifyUpdateAsync();
        }
        catch (OperationCanceledException)
        {
            // Keep the partially downloaded file so the next attempt can resume.
            Debug.WriteLine("[UpdateCoordinator] Download was cancelled.");
            await ForceStateAsync(UpdateState.UpdateAvailable);
        }
        catch (Exception ex)
        {
            // Keep the partially downloaded file so the next attempt can resume.
            Debug.WriteLine($"[UpdateCoordinator] Error during download: {ex.Message}");
            await HandleErrorAsync("Failed to download update.", ex);
        }
    }

    private async Task VerifyUpdateAsync()
    {
        if (!await TransitionStateAsync(UpdateState.Downloaded, UpdateState.Verifying))
            return;

        if (string.IsNullOrEmpty(_downloadedFilePath) || !File.Exists(_downloadedFilePath))
        {
            await HandleErrorAsync("Cannot verify: Downloaded file is missing.", null);
            return;
        }

        UpdaterDiagnostic.Log("UpdateCoordinator.VerifyUpdateAsync", $"Manifest signature requirement: {_currentManifest?.MinSignatureRequirement}");

        try
        {
            if (string.IsNullOrEmpty(_currentManifest?.Sha256Hash))
            {
                UpdaterDiagnostic.Log("UpdateCoordinator.VerifyUpdateAsync", $"REJECTION: empty SHA256 in manifest. State=Verifying Version={_currentManifest?.Version} Channel={_currentManifest?.Channel}");
                CleanupPartialDownload(_downloadedFilePath);
                await HandleErrorAsync("Security Validation Failed. The manifest has no SHA256 hash; integrity cannot be verified.", null);
                return;
            }

            string hashString;
            using (var stream = File.OpenRead(_downloadedFilePath))
                hashString = await ComputeDigestAsync(stream);

            if (!string.Equals(hashString, _currentManifest.Sha256Hash, StringComparison.OrdinalIgnoreCase))
            {
                CleanupPartialDownload(_downloadedFilePath);
                await HandleErrorAsync("Security Validation Failed. The downloaded file hash does not match the manifest.", null);
                return;
            }

            var userMinSignatureRequirement = GitHubReleaseProvider.DefaultSignatureRequirementForChannel(_userChannel);
            if (userMinSignatureRequirement == SignatureRequirement.Authenticode &&
                _currentManifest!.MinSignatureRequirement == SignatureRequirement.Sha256Only)
            {
                UpdaterDiagnostic.Log("UpdateCoordinator.VerifyUpdateAsync", $"REJECTION: user channel {_userChannel} requires Authenticode, but manifest MinSignatureRequirement={_currentManifest.MinSignatureRequirement}. State=Verifying Version={_currentManifest.Version}");
                CleanupPartialDownload(_downloadedFilePath);
                await HandleErrorAsync("Security Validation Failed. The selected update channel requires stronger signature verification than the manifest provides.", null);
                return;
            }

            if (_currentManifest!.MinSignatureRequirement == SignatureRequirement.Sha256Only)
            {
                UpdaterDiagnostic.Log("UpdateCoordinator.VerifyUpdateAsync", $"Manifest requires Sha256Only. Skipping Authenticode. State=Verifying Version={_currentManifest.Version} Channel={_currentManifest.Channel}");
                await ForceStateAsync(UpdateState.ReadyToInstall);
                return;
            }

            bool isValid = _signatureValidator.IsValidSignature(_downloadedFilePath);
            if (isValid)
            {
                UpdaterDiagnostic.Log("UpdateCoordinator.VerifyUpdateAsync", $"Authenticode validation passed. State=Verifying Version={_currentManifest.Version} Channel={_currentManifest.Channel}");
                await ForceStateAsync(UpdateState.ReadyToInstall);
            }
            else
            {
                UpdaterDiagnostic.Log("UpdateCoordinator.VerifyUpdateAsync", $"Authenticode validation FAILED. State=Verifying Version={_currentManifest.Version} Channel={_currentManifest.Channel}");
                CleanupPartialDownload(_downloadedFilePath);
                await HandleErrorAsync("Security Validation Failed. The downloaded file signature is invalid.", null);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateCoordinator] Error during verification: {ex.Message}");
            // A transient read failure is not evidence of corruption. Reverify on the next attempt.
            await HandleErrorAsync("Security Validation Exception.", ex);
        }
    }

    private static async Task<string> ComputeDigestAsync(Stream stream) =>
        Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));

    public async Task InstallUpdateAsync()
    {
        if (!await TransitionStateAsync(UpdateState.ReadyToInstall, UpdateState.ShuttingDown))
            return;

        if (string.IsNullOrEmpty(_downloadedFilePath) || !File.Exists(_downloadedFilePath))
        {
            await HandleErrorAsync("Cannot install: Downloaded file is missing.", null);
            return;
        }

        try
        {
            // Keep writers and deletion blocked from the final digest through ShellExecute.
            using var file = File.OpenRead(_downloadedFilePath);
            if (_currentManifest == null ||
                !string.Equals(await ComputeDigestAsync(file), _currentManifest.Sha256Hash, StringComparison.OrdinalIgnoreCase))
            {
                file.Dispose();
                CleanupPartialDownload(_downloadedFilePath);
                await HandleErrorAsync("Installer changed after verification. Download the update again.", null);
                return;
            }

            if (!await _processManager.ShutdownOtherProcessesGracefullyAsync(5000))
            {
                _retryInstall = true;
                await HandleErrorAsync("Failed to cleanly shut down the wallpaper engine.", null);
                return;
            }

            await ForceStateAsync(UpdateState.Installing);
            
            // Handoff to installer.
            _updateApplier.ApplyUpdate(_downloadedFilePath);

            // Shut down current process to release locks
            _processManager.ShutdownCurrentProcessGracefully();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateCoordinator] Error during installation handoff: {ex.Message}");
            // A canceled elevation prompt or a busy engine does not invalidate the download.
            _retryInstall = File.Exists(_downloadedFilePath);
            await HandleErrorAsync("Failed to launch the installer.", ex);
        }
    }

    public void CancelAsync()
    {
        CancellationTokenSource? cts;
        lock (_ctsLock)
        {
            cts = _activeCts;
        }
        if (cts != null && !cts.IsCancellationRequested)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CancellationTokenSource? cts;
        lock (_ctsLock)
        {
            cts = _activeCts;
            _activeCts = null;
        }

        try { cts?.Cancel(); } catch { }
        cts?.Dispose();
        try { _stateLock.Dispose(); } catch (ObjectDisposedException) { }
    }

    private CancellationToken GetActiveToken()
    {
        lock (_ctsLock)
        {
            return _activeCts?.Token ?? CancellationToken.None;
        }
    }

    private async Task HandleErrorAsync(string message, Exception? ex)
    {
        UpdateState stateWhenFailed = _currentState;
        await ForceStateAsync(UpdateState.Failed);
        ErrorOccurred?.Invoke(this, new UpdateErrorEventArgs(message, ex, stateWhenFailed));
    }

    private void CleanupPartialDownload(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                Debug.WriteLine($"[UpdateCoordinator] Cleaned up file: {path}");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateCoordinator] Failed to clean up file {path}: {ex.Message}");
        }
    }

    /// <summary>
    /// Minimum age of an other-version installer file before it counts as stale.
    /// Production downloads are serialized behind the single-instance mutex, so any
    /// other-version file is left over from an earlier run; the age floor additionally
    /// keeps this sweep from touching a file a concurrent writer just created.
    /// </summary>
    private static readonly TimeSpan StaleDownloadAge = TimeSpan.FromMinutes(1);

    private void CleanupStaleDownloads(string directory, string currentFileName)
    {
        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(directory, "WallpaperTurbo_Update_*.exe");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UpdateCoordinator] Could not enumerate stale downloads: {ex.Message}");
            return;
        }

        var cutoff = DateTime.UtcNow - StaleDownloadAge;
        foreach (var file in candidates)
        {
            if (string.Equals(Path.GetFileName(file), currentFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if (File.GetLastWriteTimeUtc(file) >= cutoff)
                    continue;
                File.Delete(file);
                Debug.WriteLine($"[UpdateCoordinator] Removed stale download: {file}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[UpdateCoordinator] Failed to remove stale download {file}: {ex.Message}");
            }
        }
    }
}
