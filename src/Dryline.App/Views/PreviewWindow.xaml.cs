using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;
using Dryline.Platform.Windowing;

namespace Dryline.App.Views;

public partial class PreviewWindow : Window
{
    private readonly MonitorInfo _monitor;
    private readonly Action? _onCopy;
    private bool _closing;

    public PreviewWindow(BitmapSource image, MonitorInfo monitor, Action? onCopy = null)
    {
        InitializeComponent();
        _monitor = monitor;
        _onCopy = onCopy;

        Left = monitor.DipLeft;
        Top = monitor.DipTop;
        Width = monitor.DipWidth;
        Height = monitor.DipHeight;

        FullImage.MaxWidth = monitor.DipWidth * 0.86;
        FullImage.MaxHeight = monitor.DipHeight * 0.84;

        FullImage.Source = image;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            NonActivatingWindowBehavior.SetPhysicalBoundsTopmost(
                hwnd,
                monitor.Bounds.Left,
                monitor.Bounds.Top,
                monitor.Bounds.Width,
                monitor.Bounds.Height,
                showWindow: true);
        };

        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            AnimateIn();
        };
    }

    private void AnimateIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        var scale = new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };

        BackdropGrid.BeginAnimation(OpacityProperty, fade);
        ImageScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scale);
        ImageScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scale);
    }

    private void Dismiss()
    {
        if (_closing)
        {
            return;
        }
        _closing = true;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(BackdropGrid.Opacity, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
        var scale = new DoubleAnimation(ImageScale.ScaleX, 0.96, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
        fade.Completed += (_, _) => Close();

        BackdropGrid.BeginAnimation(OpacityProperty, fade);
        ImageScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scale);
        ImageScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scale);
    }

    private void OnBackdropMouseDown(object sender, MouseButtonEventArgs e) => Dismiss();

    private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Dismiss();
        }
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Space)
        {
            Dismiss();
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _onCopy?.Invoke();
            e.Handled = true;
        }
    }
}
