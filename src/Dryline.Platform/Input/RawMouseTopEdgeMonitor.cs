using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Core.Triggers;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Input;

public sealed record RevealRequestedEventArgs(MonitorInfo Monitor, string Reason);

public sealed class RawMouseTopEdgeMonitor : IDisposable
{
    private const int HotKeyToggleLine = 0xD001;
    private const int HotKeyQuickCapture = 0xD002;
    private const int HotKeySearch = 0xD003;
    private const int PowerSuspend = 0x04;
    private const int PowerResumeCritical = 0x06;
    private const int PowerResumeSuspend = 0x07;
    private const int PowerResumeAutomatic = 0x12;

    internal sealed record InputApi(
        Func<nint, bool> SetMouseTarget,
        Func<nint, int, uint, uint, bool> RegisterHotKey,
        Func<nint, int, bool> UnregisterHotKey,
        Func<bool> AnyButtonDown);

    private readonly IMonitorService _monitorService;
    private readonly IFullscreenDetector _fullscreenDetector;
    private readonly IAppLogger _logger;
    private readonly InputApi _input;
    private readonly TopEdgeTriggerEngine _engine;
    private TopEdgeTriggerConfig _requestedConfig;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _dwellTimer;

    private HwndSource? _messageWindow;
    private IReadOnlyList<MonitorInfo> _cachedMonitors = Array.Empty<MonitorInfo>();
    private TimeSpan _lastMonitorRefresh = TimeSpan.MinValue;
    private HotKeyBinding _toggleBinding = HotKeyBinding.DefaultToggleLine;
    private HotKeyBinding _captureBinding = HotKeyBinding.DefaultCapture;
    private HotKeyBinding _searchBinding = HotKeyBinding.DefaultSearch;
    private bool _rawInputRegistered;
    private bool _fallbackButtonDown;
    private TimeSpan _nextRawInputRetry;
    private bool _suspended;
    private bool _disposed;

    public RawMouseTopEdgeMonitor(
        IMonitorService monitorService,
        IFullscreenDetector fullscreenDetector,
        IAppLogger logger,
        TopEdgeTriggerConfig? config = null)
        : this(monitorService, fullscreenDetector, logger, config,
            new InputApi(SetMouseTarget, NativeMethods.RegisterHotKey, NativeMethods.UnregisterHotKey, IsAnyMouseButtonDown))
    {
    }

    internal RawMouseTopEdgeMonitor(
        IMonitorService monitorService,
        IFullscreenDetector fullscreenDetector,
        IAppLogger logger,
        TopEdgeTriggerConfig? config,
        InputApi input)
    {
        _monitorService = monitorService;
        _fullscreenDetector = fullscreenDetector;
        _logger = logger;
        _input = input;
        _requestedConfig = config ?? new TopEdgeTriggerConfig();
        _engine = new TopEdgeTriggerEngine(_requestedConfig);

        _dwellTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _dwellTimer.Tick += OnDwellTimerTick;
    }

    public event EventHandler<RevealRequestedEventArgs>? RevealRequested;
    public event EventHandler? ToggleHotKeyPressed;
    public event EventHandler? QuickCaptureHotKeyPressed;
    public event EventHandler? SearchHotKeyPressed;
    public event EventHandler? TrayLeftClicked;
    public event EventHandler? TrayRightClicked;
    public event Action<PixelPoint, bool>? ExpandedPointer;
    public event EventHandler? SystemThemeChanged;
    public event EventHandler? InputStatusChanged;

    public TopEdgeTriggerConfig Config => _engine.Config;
    public bool IsUsingDwellFallback { get; private set; }
    public Func<bool>? CanRevealPredicate { get; set; }
    public nint MessageWindowHandle => _messageWindow?.Handle ?? nint.Zero;
    public bool ToggleHotKeyRegistered { get; private set; }
    public bool QuickCaptureHotKeyRegistered { get; private set; }
    public bool SearchHotKeyRegistered { get; private set; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_messageWindow is not null)
        {
            return;
        }

        var parameters = new HwndSourceParameters("DrylineMessageWindow")
        {
            // Message-only windows don't receive TaskbarCreated or display/power broadcasts.
            ParentWindow = nint.Zero,
            ExtendedWindowStyle = (int)(NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE),
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);

