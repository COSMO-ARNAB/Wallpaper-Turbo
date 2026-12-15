using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using WallpaperTurbo.Core.Updates.Interfaces;
using WallpaperTurbo.Core.Updates.Models;
using WallpaperTurbo.Updater;
using WallpaperTurbo.Updater.Events;

namespace WallpaperTurbo.Tests;

public class UpdateCoordinatorVerificationTests : IDisposable
{
    private readonly DirectoryInfo _cache = Directory.CreateTempSubdirectory("WallpaperTurboTests-");

    public void Dispose() => _cache.Delete(recursive: true);

    private static readonly byte[] TestBytes = new byte[]
    {
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08,
        0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10
    };

    private static string ComputeSha256Hex(byte[] data)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(data);
        return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
    }

    private static UpdateManifest MakeManifest(
        string sha256,
        SignatureRequirement sig,
        ReleaseChannel channel,
        SemanticVersion version)
    {
        return new UpdateManifest(
            Version: version,
            Channel: channel,
            ReleaseNotes: "test fixture",
            DownloadUrl: "https://example.invalid/setup.exe",
            Sha256Hash: sha256,
            FileSizeBytes: TestBytes.Length,
            MinSupportedVersion: new SemanticVersion(1, 0, 0),
            IsRollbackEligible: false,
            MinSignatureRequirement: sig);
    }

    [Fact]
    public async Task Verify_PreviewReleaseWithEmptySha256_RejectsUpdate()
    {
        var manifest = MakeManifest(
            sha256: string.Empty,
            sig: SignatureRequirement.Sha256Only,
            channel: ReleaseChannel.Preview,
            version: new SemanticVersion(2, 0, 0, "rc.1"));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = TestBytes;

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Preview);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.NotNull(capturedError);
        Assert.Contains("SHA256", capturedError!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.False(fixture.Applier.ApplyWasCalled);
        Assert.NotNull(fixture.DownloadManager.LastDestinationPath);
        Assert.False(File.Exists(fixture.DownloadManager.LastDestinationPath!),
            "Empty-SHA256 rejection must clean up the partially downloaded file (Issue 3c).");
    }

    [Fact]
    public async Task Verify_PreviewReleaseWithValidSha256AndSha256Only_ReachesReadyToInstall()
    {
        var sha256 = ComputeSha256Hex(TestBytes);
        var manifest = MakeManifest(
            sha256: sha256,
            sig: SignatureRequirement.Sha256Only,
            channel: ReleaseChannel.Preview,
            version: new SemanticVersion(2, 0, 0, "rc.1"));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = TestBytes;

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Preview);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.Null(capturedError);
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Coordinator.CurrentState);
    }

    [Fact]
    public async Task Verify_StableReleaseWithValidSha256AndValidAuthenticode_ReachesReadyToInstall()
    {
        var sha256 = ComputeSha256Hex(TestBytes);
        var manifest = MakeManifest(
            sha256: sha256,
            sig: SignatureRequirement.Authenticode,
            channel: ReleaseChannel.Stable,
            version: new SemanticVersion(2, 0, 0));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = TestBytes;
        fixture.SignatureValidator.ReturnValue = true;

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.Null(capturedError);
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Coordinator.CurrentState);
    }

    [Fact]
    public async Task Verify_StableReleaseWithValidSha256ButInvalidAuthenticode_RejectsUpdate()
    {
        var sha256 = ComputeSha256Hex(TestBytes);
        var manifest = MakeManifest(
            sha256: sha256,
            sig: SignatureRequirement.Authenticode,
            channel: ReleaseChannel.Stable,
            version: new SemanticVersion(2, 0, 0));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = TestBytes;
        fixture.SignatureValidator.ReturnValue = false;

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.NotNull(capturedError);
        Assert.Contains("signature", capturedError!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.False(fixture.Applier.ApplyWasCalled);
    }

    [Fact]
    public async Task Verify_PreviewReleaseWithMismatchedSha256_RejectsUpdate()
    {
        var sha256 = ComputeSha256Hex(TestBytes);
        var manifest = MakeManifest(
            sha256: sha256,
            sig: SignatureRequirement.Sha256Only,
            channel: ReleaseChannel.Preview,
            version: new SemanticVersion(2, 0, 0, "rc.1"));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = new byte[] { 0xFF, 0xFE, 0xFD };

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Preview);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.NotNull(capturedError);
        Assert.Contains("hash", capturedError!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.False(fixture.Applier.ApplyWasCalled);
    }

    [Fact]
    public async Task Verify_StableUserWithManifestClaimingSha256Only_ReachesReadyToInstall()
    {
        // v1.2.5: The Stable channel now uses Sha256Only as its signature floor
        // (matching Preview/Nightly and the build-update-manifest.ps1 default).
        // A Stable user receiving a manifest that claims Sha256Only must
        // therefore reach ReadyToInstall, exactly like the Preview case below.
        var sha256 = ComputeSha256Hex(TestBytes);
        var manifest = MakeManifest(
            sha256: sha256,
            sig: SignatureRequirement.Sha256Only,
            channel: ReleaseChannel.Stable,
            version: new SemanticVersion(2, 0, 0));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = TestBytes;

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.Null(capturedError);
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Coordinator.CurrentState);
    }

    [Fact]
    public async Task Verify_PreviewUserWithManifestClaimingSha256Only_ReachesReadyToInstall()
    {
        // Happy-path for the user-channel-minimum check: Preview users accept
        // sha256-only (their channel default). This is the current pre-Fix-1
        // behavior, and the test guards against regression.
        var sha256 = ComputeSha256Hex(TestBytes);
        var manifest = MakeManifest(
            sha256: sha256,
            sig: SignatureRequirement.Sha256Only,
            channel: ReleaseChannel.Preview,
            version: new SemanticVersion(2, 0, 0, "rc.1"));

        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = manifest;
        fixture.DownloadManager.BytesToWrite = TestBytes;

        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, e) => capturedError = e;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Preview);
        await fixture.Coordinator.DownloadUpdateAsync();

        Assert.Null(capturedError);
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Coordinator.CurrentState);
    }

    [Fact]
    public async Task Install_WhenInstallerLaunchSucceeds_ShutsDownCurrentProcessAfterLaunch()
    {
        var fixture = await CreateReadyToInstallFixtureAsync();

        await fixture.Coordinator.InstallUpdateAsync();

        Assert.Equal(
            new[] { "shutdown-others", "launch-installer", "shutdown-current" },
            fixture.Events);
        Assert.Equal(UpdateState.Installing, fixture.Coordinator.CurrentState);
    }

    [Fact]
    public async Task Install_WhenInstallerLaunchFails_DoesNotShutDownCurrentProcess()
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        fixture.Applier.ExceptionToThrow = new InvalidOperationException("launch failed");
        UpdateErrorEventArgs? capturedError = null;
        fixture.Coordinator.ErrorOccurred += (_, error) => capturedError = error;

        await fixture.Coordinator.InstallUpdateAsync();

        Assert.Equal(new[] { "shutdown-others", "launch-installer" }, fixture.Events);
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.NotNull(capturedError);
        Assert.Contains("launch", capturedError!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Install_WhenOtherProcessesCannotBeStopped_DoesNotLaunchInstaller()
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        fixture.ProcessManager.ShutdownOthersResult = false;

        await fixture.Coordinator.InstallUpdateAsync();

        Assert.Equal(new[] { "shutdown-others" }, fixture.Events);
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Install_UnrelatedFailure_RetriesWithoutCheckingOrDownloading(bool launchFailed)
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        if (launchFailed)
            fixture.Applier.ExceptionToThrow = new System.ComponentModel.Win32Exception(1223);
        else
            fixture.ProcessManager.ShutdownOthersResult = false;

        await fixture.Coordinator.InstallUpdateAsync();

        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.True(fixture.Coordinator.CanRetryInstall);
        Assert.True(File.Exists(fixture.DownloadManager.LastDestinationPath));
        fixture.ProcessManager.ShutdownOthersResult = true;
        fixture.Applier.ExceptionToThrow = null;
        fixture.Events.Clear();

        await fixture.Coordinator.InstallUpdateAsync();

        Assert.Equal(new[] { "shutdown-others", "launch-installer", "shutdown-current" }, fixture.Events);
        Assert.Equal(1, fixture.UpdateService.CheckCount);
        Assert.Equal(1, fixture.DownloadManager.DownloadCount);
        Assert.False(fixture.Coordinator.CanRetryInstall);
        Assert.Equal(UpdateState.Installing, fixture.Coordinator.CurrentState);
    }

    [Fact]
    public async Task Install_RetryRechecksDigestAndDiscardsChangedFile()
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        fixture.ProcessManager.ShutdownOthersResult = false;
        await fixture.Coordinator.InstallUpdateAsync();
        fixture.Events.Clear();
        var path = fixture.DownloadManager.LastDestinationPath!;
        File.WriteAllBytes(path, new byte[TestBytes.Length]);

        await fixture.Coordinator.InstallUpdateAsync();
        Assert.False(File.Exists(path));
        File.WriteAllBytes(path, TestBytes);
        try
        {
            await fixture.Coordinator.InstallUpdateAsync();
            Assert.Empty(fixture.Events);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Download_BlockedCacheAllowsRetryAfterFolderIsRestored()
    {
        var cache = Path.GetTempFileName();
        try
        {
            var fixture = new CoordinatorFixture(cache);
            using var coordinator = fixture.Coordinator;
            fixture.UpdateService.ManifestToReturn = MakeManifest(ComputeSha256Hex(TestBytes),
                SignatureRequirement.Sha256Only, ReleaseChannel.Stable, new SemanticVersion(2, 0, 1));
            fixture.DownloadManager.BytesToWrite = TestBytes;
            await coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
            await coordinator.DownloadUpdateAsync();
            Assert.Equal(UpdateState.Failed, coordinator.CurrentState);

            File.Delete(cache);
            await coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
            await coordinator.DownloadUpdateAsync();
            Assert.Equal(UpdateState.ReadyToInstall, coordinator.CurrentState);
        }
        finally
        {
            if (File.Exists(cache)) File.Delete(cache);
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
        }
    }

    [Fact]
    public async Task Install_OfflineRecheckKeepsVerifiedRetry()
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        using var coordinator = fixture.Coordinator;
        fixture.Applier.ExceptionToThrow = new System.ComponentModel.Win32Exception(1223);
        await coordinator.InstallUpdateAsync();
        fixture.UpdateService.Offline = true;
        await coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
        Assert.True(coordinator.CanRetryInstall);

        fixture.Applier.ExceptionToThrow = null;
        await coordinator.InstallUpdateAsync();
        Assert.Equal(UpdateState.Installing, coordinator.CurrentState);
        Assert.Equal(1, fixture.DownloadManager.DownloadCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Install_OfflineRecheckNeverRestoresMissingOrDifferentChannelInstaller(bool removeFile)
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        using var coordinator = fixture.Coordinator;
        fixture.ProcessManager.ShutdownOthersResult = false;
        await coordinator.InstallUpdateAsync();
        if (removeFile) File.Delete(fixture.DownloadManager.LastDestinationPath!);
        fixture.UpdateService.Offline = true;

        await coordinator.CheckForUpdatesAsync(removeFile ? ReleaseChannel.Stable : ReleaseChannel.Preview);

        Assert.False(coordinator.CanRetryInstall);
    }

    [Fact]
    public async Task Install_ChangedFileIsRejectedBeforeShutdown()
    {
        var fixture = await CreateReadyToInstallFixtureAsync();
        var path = fixture.DownloadManager.LastDestinationPath!;
        File.WriteAllBytes(path, new byte[TestBytes.Length]);
        await fixture.Coordinator.InstallUpdateAsync();
        Assert.Empty(fixture.Events);
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Verify_CorruptFullSizeDownloadIsRemovedBeforeRetry()
    {
        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = MakeManifest(ComputeSha256Hex(TestBytes),
            SignatureRequirement.Sha256Only, ReleaseChannel.Stable, new SemanticVersion(3, 2, 1));
        fixture.DownloadManager.BytesToWrite = new byte[TestBytes.Length];
        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
        await fixture.Coordinator.DownloadUpdateAsync();
        Assert.Equal(UpdateState.Failed, fixture.Coordinator.CurrentState);
        Assert.False(File.Exists(fixture.DownloadManager.LastDestinationPath));
    }

    private async Task<CoordinatorFixture> CreateReadyToInstallFixtureAsync()
    {
        var fixture = new CoordinatorFixture(_cache.FullName);
        fixture.UpdateService.ManifestToReturn = MakeManifest(
            ComputeSha256Hex(TestBytes),
            SignatureRequirement.Sha256Only,
            ReleaseChannel.Stable,
            new SemanticVersion(2, 0, 0));
        fixture.DownloadManager.BytesToWrite = TestBytes;

        await fixture.Coordinator.CheckForUpdatesAsync(ReleaseChannel.Stable);
        await fixture.Coordinator.DownloadUpdateAsync();
        Assert.Equal(UpdateState.ReadyToInstall, fixture.Coordinator.CurrentState);
        return fixture;
    }

    // -----------------------------------------------------------------------
    // Test fakes
    // -----------------------------------------------------------------------
    private sealed class FakeUpdateService : IUpdateService
    {
        public bool Offline { get; set; }
        public int CheckCount { get; private set; }
        public UpdateManifest? ManifestToReturn;
        public Task<(bool IsAvailable, UpdateManifest? Manifest)> CheckForUpdatesAsync(
            ReleaseChannel channel,
            CancellationToken cancellationToken = default)
        {
            CheckCount++;
            if (Offline) throw new System.Net.Http.HttpRequestException("Offline");
            return Task.FromResult((ManifestToReturn != null, ManifestToReturn));
        }
    }

    private sealed class FakeDownloadManager : IDownloadManager
    {
        public byte[] BytesToWrite = Array.Empty<byte>();
        public int DownloadCount { get; private set; }
        public string? LastDestinationPath { get; private set; }
        public Task<string> DownloadUpdateAsync(
            UpdateManifest manifest,
            string destinationPath,
            IProgress<UpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(destinationPath, BytesToWrite);
            DownloadCount++;
            LastDestinationPath = destinationPath;
            return Task.FromResult(destinationPath);
        }
    }

    private sealed class FakeSignatureValidator : ISignatureValidator
    {
        public bool ReturnValue = true;
        public bool IsValidSignature(string filePath) => ReturnValue;
    }

    private sealed class FakeUpdateApplier : IUpdateApplier
    {
        private readonly List<string> _events;
        public bool ApplyWasCalled;
        public Exception? ExceptionToThrow;

        public FakeUpdateApplier(List<string> events) => _events = events;

        public void ApplyUpdate(string installerFilePath)
        {
            ApplyWasCalled = true;
            _events.Add("launch-installer");
            if (ExceptionToThrow is not null) throw ExceptionToThrow;
        }
    }

    private sealed class FakeProcessManager : IProcessManager
    {
        private readonly List<string> _events;
        public bool ShutdownOthersResult = true;

        public FakeProcessManager(List<string> events) => _events = events;

        public Task<bool> ShutdownOtherProcessesGracefullyAsync(int timeoutMilliseconds)
        {
            _events.Add("shutdown-others");
            return Task.FromResult(ShutdownOthersResult);
        }

        public void ShutdownCurrentProcessGracefully() => _events.Add("shutdown-current");
    }

    private sealed class CoordinatorFixture
    {
        public FakeUpdateService UpdateService { get; } = new();
        public FakeDownloadManager DownloadManager { get; } = new();
        public FakeSignatureValidator SignatureValidator { get; } = new();
        public List<string> Events { get; } = new();
        public FakeUpdateApplier Applier { get; }
        public FakeProcessManager ProcessManager { get; }
        public UpdateCoordinator Coordinator { get; }

        public CoordinatorFixture(string downloadDirectory)
        {
            Applier = new FakeUpdateApplier(Events);
            ProcessManager = new FakeProcessManager(Events);
            Coordinator = new UpdateCoordinator(
                UpdateService,
                DownloadManager,
                SignatureValidator,
                Applier,
                ProcessManager, downloadDirectory);
        }
    }
}
