using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Platform.Interop;
using Microsoft.Win32;

namespace Dryline.Platform.Tray;

/// <summary>
/// Renders a crisp, minimalist vector Dryline clothesline icon into a native Win32 HICON,
/// adapting automatically to Windows 11 light or dark taskbar themes.
/// </summary>
public static class DrylineIconFactory
{
    public static bool IsLightTaskbar()
    {
        return ReadPersonalizeLightFlag("SystemUsesLightTheme", defaultValue: false);
    }

    public static bool IsLightAppTheme()
    {
        return ReadPersonalizeLightFlag("AppsUseLightTheme", defaultValue: false);
    }

    private static bool ReadPersonalizeLightFlag(string valueName, bool defaultValue)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            var val = key?.GetValue(valueName);
            return val is int i ? i == 1 : defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    public static nint CreateTrayIconHandle(int sizePx = 32, bool? forceLightTaskbar = null)
    {
        var lightTaskbar = forceLightTaskbar ?? IsLightTaskbar();
        var inkColor = lightTaskbar
            ? Color.FromRgb(0x1C, 0x20, 0x28)
            : Color.FromRgb(0xF3, 0xF5, 0xFA);

        var accentFill = lightTaskbar
            ? Color.FromArgb(0x28, 0x1C, 0x20, 0x28)
            : Color.FromArgb(0x38, 0xF3, 0xF5, 0xFA);

        var rtb = RenderIconBitmap(sizePx, inkColor, accentFill);
        return CreateIconFromBitmap(rtb);
    }

    public static void DestroyIconHandle(nint hIcon)
    {
        if (hIcon != nint.Zero)
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public static RenderTargetBitmap RenderIconBitmap(int sizePx, Color inkColor, Color fillColor)
    {
        var visual = new DrawingVisual();
        var scale = sizePx / 32.0;

        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(scale, scale));

            var inkBrush = new SolidColorBrush(inkColor);
            inkBrush.Freeze();

            var ropePen = new Pen(inkBrush, 2.6)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            ropePen.Freeze();

            var cardPen = new Pen(inkBrush, 2.4)
            {
                LineJoin = PenLineJoin.Round
            };
            cardPen.Freeze();

            var cardFill = new SolidColorBrush(fillColor);
            cardFill.Freeze();

            // Clean catenary clothesline cord (passes through y=10.25 at x=16)
            var ropeFigure = new PathFigure { StartPoint = new Point(2.5, 7.5) };
            ropeFigure.Segments.Add(new QuadraticBezierSegment(new Point(16.0, 13.0), new Point(29.5, 7.5), true));
            var ropeGeo = new PathGeometry();
            ropeGeo.Figures.Add(ropeFigure);
            ropeGeo.Freeze();
            dc.DrawGeometry(null, ropePen, ropeGeo);

            // Single bold pegged card tilted subtly around the rope hinge (16, 10.25) for crisp 16px legibility
            dc.PushTransform(new RotateTransform(-3.0, 16.0, 10.25));
            dc.DrawRoundedRectangle(cardFill, cardPen, new Rect(6.5, 12.2, 19.0, 16.2), 3.8, 3.8);
            dc.DrawRoundedRectangle(inkBrush, null, new Rect(13.2, 5.2, 5.6, 8.4), 2.2, 2.2);
            dc.Pop();

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(sizePx, sizePx, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static nint CreateIconFromBitmap(BitmapSource bitmap)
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
            bV5Height = -height, // Top-down DIB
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
                fIcon = true,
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
}
