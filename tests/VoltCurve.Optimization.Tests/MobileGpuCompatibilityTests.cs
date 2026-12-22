using VoltCurve.Core;
using VoltCurve.Optimization.Simulation;

namespace VoltCurve.Optimization.Tests;

/// <summary>
/// Covers mobile / OEM laptop GPU edge cases (e.g., Dell GeForce MX450): locked VBIOSes that reject or silently
/// ignore V/F curve edits, missing voltage/power sensors, and narrower driver offset ranges.
/// </summary>
public sealed class MobileGpuCompatibilityTests
{
    private static readonly OptimizerSettings Quick = OptimizerSettings.For(OptimizationPreset.Quick);

    private sealed class LockedVfGpu(SimulatedGpu inner, bool silentIgnore) : IGpuControl
    {
        public int ApplyAttempts { get; private set; }
        public GpuIdentity Identity => inner.Identity;
        public bool CanWrite => inner.CanWrite;
        public StockCurve ReadStockCurve() => inner.ReadStockCurve();
        public CurveOffsets ReadOffsets() => inner.ReadOffsets();
        public Telemetry ReadTelemetry() => inner.ReadTelemetry();
        public void Reinitialize() => inner.Reinitialize();
        public void Dispose() => inner.Dispose();

        public void ApplyOffsets(CurveOffsets offsets)
        {
            ApplyAttempts++;
            if (silentIgnore) return;
            throw new GpuControlException("ClkVfPointsSetControl failed with NVAPI status -104 (NVAPI_NOT_SUPPORTED).", -104);
        }
    }

    private sealed class SensorlessGpu(SimulatedGpu inner) : IGpuControl
    {
        public GpuIdentity Identity => inner.Identity;
        public bool CanWrite => inner.CanWrite;
        public StockCurve ReadStockCurve() => inner.ReadStockCurve();
        public CurveOffsets ReadOffsets() => inner.ReadOffsets();
        public void ApplyOffsets(CurveOffsets offsets) => inner.ApplyOffsets(offsets);
        public void Reinitialize() => inner.Reinitialize();
        public void Dispose() => inner.Dispose();

        public Telemetry ReadTelemetry()
        {
            var t = inner.ReadTelemetry();
            return t with
            {
                MemoryClockMhz = 0,
                VoltageUv = 0,
                PowerW = 0,
                PowerLimitW = 0,
                LimitReasons = ClockLimitReasons.None,
            };
        }
    }

    private sealed class PositiveRangeLimitedGpu(SimulatedGpu inner, int maxPositiveOffsetKhz) : IGpuControl
    {
        public GpuIdentity Identity => inner.Identity;
        public bool CanWrite => inner.CanWrite;
        public StockCurve ReadStockCurve() => inner.ReadStockCurve();
        public CurveOffsets ReadOffsets() => inner.ReadOffsets();
        public Telemetry ReadTelemetry() => inner.ReadTelemetry();
        public void Reinitialize() => inner.Reinitialize();
        public void Dispose() => inner.Dispose();

