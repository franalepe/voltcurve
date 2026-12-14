using VoltCurve.Core;

namespace VoltCurve.Hardware.Tests;

public sealed class FpsTrackerTests
{
    private const long Freq = 10_000_000; // 10 MHz QPC

    [Fact]
    public void Steady60Fps_ComputesAccurateFps()
    {
        var tracker = new FpsTracker();
        var step = Freq / 60;
        long now = Freq * 10;
        for (var i = 0; i < 61; i++)
            tracker.RecordPresent(1234, PresentSource.Dxgi, now + i * step, Freq);

        var fps = tracker.GetFps(1234, now + 60 * step, Freq);
        Assert.NotNull(fps);
        Assert.InRange(fps.Value, 59.0, 61.0);
    }

    [Fact]
    public void Steady144Fps_ComputesAccurateFps()
    {
        var tracker = new FpsTracker();
        var step = (long)Math.Round(Freq / 144.0);
        long now = Freq * 5;
        for (var i = 0; i <= 100; i++)
            tracker.RecordPresent(4321, PresentSource.Dxgi, now + i * step, Freq);

        var fps = tracker.GetFps(4321, now + 100 * step, Freq);
        Assert.NotNull(fps);
        Assert.InRange(fps.Value, 142.0, 146.0);
    }

    [Fact]
    public void OverlappingDxgiAndDxgKrnl_DoesNotDoubleCount()
    {
        var tracker = new FpsTracker();
        var step = Freq / 60;
        long start = Freq * 10;
        for (var i = 0; i <= 60; i++)
        {
            var ts = start + i * step;
            tracker.RecordPresent(5555, PresentSource.Dxgi, ts, Freq);
            tracker.RecordPresent(5555, PresentSource.DxgKrnl, ts + 500, Freq);
        }

        var fps = tracker.GetFps(5555, start + 60 * step, Freq);
        Assert.NotNull(fps);
        Assert.InRange(fps.Value, 59.0, 61.0);
    }

    [Fact]
    public void VulkanProcessWithoutDxgi_FallsBackToDxgKrnl()
    {
        var tracker = new FpsTracker();
        var step = Freq / 100;
        long start = Freq * 10;
        for (var i = 0; i <= 50; i++)
            tracker.RecordPresent(7777, PresentSource.DxgKrnl, start + i * step, Freq);

        var fps = tracker.GetFps(7777, start + 50 * step, Freq);
        Assert.NotNull(fps);
        Assert.InRange(fps.Value, 98.0, 102.0);
    }

    [Fact]
    public void IdleOrSingleFrame_ReturnsNull()
    {
        var tracker = new FpsTracker();
        long start = Freq * 10;
        tracker.RecordPresent(9001, PresentSource.Dxgi, start, Freq);
        Assert.Null(tracker.GetFps(9001, start + 1000, Freq));

        tracker.RecordPresent(9001, PresentSource.Dxgi, start + Freq / 60, Freq);
        Assert.NotNull(tracker.GetFps(9001, start + Freq / 30, Freq));

        // After > 1.2 s with no new frames, process is treated as idle ("-- FPS").
        Assert.Null(tracker.GetFps(9001, start + Freq * 2, Freq));
    }

    [Fact]
    public void ProcessesAreIsolated()
    {
        var tracker = new FpsTracker();
        long start = Freq * 10;
        for (var i = 0; i <= 30; i++)
        {
            tracker.RecordPresent(100, PresentSource.Dxgi, start + i * (Freq / 30), Freq);
            tracker.RecordPresent(200, PresentSource.Dxgi, start + i * (Freq / 120), Freq);
        }

        var fpsA = tracker.GetFps(100, start + Freq, Freq);
        var fpsB = tracker.GetFps(200, start + 30 * (Freq / 120), Freq);
        Assert.NotNull(fpsA);
        Assert.NotNull(fpsB);
        Assert.InRange(fpsA.Value, 29.0, 31.0);
        Assert.InRange(fpsB.Value, 118.0, 122.0);
    }

    [Fact]
    public void NativeEtwStructSizes_MatchWindowsX64Sdk()
    {
        var (props, header, logfile) = EtwFpsMonitor.GetNativeStructSizes();
        Assert.Equal(120, props);
        Assert.Equal(80, header);
        Assert.Equal(448, logfile);
    }

    [Fact]
    public void CpuUsage_ComputesAccuratePercentage()
    {
        Assert.Null(CpuUsageMonitor.ComputePercent(0, 0, 0));
        Assert.Equal(0, CpuUsageMonitor.ComputePercent(1000, 1000, 0));
        Assert.Equal(50, CpuUsageMonitor.ComputePercent(500, 600, 400));
        Assert.Equal(100, CpuUsageMonitor.ComputePercent(0, 400, 600));
    }

    [Fact]
    public void CpuUsage_LiveSampleReturnsValidRange()
    {
        var monitor = new CpuUsageMonitor();
        Assert.Null(monitor.SamplePercent());
        Thread.Sleep(50);
        var pct = monitor.SamplePercent();
        Assert.NotNull(pct);
        Assert.InRange(pct.Value, 0, 100);
    }
}
