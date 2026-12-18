using WallpaperTurbo.UI.Services;
using WallpaperTurbo.UI.ViewModels;

namespace WallpaperTurbo.Tests;

public class TelemetryViewModelTests
{
    [Fact]
    public void GpuWarmupDoesNotShowAnErrorOrHideARealZero()
    {
        using var vm = new TelemetryViewModel();
        var metrics = new TelemetryMetrics { IsGpuSampling = true };
        vm.Update(metrics, true);
        Assert.Equal("…", vm.GpuText);
        metrics.IsGpuAvailable = true;
        vm.Update(metrics, true);
        Assert.Equal("0.0%", vm.GpuText);
        vm.Update(metrics, false);
        Assert.Equal("N/A", vm.GpuText);
    }

    [Fact]
    public void MissingMemoryCategoryDoesNotDisableGpuCounters()
    {
        using var provider = new PerformanceCounterTelemetryProvider
        {
            GetInstances = category => category == "GPU Engine"
                ? new[] { $"pid_{Environment.ProcessId}_luid_0_1_phys_0_eng_0_engtype_3D" }
                : throw new InvalidOperationException("Memory category unavailable")
        };
        Assert.True(provider.Initialize(Environment.ProcessId));
    }

    [Fact]
    public void MissingVideoDoesNotDisplayGuessedFrameRate()
    {
        var entry = new WallpaperEntry { Fps = "60 FPS", Resolution = "3840 x 2160" };
        Assert.Equal("Video details unavailable", entry.SourceVideoText);
    }

    [Fact]
    public void InvalidProcessClearsOldMeasurements()
    {
        using var provider = new PerformanceCounterTelemetryProvider();
        var metrics = new TelemetryMetrics
        {
            IsCpuAvailable = true, IsRamAvailable = true, IsGpuAvailable = true,
            IsGpu3DAssistAvailable = true, IsVideoDecodeAvailable = true, IsVramAvailable = true
        };
        provider.Poll(123, metrics);
        Assert.False(metrics.IsCpuAvailable);
        Assert.False(metrics.IsRamAvailable);
        Assert.False(metrics.IsGpuAvailable);
        Assert.False(metrics.IsGpu3DAssistAvailable);
        Assert.False(metrics.IsVideoDecodeAvailable);
        Assert.False(metrics.IsVramAvailable);
    }

    [Fact]
    public void Update_FormatsAvailableRealMeasurements()
    {
        var viewModel = new TelemetryViewModel();
        var metrics = new TelemetryMetrics
        {
            CpuUsage = 3.25,
            IsCpuAvailable = true,
            GpuUsage = 7.75,
            IsGpuAvailable = true,
            RamUsageGb = 0.125,
            IsRamAvailable = true,
            Uptime = TimeSpan.FromSeconds(65)
        };

        viewModel.Update(metrics, true);

        Assert.Equal("3.3%", viewModel.CpuText);
        Assert.Equal("7.8%", viewModel.GpuText);
        Assert.Equal("0.13 GB", viewModel.RamText);
        Assert.Equal("00:01:05", viewModel.UptimeText);
    }

    [Fact]
    public void Update_DoesNotPresentUnavailableMeasurementsAsZero()
    {
        var viewModel = new TelemetryViewModel();

        viewModel.Update(new TelemetryMetrics(), true);

        Assert.Equal("N/A", viewModel.CpuText);
        Assert.Equal("N/A", viewModel.GpuText);
        Assert.Equal("N/A", viewModel.VramText);
        Assert.Equal("N/A", viewModel.FpsText);
    }

    [Fact]
    public void Update_HidesStaleMeasurementsWhenEngineStops()
    {
        var viewModel = new TelemetryViewModel();
        var metrics = new TelemetryMetrics
        {
            CpuUsage = 12,
            IsCpuAvailable = true,
            RamUsageGb = 0.5,
            IsRamAvailable = true
        };

        viewModel.Update(metrics, false);

        Assert.Equal("N/A", viewModel.CpuText);
        Assert.Equal("N/A", viewModel.RamText);
        Assert.Equal("00:00:00", viewModel.UptimeText);
    }
}
