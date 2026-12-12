using System.Runtime.InteropServices;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Monitors;

public sealed class WindowsMonitorService : IMonitorService
{
    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var results = new List<MonitorInfo>();

        NativeMethods.EnumDisplayMonitors(
            nint.Zero,
            nint.Zero,
            (nint hMonitor, nint _, ref NativeMethods.RECT _, nint _) =>
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
                };

                if (NativeMethods.GetMonitorInfoW(hMonitor, ref info))
                {
                    double scaleX = 1.0;
                    double scaleY = 1.0;
                    if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY) == 0)
                    {
                        scaleX = dpiX / 96.0;
                        scaleY = dpiY / 96.0;
                    }

                    var bounds = new PixelRect(
                        info.rcMonitor.Left,
                        info.rcMonitor.Top,
                        info.rcMonitor.Width,
                        info.rcMonitor.Height);

                    var workArea = new PixelRect(
                        info.rcWork.Left,
                        info.rcWork.Top,
                        info.rcWork.Width,
                        info.rcWork.Height);

                    results.Add(new MonitorInfo(
                        info.szDevice,
                        bounds,
                        workArea,
                        scaleX,
                        scaleY,
                        (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0));
                }

                return true;
            },
            nint.Zero);

        return results;
    }

    public MonitorInfo? GetMonitorContaining(PixelPoint point)
    {
        var monitors = GetMonitors();
        return monitors.FirstOrDefault(m => m.Bounds.Contains(point))
               ?? monitors.FirstOrDefault(m => m.IsPrimary)
               ?? monitors.FirstOrDefault();
    }

    public MonitorInfo? GetPrimaryMonitor()
    {
        var monitors = GetMonitors();
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
    }

    public PixelPoint GetCursorPosition()
    {
        return NativeMethods.GetCursorPos(out var pt)
            ? new PixelPoint(pt.X, pt.Y)
            : new PixelPoint(0, 0);
    }

    public PixelRect GetVirtualScreenBounds()
    {
        var left = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var top = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        var height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        return new PixelRect(left, top, width, height);
    }
}
