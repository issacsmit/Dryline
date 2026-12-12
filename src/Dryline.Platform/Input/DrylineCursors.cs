using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Platform.Interop;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Dryline.Platform.Input;

/// <summary>
/// Synthesizes DPI-accurate native Windows OpenHand (open palm) and ClosedHand (gripping fist)
/// cursors sized to match Windows's real physical cursor metrics (e.g. 48x48 at 150% DPI, 64x64 at 200% DPI),
/// because Windows ships no built-in openHand / closedHand system cursor.
/// </summary>
public static class DrylineCursors
{
    private static readonly Lazy<int> LazyCursorPixelSize = new(ResolveSystemCursorPixelSize);
    private static readonly Lazy<Cursor?> LazyOpenHand = new(() => CreateCursor(closed: false));
    private static readonly Lazy<Cursor?> LazyClosedHand = new(() => CreateCursor(closed: true));

    public static int CursorPixelSize => LazyCursorPixelSize.Value;
    public static Cursor OpenHand => LazyOpenHand.Value ?? Cursors.Hand;
    public static Cursor ClosedHand => LazyClosedHand.Value ?? Cursors.SizeAll;

    public static bool VerifyCursorsCanBeCreated() =>
        LazyOpenHand.Value is not null && LazyClosedHand.Value is not null;

    private static int ResolveSystemCursorPixelSize()
    {
        var smSize = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXCURSOR);
        var dpi = NativeMethods.GetDpiForSystem();
        var dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;

