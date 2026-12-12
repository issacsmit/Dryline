using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Core.Text;
using Dryline.Platform.Capture;
using Dryline.Platform.Windowing;

namespace Dryline.App.Views;

public partial class RegionCaptureWindow : Window
{
    private const int LoupeSampleSizePx = 23;
    private const int DragThresholdPx = 3;

    private readonly BitmapSource _frozenBitmap;
    private readonly PixelRect _virtualBounds;
    private readonly IReadOnlyList<WindowSnapTarget> _snapTargets;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly PixelPoint? _initialCursorPx;
    private readonly IAppLogger? _logger;
    private readonly byte[] _pixelBuffer = new byte[4];

    private bool _isWindowMode;
    private bool _isDragging;
    private bool _hasDragged;
    private bool _spaceHeld;
    private Point _lastCursorDip;
    private PixelPoint _lastCursorPx;
    private PixelPoint _dragStartPx;
    private PixelPoint _lastDragPx;
    private PixelRect? _activePixelSelection;
    private string? _currentColorHex;

    public RegionCaptureWindow(
        BitmapSource frozenBitmap,
        PixelRect virtualBounds,
        IReadOnlyList<WindowSnapTarget> snapTargets,
        double primaryScaleX,
        double primaryScaleY,
        PixelPoint? initialCursorPx = null,
        IAppLogger? logger = null)
    {
        InitializeComponent();
        _frozenBitmap = frozenBitmap;
        _virtualBounds = virtualBounds;
        _snapTargets = snapTargets;
        _scaleX = primaryScaleX > 0 ? primaryScaleX : 1.0;
        _scaleY = primaryScaleY > 0 ? primaryScaleY : 1.0;
        _initialCursorPx = initialCursorPx;
        _logger = logger;

        FrozenScreenImage.Source = frozenBitmap;

        Left = virtualBounds.Left / _scaleX;
        Top = virtualBounds.Top / _scaleY;
        Width = virtualBounds.Width / _scaleX;
        Height = virtualBounds.Height / _scaleY;

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            Keyboard.Focus(this);
            UpdateSelectionVisual(null);

            if (_initialCursorPx is { } startPx)
            {
                _lastCursorPx = startPx;
                _lastCursorDip = VirtualPixelToDipPoint(startPx);
                UpdateLoupe(_lastCursorDip, startPx);
            }

            _logger?.Info("RegionCapture", $"Overlay ready active={IsActive} bounds={_virtualBounds.Width}x{_virtualBounds.Height} snaps={_snapTargets.Count}");
        };
    }

    public CapturedImage? CapturedResult { get; private set; }
    public string? CopiedColorHex { get; private set; }
    public bool IsWindowMode => _isWindowMode;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        NonActivatingWindowBehavior.SetPhysicalBoundsTopmostAndActivate(
            hwnd,
            _virtualBounds.Left,
            _virtualBounds.Top,
            _virtualBounds.Width,
            _virtualBounds.Height);
        NonActivatingWindowBehavior.SuppressSysKeyMenu(this);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelCapture("Escape");
            e.Handled = true;
        }
        else if (e.Key == Key.Space)
        {
            if (_isDragging)
            {
                // Hold Space while actively dragging a region to pan the selection box (matching macOS Cmd+Shift+4).
                _spaceHeld = true;
            }
            else if (!e.IsRepeat)
            {
                // Tap Space before dragging to toggle between manual region drag and window spotlight capture.
                ToggleCaptureMode();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.C && !_isDragging && !_isWindowMode && !string.IsNullOrEmpty(_currentColorHex))
        {
            CopiedColorHex = _currentColorHex;
            CapturedResult = null;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.System)
        {
            // Swallow Alt system-menu activation right after Alt+A hotkey trigger.
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _spaceHeld = false;
            e.Handled = true;
        }
        else if (e.Key == Key.System)
        {
            e.Handled = true;
        }
    }

    internal void ToggleCaptureMode()
    {
        _isWindowMode = !_isWindowMode;
        Cursor = _isWindowMode ? Cursors.Hand : Cursors.Cross;

        if (_isWindowMode)
        {
            LoupeContainer.Visibility = Visibility.Collapsed;
            UpdateWindowSpotlight(_lastCursorPx);
        }
        else
        {
            _activePixelSelection = null;
            UpdateSelectionVisual(null);
            UpdateLoupe(_lastCursorDip, _lastCursorPx);
        }

        _logger?.Info("RegionCapture", $"Switched mode to {(_isWindowMode ? "Window" : "Region")}");
    }

    private void OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelCapture("RightClick");
        e.Handled = true;
    }

    internal void CancelCapture(string reason)
    {
        _logger?.Info("RegionCapture", $"Cancelled via {reason}.");
        CapturedResult = null;
        Close();
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        BeginSelection(e.GetPosition(RootGrid));
        if (_isDragging) CaptureMouse();
        e.Handled = true;
    }

    internal void BeginSelection(Point dip)
    {
        var px = DipToVirtualPixel(dip);
        _lastCursorDip = dip;
        _lastCursorPx = px;

        if (_isWindowMode)
        {
            UpdateWindowSpotlight(px);
            if (_activePixelSelection is { Width: >= 2, Height: >= 2 } rect)
            {
                CaptureAndClose(rect, mode: "Window");
            }
            return;
        }

        _isDragging = true;
        _hasDragged = false;
        _dragStartPx = px;
        _lastDragPx = px;
        _activePixelSelection = null;
        UpdateSelectionVisual(null);
    }

    private void OnMouseMove(object sender, MouseEventArgs e) => MoveSelection(e.GetPosition(RootGrid));

    internal void MoveSelection(Point currentDip)
    {
        var currentPx = DipToVirtualPixel(currentDip);
        _lastCursorDip = currentDip;
        _lastCursorPx = currentPx;

        if (_isWindowMode)
        {
            UpdateWindowSpotlight(currentPx);
            return;
        }

        UpdateLoupe(currentDip, currentPx);

        if (!_isDragging)
        {
            return;
        }

        if (_spaceHeld && _activePixelSelection is { } currentSel)
        {
            var dx = currentPx.X - _lastDragPx.X;
            var dy = currentPx.Y - _lastDragPx.Y;
            var newLeft = Math.Clamp(currentSel.Left + dx, _virtualBounds.Left, _virtualBounds.Right - currentSel.Width);
            var newTop = Math.Clamp(currentSel.Top + dy, _virtualBounds.Top, _virtualBounds.Bottom - currentSel.Height);
            var actualDx = newLeft - currentSel.Left;
            var actualDy = newTop - currentSel.Top;

            _dragStartPx = new PixelPoint(_dragStartPx.X + actualDx, _dragStartPx.Y + actualDy);
            _activePixelSelection = new PixelRect(newLeft, newTop, currentSel.Width, currentSel.Height);
            UpdateSelectionVisual(_activePixelSelection);
            _lastDragPx = currentPx;
            return;
        }

        _lastDragPx = currentPx;
        var left = Math.Min(_dragStartPx.X, currentPx.X);
        var top = Math.Min(_dragStartPx.Y, currentPx.Y);
        var right = Math.Max(_dragStartPx.X, currentPx.X);
        var bottom = Math.Max(_dragStartPx.Y, currentPx.Y);
        var width = right - left;
        var height = bottom - top;

        if (!_hasDragged && (width >= DragThresholdPx || height >= DragThresholdPx))
        {
            _hasDragged = true;
        }

        if (_hasDragged)
        {
            _activePixelSelection = ClampToVirtualBounds(new PixelRect(left, top, Math.Max(1, width), Math.Max(1, height)));
            UpdateSelectionVisual(_activePixelSelection);
        }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        FinishSelection(e.GetPosition(RootGrid));
        e.Handled = true;
    }

    internal void FinishSelection(Point endDip)
    {
        if (!_isDragging) return;
        // Windows may coalesce the last move, even for a drag that started and ended between frames.
        if (!_spaceHeld && DipToVirtualPixel(endDip) != _lastDragPx)
        {
            MoveSelection(endDip);
        }
        _isDragging = false;
        _spaceHeld = false;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (_hasDragged && _activePixelSelection is { Width: >= 2, Height: >= 2 } rect)
        {
            CaptureAndClose(rect, mode: "Region");
        }
        else
        {
            _activePixelSelection = null;
            UpdateSelectionVisual(null);
        }
    }

    private void CaptureAndClose(PixelRect rect, string mode)
    {
        var cropX = rect.Left - _virtualBounds.Left;
        var cropY = rect.Top - _virtualBounds.Top;
        var cropped = new CroppedBitmap(_frozenBitmap, new Int32Rect(cropX, cropY, rect.Width, rect.Height));
        cropped.Freeze();
        CapturedResult = GdiScreenCaptureService.EncodeBitmapSource(cropped);
        _logger?.Info("RegionCapture", $"Captured mode={mode} rect={rect.Width}x{rect.Height} at ({rect.Left},{rect.Top})");
        Close();
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDragging && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            _isDragging = false;
            _hasDragged = false;
            _spaceHeld = false;
        }
    }

    private void UpdateWindowSpotlight(PixelPoint currentPx)
    {
        var hovered = FindSnapTargetAt(currentPx);
        _activePixelSelection = hovered is not null
            ? ClampToVirtualBounds(hovered.Bounds)
            : _virtualBounds;
        UpdateSelectionVisual(_activePixelSelection);
    }

    private WindowSnapTarget? FindSnapTargetAt(PixelPoint pt)
    {
        foreach (var target in _snapTargets)
        {
            if (target.Bounds.Contains(pt))
            {
                return target;
            }
        }
        return null;
    }

    private PixelPoint DipToVirtualPixel(Point dip)
    {
        var w = Math.Max(1.0, RootGrid.ActualWidth);
        var h = Math.Max(1.0, RootGrid.ActualHeight);
        var px = _virtualBounds.Left + (int)Math.Round((dip.X / w) * _virtualBounds.Width);
        var py = _virtualBounds.Top + (int)Math.Round((dip.Y / h) * _virtualBounds.Height);
        return new PixelPoint(
            Math.Clamp(px, _virtualBounds.Left, _virtualBounds.Right - 1),
            Math.Clamp(py, _virtualBounds.Top, _virtualBounds.Bottom - 1));
    }

    private Point VirtualPixelToDipPoint(PixelPoint px)
    {
        var w = Math.Max(1.0, RootGrid.ActualWidth);
        var h = Math.Max(1.0, RootGrid.ActualHeight);
        var x = ((px.X - _virtualBounds.Left) / (double)_virtualBounds.Width) * w;
        var y = ((px.Y - _virtualBounds.Top) / (double)_virtualBounds.Height) * h;
        return new Point(Math.Clamp(x, 0, w), Math.Clamp(y, 0, h));
    }

    private Rect VirtualPixelToDipRect(PixelRect pxRect)
    {
        var w = Math.Max(1.0, RootGrid.ActualWidth);
        var h = Math.Max(1.0, RootGrid.ActualHeight);
        var x = ((pxRect.Left - _virtualBounds.Left) / (double)_virtualBounds.Width) * w;
        var y = ((pxRect.Top - _virtualBounds.Top) / (double)_virtualBounds.Height) * h;
        var rw = (pxRect.Width / (double)_virtualBounds.Width) * w;
        var rh = (pxRect.Height / (double)_virtualBounds.Height) * h;
        return new Rect(x, y, rw, rh);
    }

    private PixelRect ClampToVirtualBounds(PixelRect rect)
    {
        var left = Math.Clamp(rect.Left, _virtualBounds.Left, _virtualBounds.Right - 1);
        var top = Math.Clamp(rect.Top, _virtualBounds.Top, _virtualBounds.Bottom - 1);
        var right = Math.Clamp(rect.Right, left + 1, _virtualBounds.Right);
        var bottom = Math.Clamp(rect.Bottom, top + 1, _virtualBounds.Bottom);
        return new PixelRect(left, top, right - left, bottom - top);
    }

    private void UpdateSelectionVisual(PixelRect? selectionPx)
    {
        var fullRect = new Rect(0, 0, Math.Max(1, RootGrid.ActualWidth), Math.Max(1, RootGrid.ActualHeight));

        if (selectionPx is null || selectionPx.Value.Width < 2 || selectionPx.Value.Height < 2)
        {
            DimOverlayPath.Data = new RectangleGeometry(fullRect);
            SelectionFrame.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            return;
        }

        var dipRect = VirtualPixelToDipRect(selectionPx.Value);
        DimOverlayPath.Data = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(fullRect),
            new RectangleGeometry(dipRect));

        Canvas.SetLeft(SelectionFrame, dipRect.Left);
        Canvas.SetTop(SelectionFrame, dipRect.Top);
        SelectionFrame.Width = Math.Max(1, dipRect.Width);
        SelectionFrame.Height = Math.Max(1, dipRect.Height);
        SelectionFrame.Visibility = Visibility.Visible;

        SizeBadgeText.Text = $"{selectionPx.Value.Width} × {selectionPx.Value.Height}";
        SizeBadge.Visibility = Visibility.Visible;
        SizeBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var badgeX = Math.Clamp(dipRect.Left, 8, Math.Max(8, fullRect.Width - SizeBadge.DesiredSize.Width - 8));
        var badgeY = dipRect.Top >= 32 ? dipRect.Top - 28 : dipRect.Top + 8;
        Canvas.SetLeft(SizeBadge, badgeX);
        Canvas.SetTop(SizeBadge, badgeY);
    }

    private void UpdateLoupe(Point cursorDip, PixelPoint cursorPx)
    {
        var localX = Math.Clamp(cursorPx.X - _virtualBounds.Left, 0, Math.Max(0, _frozenBitmap.PixelWidth - 1));
        var localY = Math.Clamp(cursorPx.Y - _virtualBounds.Top, 0, Math.Max(0, _frozenBitmap.PixelHeight - 1));
        var half = LoupeSampleSizePx / 2;

        var srcX = Math.Clamp(localX - half, 0, Math.Max(0, _frozenBitmap.PixelWidth - LoupeSampleSizePx));
        var srcY = Math.Clamp(localY - half, 0, Math.Max(0, _frozenBitmap.PixelHeight - LoupeSampleSizePx));
        var sampleW = Math.Min(LoupeSampleSizePx, _frozenBitmap.PixelWidth - srcX);
        var sampleH = Math.Min(LoupeSampleSizePx, _frozenBitmap.PixelHeight - srcY);

        if (sampleW > 0 && sampleH > 0)
        {
            var slice = new CroppedBitmap(_frozenBitmap, new Int32Rect(srcX, srcY, sampleW, sampleH));
            slice.Freeze();
            LoupeImage.Source = slice;
            LoupeContainer.Visibility = Visibility.Visible;

            // Sample center pixel color (BGRA32)
            _frozenBitmap.CopyPixels(new Int32Rect(localX, localY, 1, 1), _pixelBuffer, 4, 0);
            var b = _pixelBuffer[0];
            var g = _pixelBuffer[1];
            var r = _pixelBuffer[2];
            _currentColorHex = PixelColorFormatter.ToHex(r, g, b);
            ColorHexText.Text = _currentColorHex;
            ColorSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));

            var maxW = Math.Max(1, RootGrid.ActualWidth);
            var maxH = Math.Max(1, RootGrid.ActualHeight);
            var offsetX = cursorDip.X + 20 + LoupeContainer.Width > maxW ? -(LoupeContainer.Width + 20) : 20;
            var offsetY = cursorDip.Y + 20 + LoupeContainer.Height > maxH ? -(LoupeContainer.Height + 20) : 20;

            Canvas.SetLeft(LoupeContainer, Math.Clamp(cursorDip.X + offsetX, 8, Math.Max(8, maxW - LoupeContainer.Width - 8)));
            Canvas.SetTop(LoupeContainer, Math.Clamp(cursorDip.Y + offsetY, 8, Math.Max(8, maxH - LoupeContainer.Height - 8)));
        }
    }
}
