using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Capture;

public sealed class GdiScreenCaptureService : IScreenCaptureService
{
    public CapturedImage CaptureMonitor(MonitorInfo monitor) => CaptureRect(monitor.Bounds);

    public BitmapSource CaptureRectBitmap(PixelRect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), "Capture rectangle must have positive width and height.");
        }

        var screenDc = NativeMethods.GetDC(nint.Zero);
        if (screenDc == nint.Zero)
        {
            throw new InvalidOperationException("Failed to acquire screen device context.");
        }
        try
        {
            // WPF's transparent clothesline and floating cards are layered windows.
            return CopyPixels(screenDc, rect, includeLayeredWindows: true);
        }
        finally
        {
            NativeMethods.ReleaseDC(nint.Zero, screenDc);
        }
    }

    internal static BitmapSource CopyPixels(nint screenDc, PixelRect rect, bool includeLayeredWindows = false)
    {
        var memDc = nint.Zero;
        var hBitmap = nint.Zero;
        var prevObj = nint.Zero;

        try
        {
            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == nint.Zero)
            {
                throw new InvalidOperationException("Failed to create compatible DC.");
            }

            hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, rect.Width, rect.Height);
            if (hBitmap == nint.Zero)
            {
                throw new InvalidOperationException("Failed to create compatible bitmap.");
            }

            prevObj = NativeMethods.SelectObject(memDc, hBitmap);
            if (prevObj == nint.Zero)
            {
                throw new InvalidOperationException("Could not select the capture bitmap.");
            }
            var copied = NativeMethods.BitBlt(
                memDc,
                0,
                0,
                rect.Width,
                rect.Height,
                screenDc,
                rect.Left,
                rect.Top,
                NativeMethods.SRCCOPY | (includeLayeredWindows ? NativeMethods.CAPTUREBLT : 0));

            if (!copied)
            {
                throw new InvalidOperationException("BitBlt screen capture failed.");
            }

            var bitmapSource = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                nint.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            bitmapSource.Freeze();
            return bitmapSource;
        }
        finally
        {
            if (prevObj != nint.Zero && memDc != nint.Zero)
            {
                NativeMethods.SelectObject(memDc, prevObj);
            }
            if (hBitmap != nint.Zero)
            {
                NativeMethods.DeleteObject(hBitmap);
            }
            if (memDc != nint.Zero)
            {
                NativeMethods.DeleteDC(memDc);
            }
        }
    }

    public static CapturedImage EncodeBitmapSource(BitmapSource bitmapSource)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmapSource));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        var pngBytes = ms.ToArray();

        return new CapturedImage(
            pngBytes,
            bitmapSource.PixelWidth,
            bitmapSource.PixelHeight,
            Convert.ToHexString(SHA256.HashData(pngBytes)));
    }

    public CapturedImage CaptureRect(PixelRect rect)
    {
        var bitmapSource = CaptureRectBitmap(rect);
        return EncodeBitmapSource(bitmapSource);
    }
}