        var baseSize = 32;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors", writable: false);
            if (key?.GetValue("CursorBaseSize") is int regSize && regSize >= 32 && regSize <= 256)
            {
                baseSize = regSize;
            }
        }
        catch
        {
            // Fall back to standard 32px base cursor size.
        }

        var scaledSize = (int)Math.Round(baseSize * dpiScale);
        return Math.Clamp(Math.Max(smSize, scaledSize), 32, 128);
    }

    private static Cursor? CreateCursor(bool closed)
    {
        var size = CursorPixelSize;
        // Design space is 32x32 (Windows CursorBaseSize = 32), sized to match native IDC_HAND's exact optical footprint
        // (~25x32 physical px at 150% DPI) with the same crisp pure-white fill and thin black outline as Windows Aero cursors.
        var scale = size / 32.0;
        var visual = new DrawingVisual();

        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));

            var fill = Brushes.White;
            var outlinePen = new Pen(Brushes.Black, 0.95)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            outlinePen.Freeze();

            var creasePen = new Pen(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x12)), 0.82)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            creasePen.Freeze();

            if (!closed)
            {
                // Native-proportioned open palm (openHand) aligned with Windows IDC_HAND optical scale
                var palmGeo = StreamGeometryFrom(ctx =>
                {
                    ctx.BeginFigure(new Point(11.3, 19.6), true, true);
                    // Thumb extending naturally left-upward (matching Windows IDC_HAND angle)
                    ctx.LineTo(new Point(7.9, 16.0), true, true);
                    ctx.BezierTo(new Point(6.6, 14.6), new Point(8.3, 12.7), new Point(9.9, 13.8), true, true);
                    ctx.LineTo(new Point(11.6, 15.3), true, true);
                    // Index finger
                    ctx.LineTo(new Point(11.6, 8.2), true, true);
                    ctx.BezierTo(new Point(11.6, 6.5), new Point(14.2, 6.5), new Point(14.3, 8.2), true, true);
                    ctx.LineTo(new Point(14.4, 13.5), true, true);
                    // Middle finger (tallest)
                    ctx.LineTo(new Point(14.6, 6.6), true, true);
                    ctx.BezierTo(new Point(14.7, 4.9), new Point(17.3, 4.9), new Point(17.4, 6.6), true, true);
                    ctx.LineTo(new Point(17.4, 13.3), true, true);
                    // Ring finger
                    ctx.LineTo(new Point(17.8, 7.8), true, true);
                    ctx.BezierTo(new Point(17.9, 6.1), new Point(20.5, 6.2), new Point(20.5, 8.0), true, true);
                    ctx.LineTo(new Point(20.3, 14.0), true, true);
                    // Pinky finger
                    ctx.LineTo(new Point(20.9, 10.6), true, true);
                    ctx.BezierTo(new Point(21.1, 9.1), new Point(23.5, 9.4), new Point(23.3, 11.1), true, true);
                    ctx.LineTo(new Point(22.6, 18.8), true, true);
                    // Smooth rounded palm base matching IDC_HAND proportions
                    ctx.BezierTo(new Point(22.2, 23.3), new Point(19.9, 25.4), new Point(16.4, 25.4), true, true);
                    ctx.BezierTo(new Point(13.3, 25.4), new Point(12.2, 22.4), new Point(11.3, 19.6), true, true);
                });

                dc.DrawGeometry(fill, outlinePen, palmGeo);
                dc.DrawLine(creasePen, new Point(14.4, 13.5), new Point(14.4, 15.8));
                dc.DrawLine(creasePen, new Point(17.4, 13.3), new Point(17.4, 15.7));
                dc.DrawLine(creasePen, new Point(20.3, 14.0), new Point(20.2, 16.0));
            }
            else
            {
                // Native-proportioned gripping fist (closedHand) matching OpenHand palm width
                var fistGeo = StreamGeometryFrom(ctx =>
                {
                    ctx.BeginFigure(new Point(10.8, 19.4), true, true);
                    // Curled thumb gripping along left side
                    ctx.BezierTo(new Point(8.6, 17.3), new Point(8.8, 13.9), new Point(11.2, 13.4), true, true);
                    ctx.LineTo(new Point(11.7, 12.2), true, true);
                    // Knuckle 1
                    ctx.BezierTo(new Point(11.8, 10.4), new Point(14.6, 10.4), new Point(14.7, 12.2), true, true);
                    // Knuckle 2
                    ctx.BezierTo(new Point(14.8, 10.1), new Point(17.7, 10.1), new Point(17.8, 12.1), true, true);
                    // Knuckle 3
                    ctx.BezierTo(new Point(18.0, 10.4), new Point(20.7, 10.5), new Point(20.7, 12.4), true, true);
                    // Knuckle 4
                    ctx.BezierTo(new Point(20.9, 11.1), new Point(23.4, 11.5), new Point(23.3, 13.5), true, true);
                    ctx.LineTo(new Point(22.7, 19.0), true, true);
                    // Rounded palm base
                    ctx.BezierTo(new Point(22.2, 23.2), new Point(19.8, 25.1), new Point(16.5, 25.1), true, true);
                    ctx.BezierTo(new Point(13.2, 25.1), new Point(11.8, 22.3), new Point(10.8, 19.4), true, true);
                });

                dc.DrawGeometry(fill, outlinePen, fistGeo);
                dc.DrawLine(creasePen, new Point(14.7, 12.2), new Point(14.7, 16.4));
                dc.DrawLine(creasePen, new Point(17.8, 12.1), new Point(17.7, 16.4));
                dc.DrawLine(creasePen, new Point(20.7, 12.4), new Point(20.6, 16.4));
                dc.DrawLine(creasePen, new Point(11.2, 13.8), new Point(12.6, 17.8));
            }

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        var hotspotX = (int)Math.Round(16.0 * scale);
        var hotspotY = (int)Math.Round((closed ? 15.8 : 14.5) * scale);
        var hCursor = CreateCursorHandleFromBitmap(rtb, hotspotX, hotspotY);
        if (hCursor == nint.Zero)
        {
            return null;
        }

        return CursorInteropHelper.Create(new SafeCursorHandle(hCursor));
    }

    private static StreamGeometry StreamGeometryFrom(Action<StreamGeometryContext> build)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            build(ctx);
        }
        geo.Freeze();
        return geo;
    }

    private static nint CreateCursorHandleFromBitmap(BitmapSource bitmap, int hotspotX, int hotspotY)
    {
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);

        var header = new NativeMethods.BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<NativeMethods.BITMAPV5HEADER>(),
            bV5Width = width,
            bV5Height = -height,
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = NativeMethods.BI_BITFIELDS,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };

        var screenDc = NativeMethods.GetDC(nint.Zero);
        var colorBmp = nint.Zero;
        var maskBmp = nint.Zero;

        try
        {
            colorBmp = NativeMethods.CreateDIBSection(screenDc, ref header, NativeMethods.DIB_RGB_COLORS, out var bitsPtr, nint.Zero, 0);
            if (colorBmp == nint.Zero || bitsPtr == nint.Zero)
            {
                return nint.Zero;
            }

            Marshal.Copy(pixels, 0, bitsPtr, pixels.Length);
            maskBmp = NativeMethods.CreateBitmap(width, height, 1, 1, nint.Zero);

            var iconInfo = new NativeMethods.ICONINFO
            {
                fIcon = false,
                xHotspot = hotspotX,
                yHotspot = hotspotY,
                hbmColor = colorBmp,
                hbmMask = maskBmp
            };

            return NativeMethods.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (maskBmp != nint.Zero) NativeMethods.DeleteObject(maskBmp);
            if (colorBmp != nint.Zero) NativeMethods.DeleteObject(colorBmp);
            if (screenDc != nint.Zero) NativeMethods.ReleaseDC(nint.Zero, screenDc);
        }
    }

    private sealed class SafeCursorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeCursorHandle(nint handle) : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle() => NativeMethods.DestroyIcon(handle);
    }
}
