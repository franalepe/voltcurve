using System.Runtime.InteropServices;

namespace VoltCurve.App.Services;

/// <summary>Localized menu labels shown when right-clicking the system tray icon.</summary>
public sealed record TrayMenuLabels(string OpenApp, string ShowOverlay, string HideOverlay, string ExitApp);

/// <summary>
/// Owns a dedicated Win32 thread running the hidden message window (global Ctrl+Shift+O hotkey + system tray icon)
/// and the click-through, per-pixel transparent DLSS-style overlay window. All methods are thread-safe.
/// </summary>
internal sealed class TrayAndOverlayHost : IDisposable
{
    private const uint WmDestroy = 0x0002;
    private const uint WmHotkey = 0x0312;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint WmNull = 0x0000;

    private const uint WmApp = 0x8000;
    private const uint WmTrayIcon = WmApp + 1;
    private const uint WmAppRender = WmApp + 2;
    private const uint WmAppVisibility = WmApp + 3;
    private const uint WmAppShutdown = WmApp + 4;

    private const int HotkeyId = 0x5643; // "VC"
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkO = 0x4F;

    private const uint WsPopup = 0x80000000;
    private const uint WsExTopMost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const nint HwndTopMost = -1;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;

    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;
    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const uint MonitorDefaultToPrimary = 1;

    private const uint CmdOpen = 1001;
    private const uint CmdToggleOverlay = 1002;
    private const uint CmdExit = 1003;

    private readonly Lock gate = new();
    private readonly ManualResetEventSlim ready = new(false);
    private readonly WndProcDelegate wndProc;
    private readonly string iconPath;
    private readonly Thread uiThread;

    private TrayMenuLabels labels;
    private OverlaySnapshot latestSnapshot = OverlaySnapshot.Empty;
    private OverlayCorner corner = OverlayCorner.TopRight;
    private OverlayScale scale = OverlayScale.Normal;
    private bool visible;
    private bool disposed;

    private nint msgHwnd;
    private nint overlayHwnd;
    private nint trayIconHandle;
    private uint taskbarCreatedMsg;
    private OverlayRenderer? renderer;
    private bool trayAdded;
    private bool hotkeyRegistered;

    public TrayAndOverlayHost(string iconPath, TrayMenuLabels labels)
    {
        this.iconPath = iconPath;
        this.labels = labels;
        wndProc = WindowProc;
        uiThread = new Thread(RunMessageLoop)
        {
            Name = "VoltCurve.TrayOverlay",
            IsBackground = true,
        };
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
    }

    public event Action? ToggleOverlayRequested;

    public event Action? ShowMainWindowRequested;

    public event Action? ExitRequested;

    public bool HotkeyRegistered => hotkeyRegistered;

    public void UpdateMenuLabels(TrayMenuLabels newLabels)
    {
        lock (gate) labels = newLabels;
    }

    public void UpdateLayout(OverlayCorner newCorner, OverlayScale newScale)
    {
        nint target;
        lock (gate)
        {
            if (disposed) return;
            corner = newCorner;
            scale = newScale;
            target = msgHwnd;
        }

        if (target != 0) _ = PostMessageW(target, WmAppRender, 0, 0);
    }

    public void SetVisible(bool show)
    {
        nint target;
        lock (gate)
        {
            if (disposed) return;
            visible = show;
            target = msgHwnd;
        }

        if (target != 0) _ = PostMessageW(target, WmAppVisibility, show ? 1 : 0, 0);
    }

    public void Render(OverlaySnapshot snapshot)
    {
        nint target;
        lock (gate)
        {
            if (disposed) return;
            latestSnapshot = snapshot;
            if (!visible) return;
            target = msgHwnd;
        }

        if (target != 0) _ = PostMessageW(target, WmAppRender, 0, 0);
    }

    public void Dispose()
    {
        nint target;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            visible = false;
            target = msgHwnd;
        }

