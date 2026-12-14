using System.Diagnostics;
using System.Runtime.InteropServices;
using VoltCurve.Core;

namespace VoltCurve.Hardware;

/// <summary>
/// Passive, zero-injection FPS monitor using Windows ETW (DXGI, D3D9, DxgKrnl Present events).
/// Requires administrator privileges (or Performance Log Users); degrades gracefully when unavailable.
/// </summary>
public sealed unsafe class EtwFpsMonitor : IDisposable
{
    private const string SessionName = "VoltCurveFpsSession";

    // Verified Windows 10/11 graphics ETW provider GUIDs.
    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3d9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnlProvider = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    private const ulong DxgiEventsKeyword = 0x2;
    private const ulong D3d9EventsKeyword = 0x2;
    private const ulong DxgKrnlPresentKeyword = 0x08000001;

    private const ushort DxgiPresentStartId = 42;
    private const ushort DxgiPresentMpoStartId = 55;
    private const ushort D3d9PresentStartId = 1;
    private const ushort DxgKrnlPresentId = 184;

    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const ulong InvalidTraceHandle = ulong.MaxValue;

    private readonly FpsTracker tracker = new();
    private readonly uint selfPid = (uint)Environment.ProcessId;
    private readonly EventRecordCallback callback;
    private readonly long qpcFrequency = Stopwatch.Frequency;
    private ulong sessionHandle;
    private ulong traceHandle = InvalidTraceHandle;
    private nint loggerNamePtr;
    private Thread? workerThread;
    private bool disposed;

    /// <summary>True when the real-time ETW session started and is actively receiving frame events.</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>Non-null error description if ETW could not be started (e.g., lack of elevation).</summary>
    public string? ErrorMessage { get; private set; }

    public EtwFpsMonitor()
    {
        callback = OnEventRecord;
    }

    /// <summary>Starts the real-time ETW session; safe to call without administrator rights.</summary>
    public void Start()
    {
        if (disposed || workerThread is not null) return;

        // Clean up any orphaned session left by an unexpected exit.
        StopSessionByName();

        var propsSize = sizeof(EventTraceProperties) + (SessionName.Length + 1) * 2;
        var propsBuffer = Marshal.AllocHGlobal(propsSize);
        try
        {
            new Span<byte>((void*)propsBuffer, propsSize).Clear();
            var props = (EventTraceProperties*)propsBuffer;
            props->WnodeBufferSize = (uint)propsSize;
            props->WnodeClientContext = 1; // QPC timestamps
            props->WnodeFlags = WnodeFlagTracedGuid;
            props->BufferSize = 16; // 16 KB buffers for low-latency real-time delivery
            props->MinimumBuffers = 2;
            props->MaximumBuffers = 16;
            props->LogFileMode = EventTraceRealTimeMode;
            props->FlushTimer = 1; // Flush every 1 s max
            props->LoggerNameOffset = (uint)sizeof(EventTraceProperties);

            var status = StartTraceW(out sessionHandle, SessionName, propsBuffer);
            if (status != 0)
            {
                sessionHandle = 0;
                IsAvailable = false;
                ErrorMessage = $"ETW StartTrace failed (Win32 error {status}).";
                return;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propsBuffer);
        }

        // Enable graphics providers (level 5 = verbose, filtered by keyword + event ID in callback).
        var s1 = EnableProvider(DxgiProvider, DxgiEventsKeyword);
        var s2 = EnableProvider(D3d9Provider, D3d9EventsKeyword);
        var s3 = EnableProvider(DxgKrnlProvider, DxgKrnlPresentKeyword);
        if (s1 != 0 && s2 != 0 && s3 != 0)
        {
            StopSessionByName();
            sessionHandle = 0;
            IsAvailable = false;
            ErrorMessage = $"ETW EnableTraceEx2 failed ({s1}, {s2}, {s3}).";
            return;
        }

        loggerNamePtr = Marshal.StringToHGlobalUni(SessionName);
        var logfile = new EventTraceLogfileW
        {
            LoggerName = loggerNamePtr,
            ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord,
            EventRecordCallback = Marshal.GetFunctionPointerForDelegate(callback),
        };

        traceHandle = OpenTraceW(ref logfile);
        if (traceHandle == InvalidTraceHandle)
        {
            var err = Marshal.GetLastWin32Error();
            StopSessionByName();
            sessionHandle = 0;
            Marshal.FreeHGlobal(loggerNamePtr);
            loggerNamePtr = 0;
            IsAvailable = false;
            ErrorMessage = $"ETW OpenTrace failed (Win32 error {err}).";
            return;
        }

        IsAvailable = true;
        ErrorMessage = null;
        workerThread = new Thread(ProcessLoop)
        {
            Name = "VoltCurve.EtwFps",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        workerThread.Start();
    }

    /// <summary>Returns the current FPS of the active foreground application, or null when idle or unavailable.</summary>
    public double? GetForegroundFps()
    {
        if (!IsAvailable || disposed) return null;
        var pid = ResolveForegroundProcessId();
        if (pid == 0 || pid == selfPid || IsIgnoredShellProcess(pid)) return null;
        return tracker.GetFps(pid, Stopwatch.GetTimestamp(), qpcFrequency);
    }

    /// <summary>Struct sizes verified by unit tests against the Windows x64 ETW SDK layout.</summary>
    public static (int PropertiesSize, int HeaderSize, int LogfileSize) GetNativeStructSizes() =>
        (sizeof(EventTraceProperties), sizeof(EventHeader), sizeof(EventTraceLogfileW));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        IsAvailable = false;

        if (traceHandle != InvalidTraceHandle)
        {
            _ = CloseTrace(traceHandle);
            traceHandle = InvalidTraceHandle;
        }

        StopSessionByName();
        sessionHandle = 0;

        if (workerThread is { IsAlive: true })
            workerThread.Join(TimeSpan.FromSeconds(2));
        workerThread = null;

        if (loggerNamePtr != 0)
        {
            Marshal.FreeHGlobal(loggerNamePtr);
            loggerNamePtr = 0;
        }

        tracker.Clear();
    }

