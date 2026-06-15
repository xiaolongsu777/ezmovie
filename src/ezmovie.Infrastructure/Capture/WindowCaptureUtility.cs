using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ezmovie.Core.Models;

namespace ezmovie.Infrastructure.Capture;

internal static class WindowCaptureUtility
{
    private const uint PrintWindowRenderFullContentFlag = 0x00000002;
    private const uint DwmWindowAttributeExtendedFrameBounds = 9;

    public static Bitmap CaptureWindow(CaptureTargetDefinition target) =>
        CaptureWindow(target.WindowHandle, GetWindowCaptureRect(target), preferPrintWindow: false);

    public static Bitmap CaptureWindow(nint hwnd, RectInt32 fallbackRect, bool preferPrintWindow)
    {
        var rect = GetWindowCaptureRect(hwnd, fallbackRect);
        return preferPrintWindow
            ? CapturePreferPrintWindow(hwnd, rect)
            : CapturePreferScreenCopy(hwnd, rect);
    }

    public static RectInt32 GetWindowCaptureRect(CaptureTargetDefinition target) =>
        GetWindowCaptureRect(target.WindowHandle, GetFallbackRect(target));

    public static RectInt32 GetWindowCaptureRect(nint hwnd, RectInt32 fallbackRect)
    {
        if (hwnd != 0 && TryGetExtendedFrameBounds(hwnd, out var frameBounds))
        {
            return frameBounds;
        }

        return fallbackRect;
    }

    public static bool IsWindowCurrentlyUnavailable(nint hwnd) =>
        hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd);

    public static bool IsMostlySolid(Bitmap bitmap)
    {
        var sampleStepX = Math.Max(1, bitmap.Width / 24);
        var sampleStepY = Math.Max(1, bitmap.Height / 24);
        var total = 0;
        var nearWhite = 0;
        var nearBlack = 0;

        for (var y = 0; y < bitmap.Height; y += sampleStepY)
        {
            for (var x = 0; x < bitmap.Width; x += sampleStepX)
            {
                var pixel = bitmap.GetPixel(x, y);
                total++;

                if (pixel.A <= 8)
                {
                    nearWhite++;
                    continue;
                }

                if (pixel.R >= 245 && pixel.G >= 245 && pixel.B >= 245)
                {
                    nearWhite++;
                }
                else if (pixel.R <= 10 && pixel.G <= 10 && pixel.B <= 10)
                {
                    nearBlack++;
                }
            }
        }

        if (total == 0)
        {
            return true;
        }

        return nearWhite >= total * 0.9 || nearBlack >= total * 0.9;
    }

    public static Bitmap CaptureScreenArea(RectInt32 rect)
    {
        var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.X, rect.Y, 0, 0, new Size(rect.Width, rect.Height));
        return bitmap;
    }

    private static Bitmap CapturePreferScreenCopy(nint hwnd, RectInt32 rect)
    {
        using var attemptedBitmap = CaptureScreenArea(rect);
        if (!IsMostlySolid(attemptedBitmap))
        {
            return (Bitmap)attemptedBitmap.Clone();
        }

        using var fallbackBitmap = CapturePrintWindow(hwnd, rect);
        if (IsMostlySolid(fallbackBitmap))
        {
            return (Bitmap)attemptedBitmap.Clone();
        }

        return (Bitmap)fallbackBitmap.Clone();
    }

    private static Bitmap CapturePreferPrintWindow(nint hwnd, RectInt32 rect)
    {
        using var attemptedBitmap = CapturePrintWindow(hwnd, rect);
        if (!IsMostlySolid(attemptedBitmap))
        {
            return (Bitmap)attemptedBitmap.Clone();
        }

        using var fallbackBitmap = CaptureScreenArea(rect);
        if (IsMostlySolid(fallbackBitmap))
        {
            return (Bitmap)attemptedBitmap.Clone();
        }

        return (Bitmap)fallbackBitmap.Clone();
    }

    private static Bitmap CapturePrintWindow(nint hwnd, RectInt32 rect)
    {
        var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        var hdc = graphics.GetHdc();

        try
        {
            _ = PrintWindow(hwnd, hdc, PrintWindowRenderFullContentFlag);
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }

        return bitmap;
    }

    private static RectInt32 GetFallbackRect(CaptureTargetDefinition target)
    {
        if (target.Region is { } region)
        {
            return region;
        }

        if (target.Bounds is { } bounds)
        {
            return bounds;
        }

        return new RectInt32(0, 0, 1280, 720);
    }

    private static bool TryGetExtendedFrameBounds(nint hwnd, out RectInt32 bounds)
    {
        bounds = default;
        if (DwmGetWindowAttribute(hwnd, DwmWindowAttributeExtendedFrameBounds, out RectNative rect, Marshal.SizeOf<RectNative>()) != 0)
        {
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        bounds = new RectInt32(rect.Left, rect.Top, width, height);
        return true;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        nint hwnd,
        uint dwAttribute,
        out RectNative pvAttribute,
        int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
