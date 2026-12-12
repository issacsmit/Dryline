using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;
using Dryline.Platform.Windowing;

namespace Dryline.App.Views;

public partial class HoldWindow : Window
{
    internal const double FrameChromeDip = 24.0;
    internal const double MinWindowDipWidth = 124.0;
    internal const double MinWindowDipHeight = 88.0;
    internal const double MinZoomLimit = 0.25;
    internal const double MaxZoomLimit = 4.0;
    internal const double ZoomFactorPerNotch = 1.12;
    internal const double OpacityStepPerNotch = 0.08;
    internal const double ZoomSmoothingRate = 24.0;
    internal const double ZoomSettleEpsilon = 0.0015;

    private readonly Action? _onCopy;
    private readonly Action<int, int>? _onRehang;
    private readonly double _baseDipWidth;
    private readonly double _baseDipHeight;
    private readonly double _minZoom;
    private readonly int _pixelWidth;
    private readonly int _pixelHeight;

    private nint _hwnd;
    private double _zoom = 1.0;
    private double _targetZoom = 1.0;

    private bool _isZoomAnimating;
    private long _lastFrameTimestamp;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private double _anchorU = 0.5;
    private double _anchorV = 0.5;
    private double _anchorScreenX;
    private double _anchorScreenY;
    private bool _clampAnchorToWindow;
    private int _anchorCursorX;
    private int _anchorCursorY;
    private PixelRect _lastAppliedPhysicalBounds;

    internal double CurrentZoom => _zoom;
    internal double TargetZoom => _targetZoom;
    internal bool IsZoomAnimating => _isZoomAnimating;

    public HoldWindow(
        BitmapSource image,
        MonitorInfo monitor,
        Action? onCopy = null,
        Action<int, int>? onRehang = null)
    {
        InitializeComponent();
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

        Width = Math.Max(MinWindowDipWidth, _baseDipWidth + FrameChromeDip);
        Height = Math.Max(MinWindowDipHeight, _baseDipHeight + FrameChromeDip);
        Left = monitor.DipLeft + (monitor.DipWidth - Width) * 0.5;
        Top = monitor.DipTop + Math.Max(60, (monitor.DipHeight - Height) * 0.35);

        SourceInitialized += OnWindowSourceInitialized;
        Closed += (_, _) => StopZoomAnimation();
    }

    internal static double ComputeMinZoom(double baseDipWidth, double baseDipHeight)
    {
        var minContentW = Math.Max(1.0, MinWindowDipWidth - FrameChromeDip);
        var minContentH = Math.Max(1.0, MinWindowDipHeight - FrameChromeDip);
        var floorRatio = Math.Min(
            minContentW / Math.Max(1.0, baseDipWidth),
            minContentH / Math.Max(1.0, baseDipHeight));
        return Math.Min(1.0, Math.Max(MinZoomLimit, floorRatio));
    }

    internal static double CalculateWheelZoomFactor(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return 1.0;
        }

