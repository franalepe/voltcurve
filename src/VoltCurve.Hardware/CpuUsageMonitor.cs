using System.Runtime.InteropServices;

namespace VoltCurve.Hardware;

/// <summary>Reads system-wide CPU utilization (0–100 %) using Windows GetSystemTimes with zero allocations.</summary>
public sealed class CpuUsageMonitor
{
    private ulong prevIdle;
    private ulong prevKernel;
    private ulong prevUser;
    private bool initialized;

    /// <summary>Returns the average CPU utilization percentage since the previous call, or null on the first sample.</summary>
    public int? SamplePercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;

        var idleNow = ToUInt64(idle);
        var kernelNow = ToUInt64(kernel);
        var userNow = ToUInt64(user);

        if (!initialized)
        {
            prevIdle = idleNow;
            prevKernel = kernelNow;
            prevUser = userNow;
            initialized = true;
            return null;
        }

        var dIdle = idleNow >= prevIdle ? idleNow - prevIdle : 0;
        var dKernel = kernelNow >= prevKernel ? kernelNow - prevKernel : 0;
        var dUser = userNow >= prevUser ? userNow - prevUser : 0;

        prevIdle = idleNow;
        prevKernel = kernelNow;
        prevUser = userNow;

        return ComputePercent(dIdle, dKernel, dUser);
    }

    /// <summary>Computes CPU busy percentage from Windows GetSystemTimes deltas (kernel includes idle).</summary>
    public static int? ComputePercent(ulong deltaIdle, ulong deltaKernel, ulong deltaUser)
    {
        var total = deltaKernel + deltaUser;
        if (total == 0) return null;
        var busy = total > deltaIdle ? total - deltaIdle : 0;
        return Math.Clamp((int)Math.Round(100.0 * busy / total), 0, 100);
    }

    private static ulong ToUInt64(FileTime ft) => ((ulong)ft.High << 32) | ft.Low;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);
}
