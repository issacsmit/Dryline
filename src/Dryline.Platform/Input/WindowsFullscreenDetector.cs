using System.Diagnostics;
using System.Runtime.InteropServices;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Input;

public sealed record FullscreenDiagnostic(
    bool IsFullscreen,
    string QueryNotificationState,
    string ForegroundClassName,
    PixelRect ForegroundRect,
    PixelRect MonitorBounds,
    string Reason);

public sealed class WindowsFullscreenDetector : IFullscreenDetector
{
    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow"
    };

    private readonly IMonitorService _monitorService;
    private readonly uint _currentPid = (uint)Environment.ProcessId;

    public WindowsFullscreenDetector(IMonitorService monitorService)
    {
        _monitorService = monitorService;
    }

    public bool IsFullscreenActive(MonitorInfo? monitor = null) =>
        Inspect(monitor).IsFullscreen;

    public FullscreenDiagnostic Inspect(MonitorInfo? monitor = null)
    {
        var qunsLabel = "Unknown";
        if (NativeMethods.SHQueryUserNotificationState(out var state) == 0)
        {
            qunsLabel = state.ToString();
            if (state is NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
            {
                return new FullscreenDiagnostic(true, qunsLabel, string.Empty, default, monitor?.Bounds ?? default, $"SHQueryUserNotificationState={qunsLabel}");
            }
        }

        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == nint.Zero)
        {
            return new FullscreenDiagnostic(false, qunsLabel, string.Empty, default, monitor?.Bounds ?? default, "NoForegroundWindow");
        }

        NativeMethods.GetWindowThreadProcessId(foreground, out var pid);
        if (pid == _currentPid)
        {
            return new FullscreenDiagnostic(false, qunsLabel, "Self", default, monitor?.Bounds ?? default, "SelfWindow");
        }

        var classBuf = new char[256];
        var len = NativeMethods.GetClassNameW(foreground, classBuf, classBuf.Length);
        var className = len > 0 ? new string(classBuf, 0, len) : string.Empty;
        if (ShellWindowClasses.Contains(className))
        {
            return new FullscreenDiagnostic(false, qunsLabel, className, default, monitor?.Bounds ?? default, "ShellWindow");
        }

        NativeMethods.RECT rect;
        var dwmHr = NativeMethods.DwmGetWindowAttribute(
            foreground,
            NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
            out rect,
            Marshal.SizeOf<NativeMethods.RECT>());

        if (dwmHr != 0 && !NativeMethods.GetWindowRect(foreground, out rect))
        {
            return new FullscreenDiagnostic(false, qunsLabel, className, default, monitor?.Bounds ?? default, "RectUnavailable");
        }

        var fgRect = new PixelRect(rect.Left, rect.Top, rect.Width, rect.Height);
        var targetMonitor = monitor ?? _monitorService.GetMonitorContaining(
            new PixelPoint((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2));
        if (targetMonitor is null)
        {
            return new FullscreenDiagnostic(false, qunsLabel, className, fgRect, default, "NoMonitor");
        }

        var mb = targetMonitor.Bounds;
        var coversEntireMonitor = rect.Left <= mb.Left
                                  && rect.Top <= mb.Top
                                  && rect.Right >= mb.Right
                                  && rect.Bottom >= mb.Bottom;

        return new FullscreenDiagnostic(
            coversEntireMonitor,
            qunsLabel,
            className,
            fgRect,
            mb,
            coversEntireMonitor ? "ForegroundCoversMonitorBounds" : "NotFullscreen");
    }
}
