using System.Runtime.InteropServices;
using VoltCurve.Core;

namespace VoltCurve.Hardware;

/// <summary>NVML utilization rates (percent).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NvmlUtilization
{
    public uint Gpu;
    public uint Memory;
}

/// <summary>P/Invoke declarations for nvml.dll plus status checking.</summary>
internal static partial class Nvml
{
    private const string Dll = "nvml.dll";

    public const uint ClockGraphics = 0;
    public const uint ClockMemory = 2;
    public const int ErrorSuccess = 0;
    public const int ErrorNotSupported = 3;
    public const int ErrorNoPermission = 4;
    public const int ErrorFunctionNotFound = 17;

    /// <summary>True when NVML reports that this GPU or driver does not expose the requested sensor.</summary>
    public static bool IsUnsupported(int status) =>
        status is ErrorNotSupported or ErrorNoPermission or ErrorFunctionNotFound;

    /// <summary>Calls an NVML uint getter and returns 0 when the sensor or export is unsupported on this GPU/driver.</summary>
    public static uint ReadOptionalUInt(Func<uint> getter)
    {
        try
        {
            return getter();
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
    }

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlInit_v2();

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlShutdown();

    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetHandleByPciBusId_v2(string pciBusId, out nint device);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetPowerUsage(nint device, out uint milliwatts);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetEnforcedPowerLimit(nint device, out uint milliwatts);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetClockInfo(nint device, uint clockType, out uint mhz);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetTemperature(nint device, uint sensor, out uint celsius);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetUtilizationRates(nint device, out NvmlUtilization utilization);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetCurrentClocksEventReasons(nint device, out ulong reasons);

    [LibraryImport(Dll)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int nvmlDeviceGetCurrentClocksThrottleReasons(nint device, out ulong reasons);

    /// <summary>Throws <see cref="GpuControlException"/> naming the function if the NVML status is not success (0).</summary>
    public static void Check(int status, string function)
    {
        if (status != 0)
            throw new GpuControlException($"{function} failed with NVML status {status}.", status);
    }

    /// <summary>Reads the clock limit reasons, using the pre-rename export on older drivers, or 0 if unsupported.</summary>
    public static ulong GetClockEventReasons(nint device)
    {
        int status;
        ulong reasons;
        try
        {
            status = nvmlDeviceGetCurrentClocksEventReasons(device, out reasons);
        }
        catch (EntryPointNotFoundException)
        {
            try
            {
                status = nvmlDeviceGetCurrentClocksThrottleReasons(device, out reasons);
            }
            catch (EntryPointNotFoundException)
            {
                return 0;
            }
        }

        if (status == ErrorSuccess) return reasons;
        if (IsUnsupported(status)) return 0;
        Check(status, "nvmlDeviceGetCurrentClocksEventReasons");
        return 0;
    }
}