        public void ApplyOffsets(CurveOffsets offsets)
        {
            if (offsets.OffsetsKhz.Any(o => o > maxPositiveOffsetKhz))
                throw new GpuControlException("ClkVfPointsSetControl failed with NVAPI status -5 (NVAPI_INVALID_ARGUMENT).", -5);
            inner.ApplyOffsets(offsets);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LockedVbios_FailsFastWithCurveWriteUnsupportedAndReportsRestored(bool silentIgnore)
    {
        var clock = new SimulatedClock();
        var inner = new SimulatedGpu(clock, seed: 1);
        var locked = new LockedVfGpu(inner, silentIgnore);
        var tester = new SimulatedStressTester(inner, clock, seed: 1);
        var optimizer = new CurveOptimizer(locked, tester, new InMemorySessionStore(), clock);
        var events = new EventCollector();

        var result = await optimizer.RunAsync(Quick, events, CancellationToken.None);

        Assert.Equal(OptimizationStatus.Failed, result.Status);
        Assert.Equal(OptimizationFailure.CurveWriteUnsupported, result.Failure);
        Assert.True(result.OffsetsRestored);
        Assert.Empty(result.Tests);
        Assert.DoesNotContain(events.Of<Warning>(), w => w.Kind == WarningKind.RestoreFailed);
        Assert.Equal(1, locked.ApplyAttempts);
    }

    [Fact]
    public async Task MissingVoltageAndPowerSensors_StillCompletesAndSkipsColdConfirm()
    {
        var clock = new SimulatedClock();
        var inner = new SimulatedGpu(clock, new SimulatedGpuOptions
        {
            ThermalDerateMhz = 90,
            HeatTimeConstant = TimeSpan.FromSeconds(15),
            HotLimitPenaltyMhz = 60,
        }, seed: 2);
        var sensorless = new SensorlessGpu(inner);
        var tester = new SimulatedStressTester(inner, clock, seed: 2);
        var optimizer = new CurveOptimizer(sensorless, tester, new InMemorySessionStore(), clock);

        var result = await optimizer.RunAsync(Quick, null, CancellationToken.None);

        Assert.Equal(OptimizationStatus.Completed, result.Status);
        Assert.True(result.OffsetsRestored);
        Assert.Equal(4, result.Anchors.Count);
        Assert.All(result.Anchors, a =>
        {
            Assert.Equal(0, a.AvgVoltageUv);
            Assert.Equal(0, a.AvgPowerW);
        });
        Assert.DoesNotContain(result.Tests, t => t.Kind == TestKind.ColdConfirm);
    }

    [Fact]
    public async Task MissingVoltageSensor_WithPowerCap_ReducesIntensityInsteadOfFailingAllAnchors()
    {
        var clock = new SimulatedClock();
        var inner = new SimulatedGpu(clock, new SimulatedGpuOptions
        {
            PowerCapW = 250,
            PowerLimitW = 250,
        }, seed: 4);
        var sensorless = new SensorlessGpu(inner);
        var tester = new SimulatedStressTester(inner, clock, seed: 4);
        var optimizer = new CurveOptimizer(sensorless, tester, new InMemorySessionStore(), clock);
        var events = new EventCollector();

        var result = await optimizer.RunAsync(Quick, events, CancellationToken.None);

        Assert.Equal(OptimizationStatus.Completed, result.Status);
        Assert.True(result.OffsetsRestored);
        Assert.Contains(result.Anchors, a => a.Limited && a.Intensity < 1.0);
        Assert.Contains(events.Of<Warning>(), w => w.Kind == WarningKind.IntensityReduced);
    }

    [Fact]
    public async Task NarrowDriverOffsetRange_TreatsRejectedCurveAsInvalidInsteadOfGpuUnresponsive()
    {
        var clock = new SimulatedClock();
        var inner = new SimulatedGpu(clock, seed: 3);
        var limited = new PositiveRangeLimitedGpu(inner, maxPositiveOffsetKhz: 160_000);
        var tester = new SimulatedStressTester(inner, clock, seed: 3);
        var optimizer = new CurveOptimizer(limited, tester, new InMemorySessionStore(), clock);

        var result = await optimizer.RunAsync(Quick, null, CancellationToken.None);

        Assert.Equal(OptimizationStatus.Completed, result.Status);
        Assert.True(result.OffsetsRestored);
        Assert.NotEmpty(result.Anchors);
        Assert.Contains(result.Tests, t => t.Detail == "Curve offset exceeded the driver's allowed range.");
    }

    [Fact]
    public void Recovery_SkipsWriteWhenOffsetsAlreadyMatchOriginal()
    {
        var clock = new SimulatedClock();
        var inner = new SimulatedGpu(clock, seed: 1);
        var locked = new LockedVfGpu(inner, silentIgnore: false);
        var store = new InMemorySessionStore();
        var stock = inner.ReadStockCurve();
        var session = new SessionState(
            "20261222-120000", SessionStatus.InProgress, clock.GetUtcNow(), clock.GetUtcNow(),
            inner.Identity, stock, CurveOffsets.Zero(stock.Points.Count), Quick,
            null, null, [], [], [], null, false, OptimizationFailure.None, null);
        store.Save(session);

        var recovered = new SessionRecovery(store, clock).Recover(session, locked);

        Assert.Equal(RecoveryRestore.Restored, recovered.Restore);
        Assert.Equal(0, locked.ApplyAttempts);
    }
}
