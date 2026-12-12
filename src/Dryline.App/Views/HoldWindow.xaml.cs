using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;
using Dryline.Platform.Windowing;

namespace Dryline.App.Views;

public partial class HoldWindow : Window
{
    internal const double FrameChromeWidthDip = LayeredHoldSurface.FrameChromeWidthDip;
    internal const double FrameChromeHeightDip = LayeredHoldSurface.FrameChromeHeightDip;
    internal const double MinWindowDipWidth = 124.0;
    internal const double MinWindowDipHeight = 88.0;
    internal const double MinZoomLimit = 0.25;
    internal const double MaxZoomLimit = 4.0;
    internal const double ZoomFactorPerNotch = 1.12;
    internal const double OpacityStepPerNotch = 0.08;
    internal const double ZoomSmoothingRate = 28.0;
    internal const double ZoomSettleEpsilon = 0.0015;
    internal const double CascadeOffsetDip = 24.0;
    internal const int CascadeWrapCount = 8;

    private readonly BitmapSource _image;
    private readonly MonitorInfo _monitor;
    private readonly Action? _onCopy;
    private readonly Action<int, int>? _onRehang;
    private readonly double _baseDipWidth;
    private readonly double _baseDipHeight;
    private readonly double _minZoom;
    private readonly int _pixelWidth;
    private readonly int _pixelHeight;
    private readonly PixelRect _initialPhysicalBounds;

    private nint _hostHwnd;
    private LayeredHoldSurface? _surface;
    private ContextMenu? _activeMenu;

    private double _zoom = 1.0;
    private double _targetZoom = 1.0;
    private double _opacity = 1.0;

    private bool _isZoomAnimating;
    private double _closeOpacity;
    private double _targetCloseOpacity;
    private bool _renderingHooked;
    private long _lastFrameTimestamp;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;

    private double _anchorU = 0.5;
    private double _anchorV = 0.5;
    private double _anchorScreenX;
    private double _anchorScreenY;
    private bool _clampAnchorToWindow;
    private int _anchorCursorX;
    private int _anchorCursorY;
    private PixelRect _currentPhysicalBounds;

    internal double CurrentZoom => _zoom;
    internal double TargetZoom => _targetZoom;
    internal double WindowOpacity => _surface?.Opacity ?? _opacity;
    internal bool IsZoomAnimating => _isZoomAnimating;
    internal nint SurfaceHandle => _surface?.Handle ?? nint.Zero;
    internal PixelRect CurrentPhysicalBounds => _surface?.Bounds ?? _currentPhysicalBounds;

    public HoldWindow(
        BitmapSource image,
        MonitorInfo monitor,
        Action? onCopy = null,
        Action<int, int>? onRehang = null,
        int cascadeIndex = 0)
    {
        InitializeComponent();
        _image = image;
        _monitor = monitor;
        _onCopy = onCopy;
        _onRehang = onRehang;

        _pixelWidth = Math.Max(1, image.PixelWidth);
        _pixelHeight = Math.Max(1, image.PixelHeight);
        PinnedImage.Source = image;

        var dpiX = Math.Max(0.5, monitor.DpiScaleX);
        var dpiY = Math.Max(0.5, monitor.DpiScaleY);
        var maxInitialW = Math.Max(160.0, monitor.DipWidth * 0.45);
        var maxInitialH = Math.Max(120.0, monitor.DipHeight * 0.45);
        var rawDipW = _pixelWidth / dpiX;
        var rawDipH = _pixelHeight / dpiY;

        var fitScale = Math.Min(1.0, Math.Min(maxInitialW / Math.Max(1.0, rawDipW), maxInitialH / Math.Max(1.0, rawDipH)));
        _baseDipWidth = Math.Max(1.0, rawDipW * fitScale);
        _baseDipHeight = Math.Max(1.0, rawDipH * fitScale);
        _minZoom = ComputeMinZoom(_baseDipWidth, _baseDipHeight);

        _initialPhysicalBounds = ComputeInitialPhysicalBounds(_baseDipWidth, _baseDipHeight, monitor, cascadeIndex);
        _currentPhysicalBounds = _initialPhysicalBounds;

        SourceInitialized += OnHostSourceInitialized;
        Deactivated += (_, _) =>
        {
            if (_activeMenu is { IsOpen: true })
            {
                _activeMenu.IsOpen = false;
            }
        };
        Closed += OnHostClosed;
    }

