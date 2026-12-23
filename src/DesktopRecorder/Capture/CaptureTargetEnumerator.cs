using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DesktopRecorder.Models;
using DesktopRecorder.Native;

namespace DesktopRecorder.Capture;

public static class CaptureTargetEnumerator
{
    public const uint MONITORINFOF_PRIMARY = 0x00000001;

    public static IReadOnlyList<MonitorTarget> GetMonitors()
    {
        var rawMonitors = new List<(string Device, PixelRect Bounds, bool IsPrimary)>();

        Win32Interop.EnumDisplayMonitors(
            nint.Zero,
            nint.Zero,
            (nint hMonitor, nint _, ref Win32Interop.RECT lprcMonitor, nint _) =>
            {
                var info = new Win32Interop.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<Win32Interop.MONITORINFOEX>()
                };

                if (Win32Interop.GetMonitorInfo(hMonitor, ref info))
                {
                    bool isPrimary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
                    rawMonitors.Add((info.szDevice, info.rcMonitor.ToPixelRect(), isPrimary));
                }
                else
                {
                    rawMonitors.Add(($"DISPLAY{rawMonitors.Count + 1}", lprcMonitor.ToPixelRect(), rawMonitors.Count == 0));
                }

                return true;
            },
            nint.Zero);

        // Order primary monitor first, then left-to-right
        var ordered = rawMonitors
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .ToList();

        var results = new List<MonitorTarget>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            results.Add(new MonitorTarget(
                item.Device,
                $"Display {i + 1}",
                item.Bounds,
                item.IsPrimary));
        }

        return results;
    }

    public static PixelRect GetVirtualScreenBounds()
    {
        int x = Win32Interop.GetSystemMetrics(Win32Interop.SM_XVIRTUALSCREEN);
        int y = Win32Interop.GetSystemMetrics(Win32Interop.SM_YVIRTUALSCREEN);
        int w = Win32Interop.GetSystemMetrics(Win32Interop.SM_CXVIRTUALSCREEN);
        int h = Win32Interop.GetSystemMetrics(Win32Interop.SM_CYVIRTUALSCREEN);

        if (w <= 0 || h <= 0)
        {
            var monitors = GetMonitors();
            if (monitors.Count > 0)
            {
                return monitors[0].Bounds;
            }
            return new PixelRect(0, 0, 1920, 1080);
        }

        return new PixelRect(x, y, w, h);
    }

    public static IReadOnlyList<WindowTarget> GetCapturableWindows(bool excludeCurrentProcess = true)
    {
        var windows = new List<WindowTarget>();
        nint shellWindow = Win32Interop.GetShellWindow();
        int currentPid = Environment.ProcessId;

        Win32Interop.EnumWindows((hWnd, _) =>
        {
            if (hWnd == shellWindow || !Win32Interop.IsWindowVisible(hWnd) || Win32Interop.IsIconic(hWnd))
            {
                return true;
            }

            // Skip DWM-cloaked background UWP windows
            if (Win32Interop.DwmGetWindowAttribute(
                    hWnd,
                    Win32Interop.DWMWA_CLOAKED,
                    out int cloaked,
                    sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            int titleLen = Win32Interop.GetWindowTextLength(hWnd);
            if (titleLen <= 0)
            {
                return true;
            }

            Win32Interop.GetWindowThreadProcessId(hWnd, out uint pid);
            if (excludeCurrentProcess && pid == (uint)currentPid)
            {
                return true;
            }

            var sb = new StringBuilder(titleLen + 1);
            Win32Interop.GetWindowText(hWnd, sb, sb.Capacity);
            string title = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            PixelRect bounds = GetWindowBounds(hWnd);
            if (bounds.Width < 64 || bounds.Height < 64)
            {
                return true;
            }

            string procName = string.Empty;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                // Ignore inaccessible system processes
            }

            windows.Add(new WindowTarget(hWnd, title, procName, bounds));
            return true;
        }, nint.Zero);

        return windows;
    }

    public static PixelRect GetWindowBounds(nint hWnd)
    {
        if (Win32Interop.DwmGetWindowAttribute(
                hWnd,
                Win32Interop.DWMWA_EXTENDED_FRAME_BOUNDS,
                out Win32Interop.RECT dwmRect,
                Marshal.SizeOf<Win32Interop.RECT>()) == 0
            && dwmRect.Width > 0
            && dwmRect.Height > 0)
        {
            return dwmRect.ToPixelRect();
        }

        if (Win32Interop.GetWindowRect(hWnd, out Win32Interop.RECT winRect))
        {
            return winRect.ToPixelRect();
        }

        return default;
    }
}
