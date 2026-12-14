using System.Globalization;
using System.Runtime.InteropServices;

namespace VoltCurve.App.Services;

/// <summary>Values rendered inside the DLSS-style overlay card.</summary>
public readonly record struct OverlaySnapshot(
    double? Fps,
    int? TemperatureC,
    double? PowerW,
    int? ClockMhz,
    int? VoltageMv,
    int? CpuPercent)
{
    public static OverlaySnapshot Empty => new(null, null, null, null, null, null);
}

/// <summary>
/// Renders the NVIDIA DLSS-style HUD card into a 32-bit premultiplied BGRA DIB section using the built-in
/// Windows GDI+ flat API (zero third-party dependencies), ready for UpdateLayeredWindow.
/// </summary>
internal sealed class OverlayRenderer : IDisposable
{
    // ARGB colors matching the NVIDIA DLSS benchmark card look.
    private const uint TopBackgroundArgb = 0xE0111316; // #111316 @ 88% opacity
    private const uint TopBorderArgb = 0xD82A3038;     // subtle crisp edge
    private const uint NvidiaGreenArgb = 0xFF76B900;   // solid #76B900
    private const uint BottomBarArgb = 0xFA76B900;     // crisp solid #76B900 bar
    private const uint IdleFpsArgb = 0xFF9AA4B0;       // neutral grey for "--"
    private const uint IdleLabelArgb = 0xFF8C96A3;
    private const uint BottomTextArgb = 0xFF050705;    // maximum contrast black on green

    private const int PixelFormat32bppPArgb = 0xE200B;
    private const int UnitPixel = 2;
    private const int FontStyleBold = 1;
    private const int StringAlignmentCenter = 1;
    private const int SmoothingModeAntiAlias = 4;
    private const int TextRenderingHintAntiAliasGridFit = 3;
    private const int DibRgbColors = 0;

    private nint gdiplusToken;
    private bool disposed;

    public OverlayRenderer()
    {
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        _ = GdiplusStartup(out gdiplusToken, ref input, 0);
    }

    /// <summary>Returns the pixel dimensions of the card for a scale preset and monitor DPI.</summary>
    public static (int Width, int Height) GetPixelSize(OverlayScale scale, double dpiScale)
    {
        var (dipW, dipH) = scale switch
        {
            OverlayScale.Small => (194.0, 104.0),
            OverlayScale.Large => (272.0, 146.0),
            _ => (228.0, 122.0),
        };
        return ((int)Math.Round(dipW * dpiScale), (int)Math.Round(dipH * dpiScale));
    }