        if (target != 0) _ = PostMessageW(target, WmAppShutdown, 0, 0);
        if (uiThread.IsAlive) uiThread.Join(TimeSpan.FromSeconds(3));
        ready.Dispose();
    }

    private void RunMessageLoop()
    {
        var hInstance = GetModuleHandleW(null);
        var className = "VoltCurveOverlayHost_" + Environment.ProcessId;
        var wc = new WndClassEx
        {
            Size = (uint)Marshal.SizeOf<WndClassEx>(),
            WndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            Instance = hInstance,
            ClassName = className,
        };
        _ = RegisterClassExW(ref wc);

        taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        msgHwnd = CreateWindowExW(
            WsExToolWindow, className, "VoltCurveTrayHost", WsPopup,
            0, 0, 0, 0, 0, 0, hInstance, 0);

        overlayHwnd = CreateWindowExW(
            WsExLayered | WsExTransparent | WsExTopMost | WsExToolWindow | WsExNoActivate,
            className, "VoltCurveOverlay", WsPopup,
            0, 0, 190, 106, 0, 0, hInstance, 0);

        renderer = new OverlayRenderer();
        if (msgHwnd != 0)
        {
            hotkeyRegistered = RegisterHotKey(msgHwnd, HotkeyId, ModControl | ModShift | ModNoRepeat, VkO);
            AddTrayIcon();
        }

        ready.Set();

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            _ = TranslateMessage(ref msg);
            _ = DispatchMessageW(ref msg);
        }

        CleanupOnThread();
        _ = UnregisterClassW(className, hInstance);
    }

    private nint WindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (hwnd == msgHwnd)
        {
            if (taskbarCreatedMsg != 0 && msg == taskbarCreatedMsg)
            {
                AddTrayIcon();
                return 0;
            }

            switch (msg)
            {
                case WmHotkey when (int)wParam == HotkeyId:
                    ToggleOverlayRequested?.Invoke();
                    return 0;
                case WmTrayIcon:
                    HandleTrayMessage((uint)(lParam & 0xFFFF));
                    return 0;
                case WmAppVisibility:
                    ApplyVisibility(wParam != 0);
                    return 0;
                case WmAppRender:
                    PaintOverlay();
                    return 0;
                case WmAppShutdown:
                    PostQuitMessage(0);
                    return 0;
                case WmDestroy:
                    PostQuitMessage(0);
                    return 0;
            }
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleTrayMessage(uint mouseMsg)
    {
        switch (mouseMsg)
        {
            case WmLButtonUp:
            case WmLButtonDblClk:
                ShowMainWindowRequested?.Invoke();
                break;
            case WmRButtonUp:
            case WmContextMenu:
                ShowTrayContextMenu();
                break;
        }
    }

    private void ShowTrayContextMenu()
    {
        if (msgHwnd == 0) return;

        TrayMenuLabels currentLabels;
        bool isVisible;
        lock (gate)
        {
            currentLabels = labels;
            isVisible = visible;
        }

        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            _ = AppendMenuW(menu, MfString, CmdOpen, currentLabels.OpenApp);
            _ = AppendMenuW(menu, MfString, CmdToggleOverlay, isVisible ? currentLabels.HideOverlay : currentLabels.ShowOverlay);
            _ = AppendMenuW(menu, MfSeparator, 0, null);
            _ = AppendMenuW(menu, MfString, CmdExit, currentLabels.ExitApp);

            _ = GetCursorPos(out var pt);
            _ = SetForegroundWindow(msgHwnd);
            var cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, msgHwnd, 0);
            _ = PostMessageW(msgHwnd, WmNull, 0, 0);

            switch (cmd)
            {
                case CmdOpen:
                    ShowMainWindowRequested?.Invoke();
                    break;
                case CmdToggleOverlay:
                    ToggleOverlayRequested?.Invoke();
                    break;
                case CmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    private void ApplyVisibility(bool show)
    {
        if (overlayHwnd == 0) return;
        if (show)
        {
            PaintOverlay();
            _ = ShowWindow(overlayHwnd, SwShowNoActivate);
            _ = SetWindowPos(overlayHwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        }
        else
        {
            _ = ShowWindow(overlayHwnd, SwHide);
        }
    }

    private void PaintOverlay()
    {
        if (overlayHwnd == 0 || renderer is null) return;

        OverlaySnapshot snapshot;
        OverlayCorner currentCorner;
        OverlayScale currentScale;
        bool isVisible;
        lock (gate)
        {
            snapshot = latestSnapshot;
            currentCorner = corner;
            currentScale = scale;
            isVisible = visible;
        }

        if (!isVisible) return;

        var dpi = GetDpiForWindow(overlayHwnd);
        var dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;
        var (width, height) = OverlayRenderer.GetPixelSize(currentScale, dpiScale);
        var (x, y) = ComputeCornerPosition(currentCorner, width, height, (int)Math.Round(16 * dpiScale));

        var hBitmap = renderer.RenderToBitmap(snapshot, width, height);
        if (hBitmap == 0) return;

        var screenDc = GetDC(0);
        var memDc = CreateCompatibleDC(screenDc);
        var oldBitmap = SelectObject(memDc, hBitmap);
        try
        {
            var ptDst = new Point { X = x, Y = y };
            var ptSrc = new Point { X = 0, Y = 0 };
            var size = new Size { Cx = width, Cy = height };
            var blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha,
            };

            _ = UpdateLayeredWindow(overlayHwnd, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, UlwAlpha);
            _ = SetWindowPos(overlayHwnd, HwndTopMost, x, y, width, height, SwpNoActivate);
        }
        finally
        {
            _ = SelectObject(memDc, oldBitmap);
            _ = DeleteDC(memDc);
            _ = ReleaseDC(0, screenDc);
            _ = DeleteObject(hBitmap);
        }
    }

    private static (int X, int Y) ComputeCornerPosition(OverlayCorner corner, int width, int height, int margin)
    {
        var origin = new Point { X = 0, Y = 0 };
        var monitor = MonitorFromPoint(origin, MonitorDefaultToPrimary);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info))
            return (margin, margin);

        var work = info.WorkArea;
        var x = corner is OverlayCorner.TopRight or OverlayCorner.BottomRight
            ? work.Right - width - margin
            : work.Left + margin;
        var y = corner is OverlayCorner.BottomLeft or OverlayCorner.BottomRight
            ? work.Bottom - height - margin
            : work.Top + margin;
        return (x, y);
    }

    private void AddTrayIcon()
    {
        if (msgHwnd == 0) return;
        if (trayIconHandle == 0 && File.Exists(iconPath))
            trayIconHandle = LoadImageW(0, iconPath, ImageIcon, 16, 16, LrLoadFromFile | LrDefaultSize);

        var data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Hwnd = msgHwnd,
            Id = 1,
            Flags = NifMessage | NifIcon | NifTip,
            CallbackMessage = WmTrayIcon,
            Icon = trayIconHandle,
            Tip = "VoltCurve",
        };
        trayAdded = Shell_NotifyIconW(NimAdd, ref data);
    }

    private void RemoveTrayIcon()
    {
        if (!trayAdded || msgHwnd == 0) return;
        var data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Hwnd = msgHwnd,
            Id = 1,
        };
        _ = Shell_NotifyIconW(NimDelete, ref data);
        trayAdded = false;
    }

    private void CleanupOnThread()
    {
        RemoveTrayIcon();
        if (hotkeyRegistered && msgHwnd != 0)
        {
            _ = UnregisterHotKey(msgHwnd, HotkeyId);
            hotkeyRegistered = false;
        }

        if (overlayHwnd != 0)
        {
            _ = DestroyWindow(overlayHwnd);
            overlayHwnd = 0;
        }

        if (msgHwnd != 0)
        {
            _ = DestroyWindow(msgHwnd);
            msgHwnd = 0;
        }

        if (trayIconHandle != 0)
        {
            _ = DestroyIcon(trayIconHandle);
            trayIconHandle = 0;
        }

        renderer?.Dispose();
        renderer = null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public nint WndProc;
        public int ClsExtra;
        public int WndExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public string? MenuName;
        public string ClassName;
        public nint IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Point Pt;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size
    {
        public int Cx;
        public int Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect MonitorArea;
        public Rect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Hwnd;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string className, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint RegisterWindowMessageW(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint DispatchMessageW(ref Msg msg);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void PostQuitMessage(int exitCode);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int cmdShow);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        nint hwnd, nint hdcDst, ref Point pptDst, ref Size psize,
        nint hdcSrc, ref Point pptSrc, uint crKey, ref BlendFunction pblend, uint flags);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint MonitorFromPoint(Point pt, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SelectObject(nint hdc, nint hObject);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint hMenu, uint flags, nuint idNewItem, string? newItem);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint flags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
}
