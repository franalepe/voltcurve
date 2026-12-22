using Microsoft.UI.Dispatching;
using VoltCurve.Core;
using VoltCurve.Hardware;

namespace VoltCurve.App.Services;

/// <summary>
/// Coordinates the DLSS-style overlay window, passive ETW FPS monitor, GPU telemetry sampling (500 ms)
/// and system tray icon. Used from the UI thread.
/// </summary>
public sealed class OverlayController : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);

    private readonly GpuSession session;
    private readonly TrayAndOverlayHost host;
    private readonly CpuUsageMonitor cpuMonitor = new();
    private DispatcherQueueTimer? timer;
    private EtwFpsMonitor? fpsMonitor;
    private int? lastCpuPercent;
    private bool ticking;
    private bool disposed;

    private OverlayController(GpuSession session)
    {
        this.session = session;
        Settings = AppSettings.Load();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        host = new TrayAndOverlayHost(iconPath, BuildLabels());
        host.UpdateLayout(Settings.OverlayCorner, Settings.OverlayScale);
        host.ToggleOverlayRequested += () => session.Dispatcher.TryEnqueue(Toggle);
        host.ShowMainWindowRequested += () => session.Dispatcher.TryEnqueue(() => ShowMainWindowRequested?.Invoke());
        host.ExitRequested += () => session.Dispatcher.TryEnqueue(() => ExitRequested?.Invoke());
    }

    public static OverlayController? Current { get; private set; }

    public AppSettings Settings { get; private set; }

    public bool IsVisible { get; private set; }

    public bool HotkeyRegistered => host.HotkeyRegistered;

    public bool FpsAvailable => session.DemoMode || fpsMonitor is { IsAvailable: true };

    public event Action? StateChanged;

    public event Action? ShowMainWindowRequested;

    public event Action? ExitRequested;

    public event Action? MinimizeToTrayRequested;

    public static OverlayController Create(GpuSession session)
    {
        Current?.Dispose();
        var controller = new OverlayController(session);
        Current = controller;
        if (controller.Settings.OverlayEnabled || session.Options.ShowOverlay)
            controller.SetVisible(true, persist: false);
        return controller;
    }

    public void Toggle() => SetVisible(!IsVisible, persist: true);

    public void SetVisible(bool show, bool persist = true)
    {
        if (disposed) return;
        if (IsVisible == show)
        {
            if (persist && Settings.OverlayEnabled != show) SaveSettings(Settings with { OverlayEnabled = show });
            return;
        }

        IsVisible = show;
        if (persist) SaveSettings(Settings with { OverlayEnabled = show });

        if (show)
        {
            _ = cpuMonitor.SamplePercent();
            StartFpsMonitor();
            host.UpdateLayout(Settings.OverlayCorner, Settings.OverlayScale);
            host.SetVisible(true);
            StartTimer();
            _ = SampleOnceAsync();
        }
        else
        {
            StopTimer();
            host.SetVisible(false);
            StopFpsMonitor();
        }

        StateChanged?.Invoke();
    }

    public void UpdatePreferences(OverlayCorner corner, OverlayScale scale, bool minimizeToTray)
    {
        if (disposed) return;
        SaveSettings(Settings with
        {
            OverlayCorner = corner,
            OverlayScale = scale,
            MinimizeToTray = minimizeToTray,
        });
        host.UpdateLayout(corner, scale);
        StateChanged?.Invoke();
    }

    public void RequestMinimizeToTray() => MinimizeToTrayRequested?.Invoke();

    public void RefreshLanguage(string language)
    {
        if (disposed) return;
        SaveSettings(Settings with { Language = language });
        host.UpdateMenuLabels(BuildLabels());
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        IsVisible = false;
        StopTimer();
        StopFpsMonitor();
        host.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    private void SaveSettings(AppSettings updated)
    {
        Settings = updated;
        try
        {
            AppSettings.Save(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void StartFpsMonitor()
    {
        if (session.DemoMode || fpsMonitor is not null) return;
        var monitor = new EtwFpsMonitor();
        monitor.Start();
        fpsMonitor = monitor;
    }

    private void StopFpsMonitor()
    {
        fpsMonitor?.Dispose();
        fpsMonitor = null;
    }

    private void StartTimer()
    {
        if (timer is not null) return;
        timer = session.Dispatcher.CreateTimer();
        timer.Interval = RefreshInterval;
        timer.Tick += (_, _) => _ = SampleOnceAsync();
        timer.Start();
    }

    private void StopTimer()
    {
        timer?.Stop();
        timer = null;
    }

    private async Task SampleOnceAsync()
    {
        if (ticking || disposed || !IsVisible) return;
        ticking = true;
        try
        {
            var gpu = session.Gpu;
            var demo = session.DemoMode;
            var monitor = fpsMonitor;

            var snapshot = await Task.Run(() =>
            {
                Telemetry? t = null;
                try
                {
                    t = gpu?.ReadTelemetry();
                }
                catch (GpuControlException)
                {
                }

                double? fps = demo
                    ? (t is { UtilizationPercent: > 20 } ? Math.Round(60 + t.Value.GraphicsClockMhz / 25.0) : null)
                    : monitor?.GetForegroundFps();

                var cpu = cpuMonitor.SamplePercent() ?? lastCpuPercent;
                lastCpuPercent = cpu;

                return t is { } s
                    ? new OverlaySnapshot(
                        fps,
                        s.TemperatureC > 0 ? s.TemperatureC : null,
                        s.PowerW > 0 ? s.PowerW : null,
                        s.GraphicsClockMhz > 0 ? s.GraphicsClockMhz : null,
                        s.VoltageUv > 0 ? (int)Math.Round(s.VoltageUv / 1000.0) : null,
                        cpu)
                    : new OverlaySnapshot(fps, null, null, null, null, cpu);
            });

            if (!disposed && IsVisible) host.Render(snapshot);
        }
        finally
        {
            ticking = false;
        }
    }

    private static TrayMenuLabels BuildLabels() => new(
        Loc.Get("Tray_Open"),
        Loc.Get("Tray_ShowOverlay"),
        Loc.Get("Tray_HideOverlay"),
        Loc.Get("Tray_Exit"));
}