    internal static double ComputeMinZoom(double baseDipWidth, double baseDipHeight)
    {
        var minContentW = Math.Max(1.0, MinWindowDipWidth - FrameChromeWidthDip);
        var minContentH = Math.Max(1.0, MinWindowDipHeight - FrameChromeHeightDip);
        var floorRatio = Math.Min(
            minContentW / Math.Max(1.0, baseDipWidth),
            minContentH / Math.Max(1.0, baseDipHeight));
        return Math.Min(1.0, Math.Max(MinZoomLimit, floorRatio));
    }

    internal static PixelRect ComputeInitialPhysicalBounds(
        double baseDipWidth,
        double baseDipHeight,
        MonitorInfo monitor,
        int cascadeIndex)
    {
        var dpiX = Math.Max(0.5, monitor.DpiScaleX);
        var dpiY = Math.Max(0.5, monitor.DpiScaleY);
        var dipW = Math.Max(MinWindowDipWidth, baseDipWidth + FrameChromeWidthDip);
        var dipH = Math.Max(MinWindowDipHeight, baseDipHeight + FrameChromeHeightDip);

        var stepDip = (Math.Max(0, cascadeIndex) % CascadeWrapCount) * CascadeOffsetDip;
        var dipLeft = monitor.DipLeft + (monitor.DipWidth - dipW) * 0.5 + stepDip;
        var dipTop = monitor.DipTop + Math.Max(60.0, (monitor.DipHeight - dipH) * 0.35) + stepDip;

        var physW = Math.Max(48, (int)Math.Round(dipW * dpiX));
        var physH = Math.Max(48, (int)Math.Round(dipH * dpiY));
        var physX = (int)Math.Round(dipLeft * dpiX);
        var physY = (int)Math.Round(dipTop * dpiY);

        var work = monitor.WorkArea;
        if (work.Width > 0 && work.Height > 0)
        {
            var maxLeft = Math.Max(work.Left, work.Right - physW);
            var maxTop = Math.Max(work.Top, work.Bottom - physH);
            physX = Math.Clamp(physX, work.Left, maxLeft);
            physY = Math.Clamp(physY, work.Top, maxTop);
        }

        return new PixelRect(physX, physY, physW, physH);
    }

    internal static double CalculateWheelZoomFactor(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return 1.0;
        }