        RefreshEnvironment();
    }

    private static bool SetMouseTarget(nint hwnd)
    {
        var devices = new[]
        {
            new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x01, // Generic Desktop Controls
                usUsage = 0x02,     // Mouse
                dwFlags = hwnd == nint.Zero ? NativeMethods.RIDEV_REMOVE : NativeMethods.RIDEV_INPUTSINK,
                hwndTarget = hwnd
            }
        };

        return NativeMethods.RegisterRawInputDevices(
            devices,
            (uint)devices.Length,
            (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
    }

    private (bool Fallback, bool Toggle, bool Capture, bool Search) InputStatus =>
        (IsUsingDwellFallback, ToggleHotKeyRegistered, QuickCaptureHotKeyRegistered, SearchHotKeyRegistered);

    private void RefreshEnvironment()
    {
        var previous = InputStatus;
        RefreshMonitorsIfNeeded(force: true);
        if (!_rawInputRegistered)
        {
            _rawInputRegistered = _input.SetMouseTarget(MessageWindowHandle);
            IsUsingDwellFallback = !_rawInputRegistered;
            if (IsUsingDwellFallback)
            {
                _logger.Warn("RawInput", $"Mouse registration failed with error {Marshal.GetLastWin32Error()}. Using short dwell polling.");
                _nextRawInputRetry = _clock.Elapsed + TimeSpan.FromSeconds(30);
            }
            else
            {
                _logger.Info("RawInput", "Registered RIDEV_INPUTSINK mouse listener.");
            }
        }
        ApplyEffectiveConfig();
        RegisterMissingHotKeys();
        if (previous != InputStatus)
        {
            InputStatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public (bool ToggleOk, bool CaptureOk, bool SearchOk) ApplyHotKeys(
        HotKeyBinding toggle,
        HotKeyBinding capture,
        HotKeyBinding search)
    {
        _toggleBinding = toggle;
        _captureBinding = capture;
        _searchBinding = search;

        if (_messageWindow is null)
        {
            return (false, false, false);
        }

        var previous = InputStatus;
        UnregisterAllHotKeys(_messageWindow.Handle);
        RegisterMissingHotKeys();
        if (previous != InputStatus)
        {
            InputStatusChanged?.Invoke(this, EventArgs.Empty);
        }
        return (ToggleHotKeyRegistered, QuickCaptureHotKeyRegistered, SearchHotKeyRegistered);
    }

    private void RegisterMissingHotKeys()
    {
        ToggleHotKeyRegistered = ToggleHotKeyRegistered || TryRegisterHotKey(HotKeyToggleLine, _toggleBinding);
        QuickCaptureHotKeyRegistered = QuickCaptureHotKeyRegistered || TryRegisterHotKey(HotKeyQuickCapture, _captureBinding);
        SearchHotKeyRegistered = SearchHotKeyRegistered || TryRegisterHotKey(HotKeySearch, _searchBinding);
    }

    private bool TryRegisterHotKey(int id, HotKeyBinding binding)
    {
        if (!binding.IsValid)
        {
            return false;
        }

        var registered = _input.RegisterHotKey(MessageWindowHandle, id,
            (uint)binding.Modifiers | NativeMethods.MOD_NOREPEAT, binding.VirtualKey);
        if (!registered)
        {
            var error = Marshal.GetLastWin32Error();
            _logger.Warn("HotKey", $"Could not register {binding.ToDisplayString()} (error {error}).");
        }
        return registered;
    }

    private void UnregisterAllHotKeys(nint hwnd)
    {
        if (ToggleHotKeyRegistered)
        {
            _input.UnregisterHotKey(hwnd, HotKeyToggleLine);
            ToggleHotKeyRegistered = false;
        }
        if (QuickCaptureHotKeyRegistered)
        {
            _input.UnregisterHotKey(hwnd, HotKeyQuickCapture);
            QuickCaptureHotKeyRegistered = false;
        }
        if (SearchHotKeyRegistered)
        {
            _input.UnregisterHotKey(hwnd, HotKeySearch);
            SearchHotKeyRegistered = false;
        }
    }

    public void UpdateConfig(TopEdgeTriggerConfig config)
    {
        _requestedConfig = config;
        ApplyEffectiveConfig();
        _logger.Info("TopEdge", $"Trigger mode updated to {config.Mode} (dwell={config.DwellDelayMs}ms, push={config.EdgePushThresholdUnits}u)");
    }

    private void ApplyEffectiveConfig()
    {
        _engine.UpdateConfig(IsUsingDwellFallback
            ? _requestedConfig with { Mode = TopEdgeTriggerMode.ShortDwell }
            : _requestedConfig);
        UpdateDwellTimer();
    }

    public void NotifyExpanded()
    {
        _engine.NotifyExpanded(_clock.Elapsed);
        _fallbackButtonDown = IsUsingDwellFallback && _input.AnyButtonDown();
        UpdateDwellTimer();
        ExpandedPointer?.Invoke(_monitorService.GetCursorPosition(), false);
    }

    public void NotifyRetracted()
    {
        _engine.NotifyRetracted(_clock.Elapsed);
        UpdateDwellTimer();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case NativeMethods.WM_DISPLAYCHANGE when !_suspended:
            case NativeMethods.WM_POWERBROADCAST when wParam is PowerResumeAutomatic or PowerResumeSuspend or PowerResumeCritical:
                _suspended = false;
                RefreshEnvironment();
                break;
            case NativeMethods.WM_POWERBROADCAST when wParam == PowerSuspend:
                _suspended = true;
                _engine.ResetTracking();
                _dwellTimer.Stop();
                break;
            case NativeMethods.WM_INPUT when !_suspended && _rawInputRegistered:
                ProcessRawInput(lParam);
                break;

            case NativeMethods.WM_HOTKEY when !_suspended:
                var id = wParam;
                if (id == HotKeyToggleLine && ToggleHotKeyRegistered)
                {
                    ToggleHotKeyPressed?.Invoke(this, EventArgs.Empty);
                    handled = true;
                }
                else if (id == HotKeyQuickCapture && QuickCaptureHotKeyRegistered)
                {
                    QuickCaptureHotKeyPressed?.Invoke(this, EventArgs.Empty);
                    handled = true;
                }
                else if (id == HotKeySearch && SearchHotKeyRegistered)
                {
                    SearchHotKeyPressed?.Invoke(this, EventArgs.Empty);
                    handled = true;
                }
                break;

            case NativeMethods.WM_SETTINGCHANGE:
                SystemThemeChanged?.Invoke(this, EventArgs.Empty);
                break;

            case NativeMethods.WM_TRAYICON:
                var mouseMsg = lParam.ToInt32() & 0xFFFF;
                if (mouseMsg is NativeMethods.WM_LBUTTONUP or NativeMethods.WM_LBUTTONDBLCLK)
                {
                    TrayLeftClicked?.Invoke(this, EventArgs.Empty);
                }
                else if (mouseMsg == NativeMethods.WM_RBUTTONUP)
                {
                    TrayRightClicked?.Invoke(this, EventArgs.Empty);
                }
                handled = true;
                break;
        }

        return nint.Zero;
    }

    private void ProcessRawInput(nint lParam)
    {
        var size = (uint)Marshal.SizeOf<NativeMethods.RAWINPUT_MOUSE>();
        var headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
        var copied = NativeMethods.GetRawInputData(
            lParam,
            NativeMethods.RID_INPUT,
            out var data,
            ref size,
            headerSize);

        if (copied == unchecked((uint)-1) || data.header.dwType != NativeMethods.RIM_TYPEMOUSE)
        {
            return;
        }

        ProcessMouse(data.mouse);
    }

    internal void ProcessMouse(NativeMethods.RAWMOUSE mouse)
    {
        if (_engine.IsExpanded)
        {
            // RIDEV_INPUTSINK observes presses even when another process owns
            // the window under the pointer. Never intercept or replay a click.
            const ushort down = 0x0001 | 0x0004 | 0x0010; // left, right, middle
            ExpandedPointer?.Invoke(_monitorService.GetCursorPosition(), (mouse.usButtonFlags & down) != 0);
            return;
        }
        var relative = (mouse.usFlags & NativeMethods.MOUSE_MOVE_ABSOLUTE) == 0;
        EvaluateCurrentCursor(relative ? mouse.lLastY : 0);
    }

    private void OnDwellTimerTick(object? sender, EventArgs e)
    {
        if (IsUsingDwellFallback && _clock.Elapsed >= _nextRawInputRetry)
        {
            RefreshEnvironment();
        }
        if (_engine.IsExpanded)
        {
            if (IsUsingDwellFallback)
            {
                var pressed = _input.AnyButtonDown();
                ExpandedPointer?.Invoke(_monitorService.GetCursorPosition(), pressed && !_fallbackButtonDown);
                _fallbackButtonDown = pressed;
            }
            return;
        }
        EvaluateCurrentCursor(rawDeltaY: 0);
    }

    private void UpdateDwellTimer()
    {
        // A failed raw input registration means there will be no first mouse event to arm the timer.
        if (_disposed || _suspended || (!IsUsingDwellFallback && (_engine.IsExpanded || !_engine.IsDwellPending)))
        {
            _dwellTimer.Stop();
            return;
        }
        var interval = TimeSpan.FromMilliseconds(_engine.IsExpanded || _engine.IsDwellPending ? 25 : 100);
        if (_dwellTimer.Interval != interval)
        {
            _dwellTimer.Interval = interval;
        }
        _dwellTimer.Start();
    }

    internal void EvaluateCurrentCursor(int rawDeltaY)
    {
        if (_disposed || _suspended || _engine.IsExpanded || (CanRevealPredicate is not null && !CanRevealPredicate()))
        {
            _engine.ResetTracking();
            UpdateDwellTimer();
            return;
        }

        var now = _clock.Elapsed;
        RefreshMonitorsIfNeeded(force: false);

        var cursor = _monitorService.GetCursorPosition();
        var monitor = FindCachedMonitor(cursor);
        if (monitor is null || !_engine.IsInHotZone(cursor, monitor))
        {
            _engine.ResetTracking();
            UpdateDwellTimer();
            return;
        }

        var buttonDown = _input.AnyButtonDown();
        var fullscreen = _fullscreenDetector.IsFullscreenActive(monitor);

        var decision = _engine.Evaluate(new TopEdgeSample(
            cursor,
            monitor,
            rawDeltaY,
            buttonDown,
            fullscreen,
            IsDraggingImage: false,
            now));

        if (decision.ShouldReveal && decision.TargetMonitor is not null)
        {
            _dwellTimer.Stop();
            _logger.Info("TopEdge", $"Reveal triggered on {decision.TargetMonitor.DeviceName} via {decision.Reason}");
            RevealRequested?.Invoke(this, new RevealRequestedEventArgs(decision.TargetMonitor, decision.Reason));
        }
        UpdateDwellTimer();
    }

    private void RefreshMonitorsIfNeeded(bool force)
    {
        var now = _clock.Elapsed;
        if (!force && _cachedMonitors.Count > 0 && (now - _lastMonitorRefresh).TotalSeconds < 2.0)
        {
            return;
        }

        _cachedMonitors = _monitorService.GetMonitors();
        _lastMonitorRefresh = now;
    }

    private MonitorInfo? FindCachedMonitor(PixelPoint pt)
    {
        foreach (var monitor in _cachedMonitors)
        {
            if (monitor.Bounds.Contains(pt))
            {
                return monitor;
            }
        }

        return _cachedMonitors.FirstOrDefault(m => m.IsPrimary) ?? _cachedMonitors.FirstOrDefault();
    }

    private static bool IsAnyMouseButtonDown()
    {
        return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0
               || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RBUTTON) & 0x8000) != 0
               || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MBUTTON) & 0x8000) != 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dwellTimer.Stop();
        _dwellTimer.Tick -= OnDwellTimerTick;

        if (_messageWindow is not null)
        {
            UnregisterAllHotKeys(_messageWindow.Handle);
            if (_rawInputRegistered)
            {
                _input.SetMouseTarget(nint.Zero);
                _rawInputRegistered = false;
            }

            IsUsingDwellFallback = false;
            _messageWindow.RemoveHook(WndProc);
            _messageWindow.Dispose();
            _messageWindow = null;
        }
    }
}
