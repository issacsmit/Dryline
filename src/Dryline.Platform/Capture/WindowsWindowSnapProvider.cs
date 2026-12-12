using System.Runtime.InteropServices;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Capture;

public sealed class WindowsWindowSnapProvider : IWindowSnapProvider
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "Windows.UI.Input.InputSite.WindowClass",
        "Xaml_WindowedPopupClass",
        "ApplicationManager_ImmersiveShellWindow",
        "ApplicationFrameInputSinkWindow",
        "DummyDWMListenerWindow",
        "ForegroundStaging",
        "Shell_InputSwitchTopLevelWindow",
        "EdgeUiInputTopWndClass"
    };

    private static readonly HashSet<string> ExcludedSelfTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dryline",
        "Dryline Effects",
        "Dryline Capture",
        "DrylineRegionCapture"
    };

    private readonly uint _currentPid = (uint)Environment.ProcessId;

    public IReadOnlyList<WindowSnapTarget> GetVisibleWindows()
    {
        var results = new List<WindowSnapTarget>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            var isCurrentProcess = pid == _currentPid;

            if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
                cloaked != 0)
            {
                return true;
            }

            var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
            if ((style & NativeMethods.WS_DISABLED) != 0)
            {
                return true;
            }

            var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE)) != 0)
            {
                return true;
            }

            var classBuf = new char[128];
            var classLen = NativeMethods.GetClassNameW(hwnd, classBuf, classBuf.Length);
            var className = classLen > 0 ? new string(classBuf, 0, classLen) : string.Empty;
            if (ExcludedClasses.Contains(className))
            {
                return true;
            }

            NativeMethods.RECT rect;
            var hr = NativeMethods.DwmGetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out rect,
                Marshal.SizeOf<NativeMethods.RECT>());

            if (hr != 0 && !NativeMethods.GetWindowRect(hwnd, out rect))
            {
                return true;
            }

            if (rect.Width < 40 || rect.Height < 40)
            {
                return true;
            }

            var titleBuf = new char[128];
            var titleLen = NativeMethods.GetWindowTextW(hwnd, titleBuf, titleBuf.Length);
            var title = titleLen > 0 ? new string(titleBuf, 0, titleLen) : className;

            if (isCurrentProcess && (titleLen == 0 || ExcludedSelfTitles.Contains(title)))
            {
                return true;
            }

            results.Add(new WindowSnapTarget(
                hwnd,
                title,
                new PixelRect(rect.Left, rect.Top, rect.Width, rect.Height)));

            return true;
        }, nint.Zero);

        return results;
    }
}