    private uint EnableProvider(Guid provider, ulong matchAnyKeyword)
    {
        var guid = provider;
        return EnableTraceEx2(sessionHandle, ref guid, EventControlCodeEnableProvider, 5, matchAnyKeyword, 0, 0, 0);
    }

    private void ProcessLoop()
    {
        var handle = traceHandle;
        if (handle == InvalidTraceHandle) return;
        _ = ProcessTrace(&handle, 1, 0, 0);
    }

    private void OnEventRecord(EventRecord* record)
    {
        if (disposed || record is null) return;

        var provider = record->EventHeader.ProviderId;
        var id = record->EventHeader.EventId;
        PresentSource source;

        if (provider == DxgiProvider)
        {
            if (id != DxgiPresentStartId && id != DxgiPresentMpoStartId) return;
            source = PresentSource.Dxgi;
        }
        else if (provider == D3d9Provider)
        {
            if (id != D3d9PresentStartId) return;
            source = PresentSource.D3d9;
        }
        else if (provider == DxgKrnlProvider)
        {
            if (id != DxgKrnlPresentId) return;
            source = PresentSource.DxgKrnl;
        }
        else
        {
            return;
        }

        var pid = record->EventHeader.ProcessId;
        if (pid == 0 || pid == selfPid) return;
        tracker.RecordPresent(pid, source, record->EventHeader.TimeStamp, qpcFrequency);
    }

    private static void StopSessionByName()
    {
        var propsSize = sizeof(EventTraceProperties) + (SessionName.Length + 1) * 2;
        var propsBuffer = Marshal.AllocHGlobal(propsSize);
        try
        {
            new Span<byte>((void*)propsBuffer, propsSize).Clear();
            var props = (EventTraceProperties*)propsBuffer;
            props->WnodeBufferSize = (uint)propsSize;
            props->LoggerNameOffset = (uint)sizeof(EventTraceProperties);
            _ = ControlTraceW(0, SessionName, propsBuffer, EventTraceControlStop);
        }
        finally
        {
            Marshal.FreeHGlobal(propsBuffer);
        }
    }

    private static uint ResolveForegroundProcessId()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0) return 0;

        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return 0;

        // UWP / Microsoft Store games are hosted inside ApplicationFrameHost; find the real CoreWindow child PID.
        if (IsProcessNamed(pid, "ApplicationFrameHost"))
        {
            uint childPid = 0;
            _ = EnumChildWindows(hwnd, (child, lParam) =>
            {
                _ = GetWindowThreadProcessId(child, out var cpid);
                if (cpid != 0 && cpid != pid)
                {
                    childPid = cpid;
                    return false;
                }

                return true;
            }, 0);
            if (childPid != 0) return childPid;
        }

        return pid;
    }

    private static bool IsIgnoredShellProcess(uint pid) =>
        IsProcessNamed(pid, "explorer") || IsProcessNamed(pid, "dwm") || IsProcessNamed(pid, "ShellHost");

    private static bool IsProcessNamed(uint pid, string expectedName)
    {
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(EventRecord* eventRecord);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    // Exact x64 Windows SDK layouts (evntrace.h / evntcons.h).
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    private struct EventTraceProperties
    {
        [FieldOffset(0)] public uint WnodeBufferSize;
        [FieldOffset(40)] public uint WnodeClientContext;
        [FieldOffset(44)] public uint WnodeFlags;
        [FieldOffset(48)] public uint BufferSize;
        [FieldOffset(52)] public uint MinimumBuffers;
        [FieldOffset(56)] public uint MaximumBuffers;
        [FieldOffset(64)] public uint LogFileMode;
        [FieldOffset(68)] public uint FlushTimer;
        [FieldOffset(116)] public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct EventHeader
    {
        [FieldOffset(12)] public uint ProcessId;
        [FieldOffset(16)] public long TimeStamp;
        [FieldOffset(24)] public Guid ProviderId;
        [FieldOffset(40)] public ushort EventId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct EventRecord
    {
        [FieldOffset(0)] public EventHeader EventHeader;
    }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EventTraceLogfileW
    {
        [FieldOffset(8)] public nint LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public nint EventRecordCallback;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, nint properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, nint properties, uint controlCode);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint EnableTraceEx2(
        ulong traceHandle, ref Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, nint enableParameters);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ulong OpenTraceW(ref EventTraceLogfileW logfile);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ProcessTrace(ulong* handleArray, uint handleCount, nint startTime, nint endTime);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hwndParent, EnumWindowsProc lpEnumFunc, nint lParam);
}
