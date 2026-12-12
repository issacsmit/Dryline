using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Dryline.App.Views;
using Dryline.Core.Models;
using Dryline.Platform.Windowing;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class HoldWindowTests
{
    [Fact]
    public void WheelZoomFactorScalesProportionallyForNotchedAndPrecisionDeltas()
    {
        Assert.Equal(1.0, HoldWindow.CalculateWheelZoomFactor(0));
        Assert.Equal(HoldWindow.ZoomFactorPerNotch, HoldWindow.CalculateWheelZoomFactor(120), precision: 6);
        Assert.Equal(1.0 / HoldWindow.ZoomFactorPerNotch, HoldWindow.CalculateWheelZoomFactor(-120), precision: 6);

        var accumulated = 1.0;
        for (var i = 0; i < 10; i++)
        {
            accumulated *= HoldWindow.CalculateWheelZoomFactor(12);
        }

        Assert.Equal(HoldWindow.ZoomFactorPerNotch, accumulated, precision: 6);
    }

    [Fact]
    public void AnchoredPhysicalBoundsKeepsCursorPixelFixedAcrossZoomInAndOut()
    {
        var initial = HoldWindow.ComputeAnchoredPhysicalBounds(
            baseDipWidth: 600,
            baseDipHeight: 400,
            zoom: 1.0,
            dpiScaleX: 1.5,
            dpiScaleY: 1.5,
            anchorScreenX: 900,
            anchorScreenY: 500,
            anchorU: 0.5,
            anchorV: 0.5);

        Assert.Equal((int)Math.Round((600 + HoldWindow.FrameChromeDip) * 1.5), initial.Width);
        Assert.Equal((int)Math.Round((400 + HoldWindow.FrameChromeDip) * 1.5), initial.Height);

        const double u = 0.8;
        const double v = 0.25;
        var cursorX = (int)Math.Round(initial.Left + u * initial.Width);
        var cursorY = (int)Math.Round(initial.Top + v * initial.Height);

        var zoomedIn = HoldWindow.ComputeAnchoredPhysicalBounds(
            baseDipWidth: 600,
            baseDipHeight: 400,
            zoom: 1.8,
            dpiScaleX: 1.5,
            dpiScaleY: 1.5,
            anchorScreenX: cursorX,
            anchorScreenY: cursorY,
            anchorU: u,
            anchorV: v,
            clampAnchorToWindow: true,
            anchorCursorX: cursorX,
            anchorCursorY: cursorY);

        Assert.Equal((int)Math.Round((600 * 1.8 + HoldWindow.FrameChromeDip) * 1.5), zoomedIn.Width);
        Assert.Equal((int)Math.Round((400 * 1.8 + HoldWindow.FrameChromeDip) * 1.5), zoomedIn.Height);
        Assert.InRange(Math.Abs((zoomedIn.Left + u * zoomedIn.Width) - cursorX), 0.0, 1.0);
        Assert.InRange(Math.Abs((zoomedIn.Top + v * zoomedIn.Height) - cursorY), 0.0, 1.0);

        var zoomedOut = HoldWindow.ComputeAnchoredPhysicalBounds(
            baseDipWidth: 600,
            baseDipHeight: 400,
            zoom: 0.4,
            dpiScaleX: 1.5,
            dpiScaleY: 1.5,
            anchorScreenX: cursorX,
            anchorScreenY: cursorY,
            anchorU: u,
            anchorV: v,
            clampAnchorToWindow: true,
            anchorCursorX: cursorX,
            anchorCursorY: cursorY);

        Assert.Equal((int)Math.Round((600 * 0.4 + HoldWindow.FrameChromeDip) * 1.5), zoomedOut.Width);
        Assert.Equal((int)Math.Round((400 * 0.4 + HoldWindow.FrameChromeDip) * 1.5), zoomedOut.Height);
        Assert.True(cursorX >= zoomedOut.Left && cursorX < zoomedOut.Right);
        Assert.True(cursorY >= zoomedOut.Top && cursorY < zoomedOut.Bottom);
    }

    [Fact]
    public void StepZoomConvergesSmoothlyAndSnapsWithinEpsilon()
    {
        var zoom = 1.0;
        const double target = 1.6;
        var frames = 0;

        while (zoom < target && frames < 60)
        {
            var next = HoldWindow.StepZoom(zoom, target, 1.0 / 60.0);
            Assert.True(next > zoom && next <= target);
            zoom = next;
            frames++;
        }

        Assert.Equal(target, zoom);
        Assert.InRange(frames, 4, 25);
    }

    [Fact]
    public void LiveHoldWindowUsesZeroShaderShadowSupportsOpacityAndSmoothWheelZoom()
    {
        DesktopTestThread.Run(() =>
        {
            var bitmap = new WriteableBitmap(1920, 1080, 96, 96, PixelFormats.Bgra32, null);
            bitmap.Freeze();
            var monitor = new MonitorInfo(
                DeviceName: "TEST",
                Bounds: new PixelRect(0, 0, 1920, 1080),
                WorkArea: new PixelRect(0, 0, 1920, 1040),
                DpiScaleX: 1.0,
                DpiScaleY: 1.0,
                IsPrimary: true);

            var window = new HoldWindow(bitmap, monitor);
            try
            {
                Assert.False(HasAnyBitmapEffect(window));

                window.Show();
                DesktopTestThread.Until(() => new WindowInteropHelper(window).Handle != nint.Zero);
                var hwnd = new WindowInteropHelper(window).Handle;

                Assert.True(NonActivatingWindowBehavior.TryGetPhysicalBounds(hwnd, out var startBounds));
                Assert.True(startBounds.Width > 0 && startBounds.Height > 0);

                // Ctrl+Wheel smoothly adjusts window opacity (proportional to delta) and resets cleanly.
                window.HandleMouseWheelDelta(-480, ModifierKeys.Control);
                Assert.InRange(window.Opacity, 0.65, 0.72);
                window.ApplyOpacity(1.0);
                Assert.Equal(1.0, window.Opacity);

                // Rapid burst of wheel zooms coalesces smoothly around the cursor anchor and settles cleanly.
                var anchor = new PixelPoint(
                    startBounds.Left + (int)(startBounds.Width * 0.75),
                    startBounds.Top + (int)(startBounds.Height * 0.3));

                var sw = Stopwatch.StartNew();
                for (var i = 0; i < 5; i++)
                {
                    window.HandleMouseWheelDelta(120, ModifierKeys.None, anchor);
                }

                Assert.True(window.IsZoomAnimating);
                var image = Assert.IsType<Image>(window.FindName("PinnedImage"));
                Assert.Equal(BitmapScalingMode.Linear, RenderOptions.GetBitmapScalingMode(image));

                DesktopTestThread.Until(() => !window.IsZoomAnimating);
                sw.Stop();

                Assert.Equal(window.TargetZoom, window.CurrentZoom, precision: 4);
                Assert.Equal(BitmapScalingMode.HighQuality, RenderOptions.GetBitmapScalingMode(image));
                Assert.True(NonActivatingWindowBehavior.TryGetPhysicalBounds(hwnd, out var zoomedBounds));
                Assert.True(zoomedBounds.Width > startBounds.Width * 1.5);
                Assert.True(anchor.X >= zoomedBounds.Left && anchor.X < zoomedBounds.Right);
                Assert.True(anchor.Y >= zoomedBounds.Top && anchor.Y < zoomedBounds.Bottom);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Smooth zoom took too long: {sw.Elapsed.TotalMilliseconds:F0} ms");

                // Reset size smoothly returns to 100%.
                window.ApplyZoom(1.0, animate: true, cursorPoint: null);
                DesktopTestThread.Until(() => !window.IsZoomAnimating);
                Assert.Equal(1.0, window.CurrentZoom, precision: 4);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static bool HasAnyBitmapEffect(DependencyObject root)
    {
        if (root is UIElement { Effect: DropShadowEffect or BlurEffect })
        {
            return true;
        }

        if (root is ContentControl { Content: DependencyObject content } && HasAnyBitmapEffect(content))
        {
            return true;
        }

        if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (HasAnyBitmapEffect(child))
                {
                    return true;
                }
            }
        }

        if (root is Decorator { Child: { } decoratorChild } && HasAnyBitmapEffect(decoratorChild))
        {
            return true;
        }

        return false;
    }
}
