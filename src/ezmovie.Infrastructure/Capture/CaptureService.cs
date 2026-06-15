using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;

namespace ezmovie.Infrastructure.Capture;

public sealed class CaptureService : ICaptureService
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);
    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RectNative rect, nint dwData);
    private static readonly List<CaptureTargetDefinition> MonitorEnumerationBuffer = [];

    public Task<IReadOnlyList<CaptureTargetDefinition>> GetAvailableDisplaysAsync(CancellationToken cancellationToken = default)
    {
        lock (MonitorEnumerationBuffer)
        {
            MonitorEnumerationBuffer.Clear();
            EnumDisplayMonitors(nint.Zero, nint.Zero, EnumerateMonitor, nint.Zero);
        }

        var displays = MonitorEnumerationBuffer.ToList();

        if (displays.Count == 0)
        {
            displays.Add(new CaptureTargetDefinition(
                CaptureTargetKind.Display,
                "Primary display",
                DisplayId: "DISPLAY1",
                Bounds: new RectInt32(0, 0, 1920, 1080)));
        }

        return Task.FromResult<IReadOnlyList<CaptureTargetDefinition>>(displays);
    }

    public Task<IReadOnlyList<CaptureTargetDefinition>> GetAvailableWindowsAsync(CancellationToken cancellationToken = default)
    {
        var windows = new List<CaptureTargetDefinition>();

        EnumWindows((hWnd, _) =>
        {
            var titleLength = GetWindowTextLength(hWnd);
            if (titleLength <= 0)
            {
                return true;
            }

            var titleBuilder = new StringBuilder(titleLength + 1);
            _ = GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);
            var title = titleBuilder.ToString().Trim();
            if (!IsCapturableWindow(hWnd, title))
            {
                return true;
            }

            if (!GetWindowRect(hWnd, out var rect))
            {
                return true;
            }

            var bounds = ToRect(rect);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return true;
            }

            windows.Add(new CaptureTargetDefinition(
                CaptureTargetKind.Window,
                title,
                WindowHandle: hWnd,
                Bounds: bounds));

            return windows.Count < 15;
        }, nint.Zero);

        if (windows.Count == 0)
        {
            windows.Add(new CaptureTargetDefinition(
                CaptureTargetKind.Window,
                "Foreground window",
                WindowHandle: GetForegroundWindow()));
        }

        return Task.FromResult<IReadOnlyList<CaptureTargetDefinition>>(windows);
    }

    public Task<CaptureTargetDefinition?> GetInteractiveRegionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var overlay = new RegionSelectionOverlayForm();
        var result = overlay.ShowDialog();
        if (result != DialogResult.OK || !overlay.SelectionConfirmed)
        {
            return Task.FromResult<CaptureTargetDefinition?>(null);
        }

        var region = overlay.SelectedRegion;
        CaptureTargetDefinition target = new(
            CaptureTargetKind.Region,
            "Region selection",
            Region: region,
            Bounds: region);

        return Task.FromResult<CaptureTargetDefinition?>(target);
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(
        nint hdc,
        nint lprcClip,
        MonitorEnumProc lpfnEnum,
        nint dwData);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hWnd, out RectNative lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        nint hwnd,
        uint dwAttribute,
        out int pvAttribute,
        int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MonitorInfoEx lpmi);

    private static RectInt32 ToRect(RectNative rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

    private static bool IsCloaked(nint hWnd)
    {
        return DwmGetWindowAttribute(hWnd, DwmWindowAttributeCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    private static bool IsCapturableWindow(nint hWnd, string title)
    {
        if (hWnd == nint.Zero || hWnd == GetShellWindow())
        {
            return false;
        }

        if (!IsWindowVisible(hWnd) || IsIconic(hWnd) || IsCloaked(hWnd))
        {
            return false;
        }

        var className = GetWindowClassName(hWnd);
        if (ExcludedWindowClasses.Contains(className))
        {
            return false;
        }

        var exStyle = GetWindowLongPtr(hWnd, GwlExStyle).ToInt64();
        var isToolWindow = (exStyle & WsExToolWindow) != 0;
        if (isToolWindow)
        {
            return false;
        }

        if (ExcludedWindowTitles.Contains(title))
        {
            return false;
        }

        return true;
    }

    private static string GetWindowClassName(nint hWnd)
    {
        var builder = new StringBuilder(256);
        return GetClassName(hWnd, builder, builder.Capacity) > 0
            ? builder.ToString()
            : string.Empty;
    }

    private static bool EnumerateMonitor(nint hMonitor, nint hdcMonitor, ref RectNative rect, nint dwData)
    {
        var info = MonitorInfoEx.Create();
        if (!GetMonitorInfo(hMonitor, ref info))
        {
            return true;
        }

        var bounds = ToRect(info.MonitorRect);
        var name = info.DeviceNameAsString;
        MonitorEnumerationBuffer.Add(new CaptureTargetDefinition(
            CaptureTargetKind.Display,
            string.IsNullOrWhiteSpace(name) ? "Display" : name,
            DisplayId: name,
            Bounds: bounds));

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public RectNative MonitorRect;
        public RectNative WorkRect;
        public int Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        public static MonitorInfoEx Create() => new()
        {
            Size = Marshal.SizeOf<MonitorInfoEx>(),
            DeviceName = string.Empty
        };

        public string DeviceNameAsString => DeviceName ?? string.Empty;
    }

    private const uint DwmWindowAttributeCloaked = 14;
    private static readonly HashSet<string> ExcludedWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "DV2ControlHost"
    };

    private static readonly HashSet<string> ExcludedWindowTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Program Manager",
        "NVIDIA GeForce Overlay"
    };
}
