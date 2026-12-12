using System.Windows;
using System.Windows.Interop;
using Dryline.Core.Models;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Windowing;

public sealed class NonActivatingWindowBehavior
{
    public bool AllowActivation { get; set; }

    public nint Apply(Window window)
    {
        var helper = new WindowInteropHelper(window);
        var hwnd = helper.Handle;
        if (hwnd == nint.Zero)
        {
            hwnd = helper.EnsureHandle();
        }

        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TOPMOST;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (nint)exStyle);

        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
        return hwnd;
    }

    public static nint ApplyClickThroughOverlay(Window window)
    {
        var helper = new WindowInteropHelper(window);
        var hwnd = helper.Handle;
        if (hwnd == nint.Zero)
        {
            hwnd = helper.EnsureHandle();
        }

        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_NOACTIVATE
                   | NativeMethods.WS_EX_TOOLWINDOW
                   | NativeMethods.WS_EX_TOPMOST
                   | NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (nint)exStyle);
        return hwnd;
    }

    public static bool HasNonActivatingStyle(nint hwnd)
    {
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        return (exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0
               && (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
    }

    public void SetAllowActivation(nint hwnd, bool allow)
    {
        AllowActivation = allow;
        if (hwnd == nint.Zero)
        {
            return;
        }

        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        if (allow)
        {
            exStyle &= ~NativeMethods.WS_EX_NOACTIVATE;
        }
        else
        {
            exStyle |= NativeMethods.WS_EX_NOACTIVATE;
        }

        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (nint)exStyle);
        if (allow)
        {
            NativeMethods.SetForegroundWindow(hwnd);
        }
    }

    public static void FocusForPopupMenu(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return;
        }

        NativeMethods.SetForegroundWindow(hwnd);
        // Standard Win32 KB135788 pattern so clicking anywhere outside dismisses popup menus cleanly.
        NativeMethods.PostMessageW(hwnd, 0x0000, nint.Zero, nint.Zero);
    }

    public static bool SetPhysicalBoundsTopmost(nint hwnd, int x, int y, int width, int height, bool showWindow = false)
    {
        if (hwnd == nint.Zero)
        {
            return false;
        }

        var flags = NativeMethods.SWP_NOACTIVATE;
        if (showWindow)
        {
            flags |= NativeMethods.SWP_SHOWWINDOW;
        }

        return NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            x,
            y,
            width,
            height,
            flags);
    }

    public static bool SetPhysicalBounds(nint hwnd, int x, int y, int width, int height)
    {
        if (hwnd == nint.Zero)
        {
            return false;
        }

        return NativeMethods.SetWindowPos(
            hwnd,
            nint.Zero,
            x,
            y,
            width,
            height,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    public static bool TryGetPhysicalBounds(nint hwnd, out PixelRect rect)
    {
        if (hwnd != nint.Zero && NativeMethods.GetWindowRect(hwnd, out var raw))
        {
            rect = new PixelRect(raw.Left, raw.Top, raw.Width, raw.Height);
            return true;
        }

        rect = default;
        return false;
    }

    public static bool TryGetCursorPosition(out PixelPoint point)
    {
        if (NativeMethods.GetCursorPos(out var raw))
        {
            point = new PixelPoint(raw.X, raw.Y);
            return true;
        }

        point = default;
        return false;
    }

    public static bool SetPhysicalBoundsTopmostAndActivate(nint hwnd, int x, int y, int width, int height)
    {
        if (hwnd == nint.Zero)
        {
            return false;
        }

        var ok = NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            x,
            y,
            width,
            height,
            NativeMethods.SWP_SHOWWINDOW);

        NativeMethods.SetForegroundWindow(hwnd);
        return ok;
    }

    public static void ApplyFluentRoundedFrame(Window window, bool isDark)
    {
        var helper = new WindowInteropHelper(window);
        var hwnd = helper.Handle;
        if (hwnd == nint.Zero)
        {
            return;
        }

        var cornerPref = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref cornerPref,
            sizeof(int));

        var darkVal = isDark ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE,
            ref darkVal,
            sizeof(int));

        // Subtle crisp DWM border hairline matching light/dark cool slate surface (Win32 COLORREF = 0x00BBGGRR)
        var borderColor = isDark
            ? ToColorRef(0x3A, 0x40, 0x4E)
            : ToColorRef(0xD4, 0xDB, 0xE6);
        NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_BORDER_COLOR,
            ref borderColor,
            sizeof(int));
    }

    private static int ToColorRef(byte r, byte g, byte b) => (b << 16) | (g << 8) | r;

    public static void SuppressSysKeyMenu(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero)
        {
            return;
        }

        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(static (nint _, int msg, nint wParam, nint _, ref bool handled) =>
        {
            if (msg == NativeMethods.WM_SYSCOMMAND && ((wParam.ToInt64() & 0xFFF0) == NativeMethods.SC_KEYMENU))
            {
                handled = true;
            }
            return nint.Zero;
        });
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE && !AllowActivation)
        {
            handled = true;
            return (nint)NativeMethods.MA_NOACTIVATE;
        }

        return nint.Zero;
    }
}