        return Math.Pow(ZoomFactorPerNotch, wheelDelta / 120.0);
    }

    internal static double StepZoom(double currentZoom, double targetZoom, double deltaSeconds)
    {
        var diff = targetZoom - currentZoom;
        if (Math.Abs(diff) <= ZoomSettleEpsilon)
        {
            return targetZoom;
        }

        var clampedDt = Math.Clamp(deltaSeconds, 0.001, 0.05);
        var factor = 1.0 - Math.Exp(-clampedDt * ZoomSmoothingRate);
        var next = currentZoom + diff * factor;
        return Math.Abs(targetZoom - next) <= ZoomSettleEpsilon ? targetZoom : next;
    }

    internal static PixelRect ComputeAnchoredPhysicalBounds(
        double baseDipWidth,
        double baseDipHeight,
        double zoom,
        double dpiScaleX,
        double dpiScaleY,
        double anchorScreenX,
        double anchorScreenY,
        double anchorU,
        double anchorV,
        bool clampAnchorToWindow = false,
        int anchorCursorX = 0,
        int anchorCursorY = 0)
    {
        var safeDpiX = Math.Max(0.5, dpiScaleX);
        var safeDpiY = Math.Max(0.5, dpiScaleY);
        var dipW = Math.Max(MinWindowDipWidth, baseDipWidth * zoom + FrameChromeWidthDip);
        var dipH = Math.Max(MinWindowDipHeight, baseDipHeight * zoom + FrameChromeHeightDip);

        var physW = Math.Max(48, (int)Math.Round(dipW * safeDpiX));
        var physH = Math.Max(48, (int)Math.Round(dipH * safeDpiY));
        var physX = (int)Math.Round(anchorScreenX - anchorU * physW);
        var physY = (int)Math.Round(anchorScreenY - anchorV * physH);

        if (clampAnchorToWindow)
        {
            physX = Math.Clamp(physX, anchorCursorX - physW + 1, anchorCursorX);
            physY = Math.Clamp(physY, anchorCursorY - physH + 1, anchorCursorY);
        }

        return new PixelRect(physX, physY, physW, physH);
    }

    private void OnHostSourceInitialized(object? sender, EventArgs e)
    {
        _hostHwnd = new WindowInteropHelper(this).Handle;

        var longestMonitorPx = Math.Max(_monitor.Bounds.Width, _monitor.Bounds.Height);
        var maxSourcePx = Math.Clamp((int)Math.Round(longestMonitorPx * 1.5), 1920, 4096);
        var surface = new LayeredHoldSurface(_image, maxSourcePx, Math.Max(0.5, _monitor.DpiScaleX));
        surface.WheelScrolled += (delta, ctrl, cursor) =>
            HandleMouseWheelDelta(delta, ctrl ? ModifierKeys.Control : ModifierKeys.None, cursor);
        surface.HoverChanged += hovering =>
        {
            _targetCloseOpacity = hovering ? 1.0 : 0.0;
            EnsureRenderingHooked();
        };
        surface.DragStarted += () => StopZoomAnimation(syncTarget: true, renderSettled: true);
        surface.ContextMenuRequested += _ => ShowContextMenu();
        surface.CopyRequested += () => _onCopy?.Invoke();
        surface.CloseRequested += Close;

        _surface = surface;
        if (_opacity < 0.999)
        {
            _surface.SetOpacity(_opacity);
        }

        _surface.Show(_initialPhysicalBounds);
        _currentPhysicalBounds = _surface.Bounds;
    }

    private void OnHostClosed(object? sender, EventArgs e)
    {
        UnhookRendering();
        if (_activeMenu is { IsOpen: true })
        {
            _activeMenu.IsOpen = false;
        }
        _activeMenu = null;

        _surface?.Dispose();
        _surface = null;
    }

    internal void ApplyOpacity(double nextOpacity)
    {
        var clamped = Math.Clamp(nextOpacity, 0.25, 1.0);
        if (Math.Abs(clamped - _opacity) < 0.001)
        {
            return;
        }

        _opacity = clamped;
        _surface?.SetOpacity(_opacity);
    }

    internal void HandleMouseWheelDelta(int wheelDelta, ModifierKeys modifiers, PixelPoint? cursorPoint = null)
    {
        if (wheelDelta == 0)
        {
            return;
        }

        if ((modifiers & ModifierKeys.Control) != 0)
        {
            var delta = (wheelDelta / 120.0) * OpacityStepPerNotch;
            ApplyOpacity(_opacity + delta);
            return;
        }

        var factor = CalculateWheelZoomFactor(wheelDelta);
        PixelPoint? anchor = cursorPoint;
        if (anchor is null && NonActivatingWindowBehavior.TryGetCursorPosition(out var liveCursor))
        {
            anchor = liveCursor;
        }

        ApplyZoom(_targetZoom * factor, animate: true, cursorPoint: anchor);
    }

    internal void ApplyZoom(double nextZoom, bool animate = true, PixelPoint? cursorPoint = null)
    {
        var clampedTarget = Math.Clamp(nextZoom, _minZoom, MaxZoomLimit);
        if (Math.Abs(clampedTarget - _targetZoom) < 0.0005 && (!_isZoomAnimating || Math.Abs(clampedTarget - _zoom) < 0.0005))
        {
            return;
        }

        UpdateZoomAnchor(cursorPoint);
        _targetZoom = clampedTarget;

        if (!animate || _surface is null || _surface.Handle == nint.Zero)
        {
            StopZoomAnimation(syncTarget: false, renderSettled: false);
            _zoom = clampedTarget;
            _targetZoom = clampedTarget;
            PresentCurrentBounds(highQuality: true);
            return;
        }

        var wasAnimating = _isZoomAnimating;
        _isZoomAnimating = true;

        // Respond immediately on the first tick of a gesture so wheel feel has zero input latency.
        if (!wasAnimating)
        {
            _zoom = StepZoom(_zoom, _targetZoom, 1.0 / 60.0);
            var finishedImmediately = Math.Abs(_targetZoom - _zoom) <= ZoomSettleEpsilon;
            if (finishedImmediately)
            {
                _zoom = _targetZoom;
                _isZoomAnimating = false;
                PresentCurrentBounds(highQuality: true);
                return;
            }

            PresentCurrentBounds(highQuality: false);
        }

        EnsureRenderingHooked();
    }

    private void UpdateZoomAnchor(PixelPoint? cursorPoint)
    {
        _surface?.RefreshDpiFromWindow();
        var rect = CurrentPhysicalBounds;
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        if (cursorPoint is { } cursor)
        {
            if (_isZoomAnimating
                && _clampAnchorToWindow
                && Math.Abs(cursor.X - _anchorCursorX) <= 2
                && Math.Abs(cursor.Y - _anchorCursorY) <= 2)
            {
                return;
            }

            var inside = rect.Contains(cursor);
            _anchorU = Math.Clamp((cursor.X - rect.Left) / (double)rect.Width, 0.0, 1.0);
            _anchorV = Math.Clamp((cursor.Y - rect.Top) / (double)rect.Height, 0.0, 1.0);
            _anchorScreenX = rect.Left + _anchorU * rect.Width;
            _anchorScreenY = rect.Top + _anchorV * rect.Height;
            _clampAnchorToWindow = inside;
            _anchorCursorX = cursor.X;
            _anchorCursorY = cursor.Y;
            return;
        }

        _anchorU = 0.5;
        _anchorV = 0.5;
        _anchorScreenX = rect.Left + rect.Width * 0.5;
        _anchorScreenY = rect.Top + rect.Height * 0.5;
        _clampAnchorToWindow = false;
    }

    private void EnsureRenderingHooked()
    {
        if (_renderingHooked)
        {
            return;
        }

        _renderingHooked = true;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        _lastRenderingTime = TimeSpan.MinValue;
        CompositionTarget.Rendering += OnAnimationFrame;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
        {
            return;
        }

        CompositionTarget.Rendering -= OnAnimationFrame;
        _renderingHooked = false;
    }

    private void StopZoomAnimation(bool syncTarget, bool renderSettled)
    {
        var wasZooming = _isZoomAnimating;
        _isZoomAnimating = false;
        if (syncTarget)
        {
            _targetZoom = _zoom;
        }

        if (wasZooming && renderSettled)
        {
            PresentCurrentBounds(highQuality: true);
        }

        if (Math.Abs(_closeOpacity - _targetCloseOpacity) <= 0.005)
        {
            UnhookRendering();
        }
    }

    private void OnAnimationFrame(object? sender, EventArgs e)
    {
        if (_surface is null || _surface.Handle == nint.Zero)
        {
            _isZoomAnimating = false;
            UnhookRendering();
            return;
        }

        if (e is RenderingEventArgs renderingArgs)
        {
            if (renderingArgs.RenderingTime == _lastRenderingTime)
            {
                return;
            }

            _lastRenderingTime = renderingArgs.RenderingTime;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp((now - _lastFrameTimestamp) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastFrameTimestamp = now;

        var closeChanged = false;
        if (Math.Abs(_targetCloseOpacity - _closeOpacity) > 0.002)
        {
            var fadeDuration = _targetCloseOpacity > _closeOpacity ? 0.12 : 0.16;
            var step = dt / fadeDuration;
            _closeOpacity = _targetCloseOpacity > _closeOpacity
                ? Math.Min(_targetCloseOpacity, _closeOpacity + step)
                : Math.Max(_targetCloseOpacity, _closeOpacity - step);
            closeChanged = true;
        }

        if (_isZoomAnimating)
        {
            _zoom = StepZoom(_zoom, _targetZoom, dt);
            var settled = Math.Abs(_targetZoom - _zoom) <= ZoomSettleEpsilon;
            if (settled)
            {
                _zoom = _targetZoom;
                _isZoomAnimating = false;
                PresentCurrentBounds(highQuality: true);
            }
            else
            {
                PresentCurrentBounds(highQuality: false);
            }
        }
        else if (closeChanged)
        {
            _surface.SetCloseOverlayOpacity(_closeOpacity, highQuality: true);
        }

        if (!_isZoomAnimating && Math.Abs(_targetCloseOpacity - _closeOpacity) <= 0.002)
        {
            UnhookRendering();
        }
    }

    private void PresentCurrentBounds(bool highQuality)
    {
        var dpi = _surface?.DpiScale ?? Math.Max(0.5, _monitor.DpiScaleX);
        var next = ComputeAnchoredPhysicalBounds(
            _baseDipWidth,
            _baseDipHeight,
            _zoom,
            dpi,
            dpi,
            _anchorScreenX,
            _anchorScreenY,
            _anchorU,
            _anchorV,
            _clampAnchorToWindow,
            _anchorCursorX,
            _anchorCursorY);

        if (_surface is null || _surface.Handle == nint.Zero)
        {
            _currentPhysicalBounds = next;
            return;
        }

        if (!highQuality && next == _currentPhysicalBounds)
        {
            return;
        }

        _currentPhysicalBounds = next;
        _surface.Present(next, highQuality, _closeOpacity);
    }

    private void ShowContextMenu()
    {
        if (_activeMenu is { IsOpen: true })
        {
            _activeMenu.IsOpen = false;
        }

        if (_hostHwnd != nint.Zero)
        {
            NonActivatingWindowBehavior.FocusForPopupMenu(_hostHwnd);
            Activate();
        }

        var menu = new ContextMenu
        {
            StaysOpen = false,
            Placement = PlacementMode.MousePoint,
            PlacementTarget = this
        };

        var copy = new MenuItem { Header = LocalizationManager.Get("StrHoldCopyImage") };
        copy.Click += (_, _) => _onCopy?.Invoke();

        var rehang = new MenuItem { Header = LocalizationManager.Get("StrHoldRehang") };
        rehang.Click += (_, _) =>
        {
            _onRehang?.Invoke(_pixelWidth, _pixelHeight);
            Close();
        };

        var reset = new MenuItem { Header = LocalizationManager.Get("StrHoldResetSize") };
        reset.Click += (_, _) => ApplyZoom(1.0, animate: true, cursorPoint: null);

        menu.Items.Add(copy);
        if (_onRehang is not null)
        {
            menu.Items.Add(rehang);
        }
        menu.Items.Add(reset);

        if (_opacity < 0.99)
        {
            var resetOpacity = new MenuItem { Header = LocalizationManager.Get("StrHoldResetOpacity") };
            resetOpacity.Click += (_, _) => ApplyOpacity(1.0);
            menu.Items.Add(resetOpacity);
        }

        menu.Items.Add(new Separator());

        var close = new MenuItem { Header = LocalizationManager.Get("StrHoldClose") };
        close.Click += (_, _) => Close();
        menu.Items.Add(close);

        _activeMenu = menu;
        menu.IsOpen = true;
    }
}
