using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Tray;

public sealed class Win32TrayIcon : IDisposable
{
    private const uint TrayIconId = 1;
    private static readonly nint IdiApplication = new(32512);
    private static readonly int TaskbarCreated = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

    internal delegate bool NotifyIcon(uint message, ref NativeMethods.NOTIFYICONDATA data);
    private readonly NotifyIcon _notify;
    private readonly Func<nint> _createIcon;
    private readonly Action<nint> _destroyIcon;
    private HwndSource? _source;
    private DispatcherTimer? _retryTimer;
    private nint _ownerHwnd;
    private nint _customIconHandle;
    private string _tooltip = "Dryline";
    private bool _added;

    public Win32TrayIcon()
        : this(NativeMethods.Shell_NotifyIconW,
            () => DrylineIconFactory.CreateTrayIconHandle(32), DrylineIconFactory.DestroyIconHandle)
    {
    }

    internal Win32TrayIcon(NotifyIcon notify, Func<nint> createIcon, Action<nint> destroyIcon)
    {
        _notify = notify;
        _createIcon = createIcon;
        _destroyIcon = destroyIcon;
    }

    public void Show(nint ownerHwnd, string tooltip)
    {
        if (_added || ownerHwnd == nint.Zero)
        {
            return;
        }

        if (_ownerHwnd != ownerHwnd)
        {
            _source?.RemoveHook(WndProc);
            _source = HwndSource.FromHwnd(ownerHwnd);
            _source?.AddHook(WndProc);
            _ownerHwnd = ownerHwnd;
        }
        _tooltip = tooltip;
        TryAddIcon();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (TaskbarCreated != 0 && msg == TaskbarCreated)
        {
            // Explorer discarded our registration, but the application still owns its HICON.
            TryAddIcon();
        }
        return nint.Zero;
    }

    private void TryAddIcon()
    {
        if (_customIconHandle == nint.Zero)
        {
            _customIconHandle = _createIcon();
        }

        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _ownerHwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WM_TRAYICON,
            hIcon = _customIconHandle != nint.Zero
                ? _customIconHandle
                : NativeMethods.LoadIconW(nint.Zero, IdiApplication),
            szTip = TruncateTip(_tooltip)
        };

        // A DPI change can send the same broadcast even if the icon still exists.
        _added = _notify(NativeMethods.NIM_ADD, ref data) ||
            (_added && _notify(NativeMethods.NIM_MODIFY, ref data));
        if (_added)
        {
            _retryTimer?.Stop();
        }
        else if (_source is not null)
        {
            // On a slow shell restart the notification area may not be ready yet.
            _retryTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(5),
                DispatcherPriority.Background, (_, _) => TryAddIcon(), _source.Dispatcher);
            _retryTimer.Start();
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        _tooltip = tooltip;
        if (!_added || _ownerHwnd == nint.Zero)
        {
            return;
        }

        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _ownerHwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_TIP,
            szTip = TruncateTip(tooltip)
        };

        _notify(NativeMethods.NIM_MODIFY, ref data);
    }

    public bool ContainsPoint(int x, int y)
    {
        if (!_added) return false;
        var id = new NativeMethods.NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONIDENTIFIER>(),
            hWnd = _ownerHwnd,
            uID = TrayIconId
        };
        return NativeMethods.Shell_NotifyIconGetRect(ref id, out var rect) == 0 &&
            x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    public void ShowWarning(string text)
    {
        if (!_added || _ownerHwnd == nint.Zero) return;
        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _ownerHwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_INFO,
            szInfoTitle = "Dryline",
            szInfo = text.Length > 255 ? text[..255] : text,
            dwInfoFlags = NativeMethods.NIIF_WARNING | NativeMethods.NIIF_NOSOUND | NativeMethods.NIIF_RESPECT_QUIET_TIME
        };
        _notify(NativeMethods.NIM_MODIFY, ref data);
    }

    public void RefreshThemeIcon()
    {
        if (!_added || _ownerHwnd == nint.Zero)
        {
            return;
        }

        var nextIcon = _createIcon();
        if (nextIcon == nint.Zero)
        {
            return;
        }

        var data = new NativeMethods.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
            hWnd = _ownerHwnd,
            uID = TrayIconId,
            uFlags = NativeMethods.NIF_ICON,
            hIcon = nextIcon,
            szTip = TruncateTip(_tooltip)
        };

        if (!_notify(NativeMethods.NIM_MODIFY, ref data))
        {
            _destroyIcon(nextIcon);
            return;
        }
        if (_customIconHandle != nint.Zero) _destroyIcon(_customIconHandle);
        _customIconHandle = nextIcon;
    }

    private static string TruncateTip(string tip) =>
        tip.Length <= 126 ? tip : tip[..126];

    public void Dispose()
    {
        _retryTimer?.Stop();
        _retryTimer = null;
        _source?.RemoveHook(WndProc);
        _source = null;
        if (_added && _ownerHwnd != nint.Zero)
        {
            var data = new NativeMethods.NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
                hWnd = _ownerHwnd,
                uID = TrayIconId
            };

            _notify(NativeMethods.NIM_DELETE, ref data);
            _added = false;
        }
        _ownerHwnd = nint.Zero;

        if (_customIconHandle != nint.Zero)
        {
            _destroyIcon(_customIconHandle);
            _customIconHandle = nint.Zero;
        }
    }
}
