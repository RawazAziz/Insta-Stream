using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace InstaStream.UI.Services;

public sealed record DisplayMonitorInfo(
    int Index,
    string DeviceName,
    bool IsPrimary,
    int Left,
    int Top,
    int Width,
    int Height)
{
    public string DisplayLabel => IsPrimary
        ? $"Display {Index + 1} (Primary) - {Width}x{Height}"
        : $"Display {Index + 1} ({DeviceName.TrimStart('\\', '.')}) - {Width}x{Height}";
}

/// <summary>
/// Enumerates connected Windows monitors and positions WPF fullscreen playout windows at exact physical pixel coordinates.
/// </summary>
public static class DisplayMonitorService
{
    private const uint MonitorInfoFPrimary = 0x00000001;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTop = IntPtr.Zero;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    public static IReadOnlyList<DisplayMonitorInfo> GetMonitors()
    {
        var list = new List<DisplayMonitorInfo>();
        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfoW(hMon, ref info))
                {
                    int w = Math.Max(1, info.rcMonitor.Right - info.rcMonitor.Left);
                    int h = Math.Max(1, info.rcMonitor.Bottom - info.rcMonitor.Top);
                    list.Add(new DisplayMonitorInfo(
                        list.Count,
                        info.szDevice ?? $"DISPLAY{list.Count + 1}",
                        (info.dwFlags & MonitorInfoFPrimary) != 0,
                        info.rcMonitor.Left,
                        info.rcMonitor.Top,
                        w,
                        h));
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        if (list.Count == 0)
        {
            list.Add(new DisplayMonitorInfo(0, "DISPLAY1", true, 0, 0,
                (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight));
        }
        return list;
    }

    public static void PlaceWindowFullscreenOnMonitor(Window window, int monitorIndex)
    {
        var monitors = GetMonitors();
        var target = monitorIndex >= 0 && monitorIndex < monitors.Count
            ? monitors[monitorIndex]
            : (monitors.Count > 1 ? monitors[1] : monitors[0]);

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.WindowState = WindowState.Normal;
        window.Show();

        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        SetWindowPos(hwnd, HwndTop, target.Left, target.Top, target.Width, target.Height, SwpShowWindow);
        window.WindowState = WindowState.Maximized;
    }
}
