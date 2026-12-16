using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace XNvoid.Core;

internal sealed record MonitorDescriptor(int Index, string Name, NativeMethods.RECT Bounds, bool IsPrimary)
{
    public string Label => $"{(IsPrimary ? "主显示器" : $"显示器 {Index + 1}")}  ({Bounds.Width} × {Bounds.Height})";
    public override string ToString() => Label;
}

/// <summary>
/// Captures the live DWM post-exclusion desktop frame (what OBS / Zoom / Teams / Snipping Tool sees)
/// without triggering Windows 11's yellow WGC capture border.
///
/// Critical GDI->WPF detail:
/// Win32 GDI BitBlt/StretchBlt on a 32-bpp bitmap writes RGB channels while leaving the 4th byte (Alpha) as 0x00.
/// Using CreateBitmapSourceFromHBitmap causes WPF to interpret the HBITMAP as Bgra32 (Alpha=0 -> 100% transparent!).
/// Here we copy a 32-bpp top-down DIBSection directly into PixelFormats.Bgr32 (which treats all pixels as 100% opaque),
/// guaranteeing vivid, full-color live frames on every GPU and DPI configuration.
/// </summary>
internal static class ScreenMirrorService
{
    private const int HALFTONE = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);

    public static MonitorDescriptor[] GetMonitors()
    {
        var list = new List<MonitorDescriptor>();
        int idx = 0;
        NativeMethods.EnumDisplayMonitors(0, 0, (nint hMon, nint _, ref NativeMethods.RECT _, nint _) =>
        {
            var mi = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
            if (NativeMethods.GetMonitorInfo(hMon, ref mi) && mi.rcMonitor.Width > 0 && mi.rcMonitor.Height > 0)
            {
                bool primary = (mi.dwFlags & 1) != 0;
                list.Add(new MonitorDescriptor(idx++, mi.szDevice, mi.rcMonitor, primary));
            }
            return true;
        }, 0);
        return list.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Index).ToArray();
    }

    public static BitmapSource? CapturePreview(NativeMethods.RECT monBounds, int maxPreviewWidth = 840)
    {
        int srcW = monBounds.Width;
        int srcH = monBounds.Height;
        if (srcW <= 0 || srcH <= 0) return null;

        double scale = srcW > maxPreviewWidth ? (double)maxPreviewWidth / srcW : 1.0;
        int dstW = Math.Max(64, (int)Math.Round(srcW * scale));
        int dstH = Math.Max(36, (int)Math.Round(srcH * scale));

        nint screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0) return null;

        nint srcMemDc = NativeMethods.CreateCompatibleDC(screenDc);
        nint srcBmp = NativeMethods.CreateCompatibleBitmap(screenDc, srcW, srcH);
        nint oldSrc = NativeMethods.SelectObject(srcMemDc, srcBmp);

        nint dstMemDc = NativeMethods.CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = dstW;
        bmi.bmiHeader.biHeight = -dstH; // Top-down DIB for direct scanline copy
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;

        nint dstDib = CreateDIBSection(screenDc, ref bmi, 0, out nint dibBits, 0, 0);
        nint oldDst = dstDib != 0 ? NativeMethods.SelectObject(dstMemDc, dstDib) : 0;

        try
        {
            if (dstDib == 0 || dibBits == 0) return null;

            // Step 1: Capture post-exclusion DWM desktop surface (CAPTUREBLT works on BitBlt)
            if (!NativeMethods.BitBlt(
                    srcMemDc, 0, 0, srcW, srcH,
                    screenDc, monBounds.Left, monBounds.Top,
                    NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT))
            {
                return null;
            }

            // Step 2: High-quality HALFTONE scale into our 32-bpp top-down DIBSection
            if (dstW == srcW && dstH == srcH)
            {
                if (!NativeMethods.BitBlt(dstMemDc, 0, 0, dstW, dstH, srcMemDc, 0, 0, NativeMethods.SRCCOPY))
                    return null;
            }
            else
            {
                NativeMethods.SetStretchBltMode(dstMemDc, HALFTONE);
                SetBrushOrgEx(dstMemDc, 0, 0, 0);
                if (!NativeMethods.StretchBlt(dstMemDc, 0, 0, dstW, dstH, srcMemDc, 0, 0, srcW, srcH, NativeMethods.SRCCOPY))
                    return null;
            }

            // Step 3: Materialize as PixelFormats.Bgr32 (opaque 24-bit color in 32-bit stride, ignoring GDI's 0x00 alpha byte!)
            int stride = dstW * 4;
            int bufferSize = stride * dstH;
            var wb = new WriteableBitmap(dstW, dstH, 96, 96, PixelFormats.Bgr32, null);
            wb.WritePixels(new Int32Rect(0, 0, dstW, dstH), dibBits, bufferSize, stride);
            wb.Freeze();
            return wb;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldDst != 0) NativeMethods.SelectObject(dstMemDc, oldDst);
            if (dstDib != 0) NativeMethods.DeleteObject(dstDib);
            if (dstMemDc != 0) NativeMethods.DeleteDC(dstMemDc);

            NativeMethods.SelectObject(srcMemDc, oldSrc);
            if (srcBmp != 0) NativeMethods.DeleteObject(srcBmp);
            if (srcMemDc != 0) NativeMethods.DeleteDC(srcMemDc);
            NativeMethods.ReleaseDC(0, screenDc);
        }
    }
}
