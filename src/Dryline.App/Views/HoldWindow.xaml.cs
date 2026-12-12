using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;

namespace Dryline.App.Views;

public partial class HoldWindow : Window
{
    private const double FrameMargin = 40.0;
    private readonly Action? _onCopy;
    private readonly Action<int, int>? _onRehang;
    private readonly double _baseDipWidth;
    private readonly double _baseDipHeight;
    private readonly int _pixelWidth;
    private readonly int _pixelHeight;
    private double _zoom = 1.0;

    public HoldWindow(
        BitmapSource image,
        MonitorInfo monitor,
        Action? onCopy = null,
        Action<int, int>? onRehang = null)
    {
        InitializeComponent();
        _onCopy = onCopy;
        _onRehang = onRehang;

        _pixelWidth = image.PixelWidth;
        _pixelHeight = image.PixelHeight;
        PinnedImage.Source = image;

        var maxInitialW = monitor.DipWidth * 0.45;
        var maxInitialH = monitor.DipHeight * 0.45;
        var rawDipW = _pixelWidth / monitor.DpiScaleX;
        var rawDipH = _pixelHeight / monitor.DpiScaleY;

        var fitScale = Math.Min(1.0, Math.Min(maxInitialW / Math.Max(1, rawDipW), maxInitialH / Math.Max(1, rawDipH)));
        _baseDipWidth = Math.Max(120, rawDipW * fitScale);
        _baseDipHeight = Math.Max(80, rawDipH * fitScale);

        Width = _baseDipWidth + FrameMargin;
        Height = _baseDipHeight + FrameMargin;
        Left = monitor.DipLeft + (monitor.DipWidth - Width) * 0.5;
        Top = monitor.DipTop + Math.Max(60, (monitor.DipHeight - Height) * 0.35);
    }

    private void ApplyZoom(double nextZoom)
    {
        nextZoom = Math.Clamp(nextZoom, 0.25, 4.0);
        if (Math.Abs(nextZoom - _zoom) < 0.001)
        {
            return;
        }

        var centerX = Left + Width * 0.5;
        var centerY = Top + Height * 0.5;

        _zoom = nextZoom;
        Width = Math.Max(120, _baseDipWidth * _zoom + FrameMargin);
        Height = Math.Max(90, _baseDipHeight * _zoom + FrameMargin);
        Left = centerX - Width * 0.5;
        Top = centerY - Height * 0.5;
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

        try
        {
            DragMove();
        }
        catch
        {
            // Ignore DragMove race when mouse is already released.
        }
    }

    private void OnWindowMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            // Ctrl + Wheel smoothly adjusts transparency (25% .. 100%) for overlay comparison.
            var delta = e.Delta > 0 ? 0.08 : -0.08;
            Opacity = Math.Clamp(Opacity + delta, 0.25, 1.0);
            e.Handled = true;
            return;
        }

        var factor = e.Delta > 0 ? 1.1 : 1.0 / 1.1;
        ApplyZoom(_zoom * factor);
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
        reset.Click += (_, _) => ApplyZoom(1.0);

        menu.Items.Add(copy);
        if (_onRehang is not null)
        {
            menu.Items.Add(rehang);
        }
        menu.Items.Add(reset);

        if (Opacity < 0.99)
        {
            var resetOpacity = new MenuItem { Header = LocalizationManager.Get("StrHoldResetOpacity") };
            resetOpacity.Click += (_, _) => Opacity = 1.0;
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
