namespace WallpaperTurbo.Core.Updates.Models;

public sealed class UpdaterSettings
{
    public bool AutoUpdateEnabled { get; set; } = true;
    public bool CheckOnStartup { get; set; } = true;
    public string? PendingInstallVersion { get; set; }
    public bool SkipStartupCheckOnce { get; set; }
    public ReleaseChannel ReleaseChannel { get; set; } = ReleaseChannel.Stable;

    public UpdaterSettings Clone()
    {
        return new UpdaterSettings
        {
            AutoUpdateEnabled = AutoUpdateEnabled,
            CheckOnStartup = CheckOnStartup,
            PendingInstallVersion = PendingInstallVersion,
            SkipStartupCheckOnce = SkipStartupCheckOnce,
            ReleaseChannel = ReleaseChannel
        };
    }
}