        var notches = wheelDelta / 120.0;
        return Math.Pow(ZoomFactorPerNotch, notches);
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
        var dipW = Math.Max(MinWindowDipWidth, baseDipWidth * zoom + FrameChromeDip);
        var dipH = Math.Max(MinWindowDipHeight, baseDipHeight * zoom + FrameChromeDip);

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

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NonActivatingWindowBehavior.SuppressSysKeyMenu(this);
    }

    internal void ApplyOpacity(double nextOpacity)
    {
        var clamped = Math.Clamp(nextOpacity, 0.25, 1.0);
        if (Math.Abs(clamped - Opacity) < 0.001)
        {
            return;
        }

        Opacity = clamped;
    }

    internal void ApplyZoom(double nextZoom, bool animate = true, PixelPoint? cursorPoint = null)
    {
        var clampedTarget = Math.Clamp(nextZoom, _minZoom, MaxZoomLimit);
        if (Math.Abs(clampedTarget - _targetZoom) < 0.0005 && (!_isZoomAnimating || Math.Abs(clampedTarget - _zoom) < 0.0005))
        {
            return;
        }

        if (_hwnd == nint.Zero)
        {
            var centerX = Left + Width * 0.5;
            var centerY = Top + Height * 0.5;
            _zoom = clampedTarget;
            _targetZoom = clampedTarget;
            Width = Math.Max(MinWindowDipWidth, _baseDipWidth * _zoom + FrameChromeDip);
            Height = Math.Max(MinWindowDipHeight, _baseDipHeight * _zoom + FrameChromeDip);
            Left = centerX - Width * 0.5;
            Top = centerY - Height * 0.5;
            return;
        }

        UpdateZoomAnchor(cursorPoint);
        _targetZoom = clampedTarget;

        if (!animate)
        {
            StopZoomAnimation(syncTarget: false);
            _zoom = clampedTarget;
            _targetZoom = clampedTarget;
            ApplyCurrentPhysicalBounds();
            return;
        }

        StartZoomAnimation();
    }

    private void UpdateZoomAnchor(PixelPoint? cursorPoint)
    {
        if (!NonActivatingWindowBehavior.TryGetPhysicalBounds(_hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        _lastAppliedPhysicalBounds = rect;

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

    private void StartZoomAnimation()
    {
        if (_isZoomAnimating)
        {
            return;
        }

        _isZoomAnimating = true;
        _lastFrameTimestamp = Stopwatch.GetTimestamp();
        _lastRenderingTime = TimeSpan.MinValue;
        RenderOptions.SetBitmapScalingMode(PinnedImage, BitmapScalingMode.Linear);
        CompositionTarget.Rendering += OnZoomAnimationFrame;
    }

    private void StopZoomAnimation(bool syncTarget = true)
    {
        if (_isZoomAnimating)
        {
            CompositionTarget.Rendering -= OnZoomAnimationFrame;
            _isZoomAnimating = false;
        }

        if (syncTarget)
        {
            _targetZoom = _zoom;
        }

        RenderOptions.SetBitmapScalingMode(PinnedImage, BitmapScalingMode.HighQuality);
    }

    private void OnZoomAnimationFrame(object? sender, EventArgs e)
    {
        if (!_isZoomAnimating || _hwnd == nint.Zero)
        {
            StopZoomAnimation();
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
        var dt = (now - _lastFrameTimestamp) / (double)Stopwatch.Frequency;
        _lastFrameTimestamp = now;

        _zoom = StepZoom(_zoom, _targetZoom, dt);
        ApplyCurrentPhysicalBounds();

        if (Math.Abs(_targetZoom - _zoom) <= ZoomSettleEpsilon)
        {
            _zoom = _targetZoom;
            ApplyCurrentPhysicalBounds();
            StopZoomAnimation();
        }
    }

    private void ApplyCurrentPhysicalBounds()
    {
        if (_hwnd == nint.Zero)
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var next = ComputeAnchoredPhysicalBounds(
            _baseDipWidth,
            _baseDipHeight,
            _zoom,
            dpi.DpiScaleX,
            dpi.DpiScaleY,
            _anchorScreenX,
            _anchorScreenY,
            _anchorU,
            _anchorV,
            _clampAnchorToWindow,
            _anchorCursorX,
            _anchorCursorY);

        if (next == _lastAppliedPhysicalBounds)
        {
            return;
        }

        _lastAppliedPhysicalBounds = next;
        NonActivatingWindowBehavior.SetPhysicalBounds(_hwnd, next.Left, next.Top, next.Width, next.Height);
    }

    private void OnWindowMouseEnter(object sender, MouseEventArgs e)
    {
        CloseDot.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        CloseDot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)));
    }

    private void OnWindowMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Close();
            return;
        }

        StopZoomAnimation();

        try
        {
            DragMove();
        }
        catch
        {
            // Ignore DragMove race when mouse is already released.
        }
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
            ApplyOpacity(Opacity + delta);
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

    private void OnWindowMouseWheel(object sender, MouseWheelEventArgs e)
    {
        HandleMouseWheelDelta(e.Delta, Keyboard.Modifiers);
        e.Handled = true;
    }

    private void OnWindowMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        Activate();
        var menu = new ContextMenu
        {
            StaysOpen = false,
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

        if (Opacity < 0.99)
        {
            var resetOpacity = new MenuItem { Header = LocalizationManager.Get("StrHoldResetOpacity") };
            resetOpacity.Click += (_, _) => ApplyOpacity(1.0);
            menu.Items.Add(resetOpacity);
        }

        menu.Items.Add(new Separator());

        var close = new MenuItem { Header = LocalizationManager.Get("StrHoldClose") };
        close.Click += (_, _) => Close();
        menu.Items.Add(close);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _onCopy?.Invoke();
            e.Handled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