    /// <summary>
    /// Creates a 32bpp PARGB DIB section and draws the card into it. Caller must DeleteObject the returned HBITMAP.
    /// </summary>
    public nint RenderToBitmap(OverlaySnapshot data, int width, int height)
    {
        if (disposed || gdiplusToken == 0 || width <= 0 || height <= 0) return 0;

        var bmi = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = Marshal.SizeOf<BitmapInfoHeader>(),
                Width = width,
                Height = -height, // top-down DIB
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            },
        };

        var screenDc = GetDC(0);
        if (screenDc == 0) return 0;
        nint hBitmap;
        nint bits;
        try
        {
            hBitmap = CreateDIBSection(screenDc, ref bmi, DibRgbColors, out bits, 0, 0);
        }
        finally
        {
            _ = ReleaseDC(0, screenDc);
        }

        if (hBitmap == 0 || bits == 0) return 0;

        nint gpBitmap = 0;
        nint graphics = 0;
        try
        {
            if (GdipCreateBitmapFromScan0(width, height, width * 4, PixelFormat32bppPArgb, bits, out gpBitmap) != 0)
                return hBitmap;
            if (GdipGetImageGraphicsContext(gpBitmap, out graphics) != 0)
                return hBitmap;

            _ = GdipGraphicsClear(graphics, 0x00000000);
            _ = GdipSetSmoothingMode(graphics, SmoothingModeAntiAlias);
            _ = GdipSetTextRenderingHint(graphics, TextRenderingHintAntiAliasGridFit);

            var topHeight = (int)Math.Round(height * 0.57);
            var barHeight = height - topHeight;
            var s = height / 120.0f;

            // Dark top panel and solid NVIDIA green bottom strip.
            FillRect(graphics, TopBackgroundArgb, 0, 0, width, topHeight);
            FillRect(graphics, BottomBarArgb, 0, topHeight, width, barHeight);
            DrawBorder(graphics, TopBorderArgb, 0, 0, width - 1, topHeight);

            var hasFps = data.Fps is { } fpsVal && fpsVal > 0;
            var fpsText = hasFps ? Math.Round(data.Fps!.Value).ToString("0", CultureInfo.CurrentCulture) : "--";
            var fpsColor = hasFps ? NvidiaGreenArgb : IdleFpsArgb;
            var labelColor = hasFps ? NvidiaGreenArgb : IdleLabelArgb;

            // Hero FPS number and "FPS" caption.
            DrawCenteredText(graphics, fpsText, "Segoe UI", 34f * s, FontStyleBold, fpsColor,
                0, 4f * s, width, 42f * s);
            DrawCenteredText(graphics, "FPS", "Segoe UI", 12.5f * s, FontStyleBold, labelColor,
                0, 46f * s, width, 18f * s);

            // Bottom green strip: larger, high-contrast 2-line GPU + CPU telemetry.
            var culture = CultureInfo.CurrentCulture;
            var tempText = data.TemperatureC is { } t ? string.Format(culture, "{0} °C", t) : "-- °C";
            var wattsText = data.PowerW is { } w ? string.Format(culture, "{0:0} W", w) : "-- W";
            var cpuText = data.CpuPercent is { } cpu ? string.Format(culture, "CPU {0}%", cpu) : "CPU --%";
            var clockText = data.ClockMhz is { } c ? string.Format(culture, "{0} MHz", c) : "-- MHz";
            var voltText = data.VoltageMv is { } v ? string.Format(culture, "{0} mV", v) : "-- mV";

            var line1 = $"{tempText} · {wattsText} · {cpuText}";
            var line2 = $"{clockText} · {voltText}";

            var padY = 2f * s;
            var lineH = (barHeight - padY * 2f) / 2.0f;
            DrawCenteredText(graphics, line1, "Segoe UI", 13.5f * s, FontStyleBold, BottomTextArgb,
                2f * s, topHeight + padY, width - 4f * s, lineH);
            DrawCenteredText(graphics, line2, "Segoe UI", 13.5f * s, FontStyleBold, BottomTextArgb,
                2f * s, topHeight + padY + lineH, width - 4f * s, lineH);
        }
        finally
        {
            if (graphics != 0) _ = GdipDeleteGraphics(graphics);
            if (gpBitmap != 0) _ = GdipDisposeImage(gpBitmap);
        }

        return hBitmap;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (gdiplusToken != 0)
        {
            GdiplusShutdown(gdiplusToken);
            gdiplusToken = 0;
        }
    }

    private static void FillRect(nint graphics, uint argb, int x, int y, int w, int h)
    {
        if (GdipCreateSolidFill(argb, out var brush) != 0) return;
        try
        {
            _ = GdipFillRectangleI(graphics, brush, x, y, w, h);
        }
        finally
        {
            _ = GdipDeleteBrush(brush);
        }
    }

    private static void DrawBorder(nint graphics, uint argb, int x, int y, int w, int h)
    {
        if (GdipCreatePen1(argb, 1f, UnitPixel, out var pen) != 0) return;
        try
        {
            _ = GdipDrawRectangleI(graphics, pen, x, y, w, h);
        }
        finally
        {
            _ = GdipDeletePen(pen);
        }
    }

    private static void DrawCenteredText(
        nint graphics, string text, string familyName, float emSize, int style, uint argb,
        float x, float y, float w, float h)
    {
        if (GdipCreateFontFamilyFromName(familyName, 0, out var family) != 0) return;
        nint font = 0, format = 0, brush = 0;
        try
        {
            if (GdipCreateFont(family, emSize, style, UnitPixel, out font) != 0) return;
            if (GdipCreateStringFormat(0, 0, out format) != 0) return;
            _ = GdipSetStringFormatAlign(format, StringAlignmentCenter);
            _ = GdipSetStringFormatLineAlign(format, StringAlignmentCenter);
            if (GdipCreateSolidFill(argb, out brush) != 0) return;

            var rect = new RectF { X = x, Y = y, Width = w, Height = h };
            _ = GdipDrawString(graphics, text, text.Length, font, ref rect, format, brush);
        }
        finally
        {
            if (brush != 0) _ = GdipDeleteBrush(brush);
            if (format != 0) _ = GdipDeleteStringFormat(format);
            if (font != 0) _ = GdipDeleteFont(font);
            _ = GdipDeleteFontFamily(family);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        [MarshalAs(UnmanagedType.Bool)]
        public bool SuppressBackgroundThread;
        [MarshalAs(UnmanagedType.Bool)]
        public bool SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void GdiplusShutdown(nint token);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDisposeImage(nint image);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDeleteGraphics(nint graphics);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipGraphicsClear(nint graphics, uint color);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipSetSmoothingMode(nint graphics, int smoothingMode);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipSetTextRenderingHint(nint graphics, int mode);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipCreateSolidFill(uint color, out nint brush);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDeleteBrush(nint brush);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipFillRectangleI(nint graphics, nint brush, int x, int y, int width, int height);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDeletePen(nint pen);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDrawRectangleI(nint graphics, nint pen, int x, int y, int width, int height);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipCreateFontFamilyFromName(string name, nint fontCollection, out nint fontFamily);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDeleteFontFamily(nint fontFamily);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipCreateFont(nint fontFamily, float emSize, int style, int unit, out nint font);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDeleteFont(nint font);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipCreateStringFormat(int formatAttributes, int language, out nint format);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDeleteStringFormat(nint format);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipSetStringFormatAlign(nint format, int align);

    [DllImport("gdiplus.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipSetStringFormatLineAlign(nint format, int align);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GdipDrawString(
        nint graphics, string str, int length, nint font, ref RectF layoutRect, nint stringFormat, nint brush);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateDIBSection(
        nint hdc, ref BitmapInfo pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
}
