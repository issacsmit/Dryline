using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Media;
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
    public void InitialBoundsCascadeBy24DipAndWrapCleanlyInsideWorkArea()
    {
        var monitor = new MonitorInfo(
            DeviceName: "TEST",
            Bounds: new PixelRect(0, 0, 1920, 1080),
            WorkArea: new PixelRect(0, 0, 1920, 1040),
            DpiScaleX: 1.5,
            DpiScaleY: 1.5,
            IsPrimary: true);

        var first = HoldWindow.ComputeInitialPhysicalBounds(400, 300, monitor, cascadeIndex: 0);
        var second = HoldWindow.ComputeInitialPhysicalBounds(400, 300, monitor, cascadeIndex: 1);
        var third = HoldWindow.ComputeInitialPhysicalBounds(400, 300, monitor, cascadeIndex: 2);
        var wrapped = HoldWindow.ComputeInitialPhysicalBounds(400, 300, monitor, cascadeIndex: HoldWindow.CascadeWrapCount);

        var expectedStepPx = (int)Math.Round(HoldWindow.CascadeOffsetDip * 1.5);
        Assert.Equal(expectedStepPx, second.Left - first.Left);
        Assert.Equal(expectedStepPx, second.Top - first.Top);
        Assert.Equal(expectedStepPx * 2, third.Left - first.Left);
        Assert.Equal(expectedStepPx * 2, third.Top - first.Top);
        Assert.Equal(first, wrapped);

        // Large cascade index still stays within monitor WorkArea bounds.
        var seventh = HoldWindow.ComputeInitialPhysicalBounds(400, 300, monitor, cascadeIndex: 7);
        Assert.True(seventh.Left >= monitor.WorkArea.Left);
        Assert.True(seventh.Top >= monitor.WorkArea.Top);
        Assert.True(seventh.Right <= monitor.WorkArea.Right);
        Assert.True(seventh.Bottom <= monitor.WorkArea.Bottom);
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

        Assert.Equal((int)Math.Round((600 + HoldWindow.FrameChromeWidthDip) * 1.5), initial.Width);
        Assert.Equal((int)Math.Round((400 + HoldWindow.FrameChromeHeightDip) * 1.5), initial.Height);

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

        Assert.Equal((int)Math.Round((600 * 1.8 + HoldWindow.FrameChromeWidthDip) * 1.5), zoomedIn.Width);
        Assert.Equal((int)Math.Round((400 * 1.8 + HoldWindow.FrameChromeHeightDip) * 1.5), zoomedIn.Height);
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

        Assert.Equal((int)Math.Round((600 * 0.4 + HoldWindow.FrameChromeWidthDip) * 1.5), zoomedOut.Width);
        Assert.Equal((int)Math.Round((400 * 0.4 + HoldWindow.FrameChromeHeightDip) * 1.5), zoomedOut.Height);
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
        Assert.InRange(frames, 4, 20);
    }

    [Fact]
    public void LiveHoldWindowUsesAtomicLayeredSurfaceForSmoothWheelZoomAndOpacity()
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

            var first = new HoldWindow(bitmap, monitor, cascadeIndex: 0);
            var second = new HoldWindow(bitmap, monitor, cascadeIndex: 1);
            try
            {
                first.Show();
                second.Show();
                DesktopTestThread.Until(() => first.SurfaceHandle != nint.Zero && second.SurfaceHandle != nint.Zero);

                var hwnd = first.SurfaceHandle;
                Assert.True(NonActivatingWindowBehavior.TryGetPhysicalBounds(hwnd, out var startBounds));
                Assert.True(NonActivatingWindowBehavior.TryGetPhysicalBounds(second.SurfaceHandle, out var secondBounds));
                Assert.Equal(24, secondBounds.Left - startBounds.Left);
                Assert.Equal(24, secondBounds.Top - startBounds.Top);

                // Ctrl+Wheel updates layered opacity atomically without resizing.
                first.HandleMouseWheelDelta(-480, ModifierKeys.Control);
                Assert.InRange(first.WindowOpacity, 0.65, 0.72);
                first.ApplyOpacity(1.0);
                Assert.Equal(1.0, first.WindowOpacity);

                // Rapid burst of wheel zooms responds immediately on tick 1 and converges smoothly via atomic UpdateLayeredWindow.
                var anchor = new PixelPoint(
                    startBounds.Left + (int)(startBounds.Width * 0.75),
                    startBounds.Top + (int)(startBounds.Height * 0.3));

                var sw = Stopwatch.StartNew();
                for (var i = 0; i < 5; i++)
                {
                    first.HandleMouseWheelDelta(120, ModifierKeys.None, anchor);
                }

                Assert.True(first.IsZoomAnimating);
                Assert.True(first.CurrentZoom > 1.0);
                DesktopTestThread.Until(() => !first.IsZoomAnimating);
                sw.Stop();

                Assert.Equal(first.TargetZoom, first.CurrentZoom, precision: 4);
                Assert.True(NonActivatingWindowBehavior.TryGetPhysicalBounds(hwnd, out var zoomedBounds));
                Assert.Equal(first.CurrentPhysicalBounds, zoomedBounds);
                Assert.True(zoomedBounds.Width > startBounds.Width * 1.5);
                Assert.True(anchor.X >= zoomedBounds.Left && anchor.X < zoomedBounds.Right);
                Assert.True(anchor.Y >= zoomedBounds.Top && anchor.Y < zoomedBounds.Bottom);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5), $"Smooth atomic zoom took too long: {sw.Elapsed.TotalMilliseconds:F0} ms");

                // Reset size smoothly returns to 100%.
                first.ApplyZoom(1.0, animate: true, cursorPoint: null);
                DesktopTestThread.Until(() => !first.IsZoomAnimating);
                Assert.Equal(1.0, first.CurrentZoom, precision: 4);
            }
            finally
            {
                second.Close();
                first.Close();
            }

            Assert.Equal(nint.Zero, first.SurfaceHandle);
            Assert.Equal(nint.Zero, second.SurfaceHandle);
        });
    }
}
