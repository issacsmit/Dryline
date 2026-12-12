using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Windowing;

/// <summary>
/// Pure Win32 WS_EX_LAYERED floating image window backed by atomic UpdateLayeredWindow.
/// Updates screen position (ptDst), size (psize), pixels (hdcSrc), and uniform opacity (SourceConstantAlpha)
/// in a single DWM transaction — completely eliminating WPF's SetWindowPos vs render-thread jitter during wheel zoom.
/// </summary>
public sealed class LayeredHoldSurface : IDisposable
{
    public const double ShadowHorizontalPadDip = 12.0;
    public const double ShadowTopPadDip = 10.0;
    public const double ShadowBottomPadDip = 14.0;
    public const double FrameChromeWidthDip = ShadowHorizontalPadDip * 2.0;
    public const double FrameChromeHeightDip = ShadowTopPadDip + ShadowBottomPadDip;

    private const string WindowClassName = "DrylineLayeredHoldSurface";
    private const int ShadowSpriteSize = 64;
    private const int ShadowCornerSource = 28; // 20px outer shadow + 8px inner corner radius
    private const int ShadowMidSource = 8;

    private static readonly NativeMethods.WndProc s_wndProc = StaticWndProc;
    private static readonly Dictionary<nint, LayeredHoldSurface> s_instances = new();
    private static bool s_classRegistered;

    private readonly BitmapSource _originalImage;
    private readonly nint _srcDc;
    private readonly nint _srcBmp;
    private readonly nint _srcOldBmp;
    private readonly int _srcW;
    private readonly int _srcH;

    private readonly nint _shadowDc;
    private readonly nint _shadowBmp;
    private readonly nint _shadowOldBmp;

    private nint _closeDc;
    private nint _closeBmp;
    private nint _closeOldBmp;
    private int _closeSizePx;
    private double _closeSpriteDpi;

    private nint _dstDc;
    private nint _dstBmp;
    private nint _dstOldBmp;
    private nint _dstBits;
    private int _dstCapW;
    private int _dstCapH;
    private nint _hqDc;
    private nint _hqBmp;
    private nint _hqOldBmp;
    private int _hqW;
    private int _hqH;
    private uint[] _cornerBackup = Array.Empty<uint>();

    private nint _hwnd;
    private PixelRect _bounds;
    private double _dpiScale;
    private double _opacity = 1.0;
    private double _closeOpacity;
    private PixelRect _closeHitRectLocal;

    private bool _trackingMouse;
    private bool _isHovering;
    private bool _isDragging;
    private bool _pressingClose;
    private PixelPoint _dragStartCursor;
    private PixelPoint _dragStartWindow;
    private bool _disposed;

    public nint Handle => _hwnd;
    public PixelRect Bounds => _bounds;
    public double DpiScale => _dpiScale;
    public double Opacity => _opacity;
    public bool IsDragging => _isDragging;
    public bool IsHovering => _isHovering;

    public event Action<int, bool, PixelPoint>? WheelScrolled;
    public event Action<bool>? HoverChanged;
    public event Action? DragStarted;
    public event Action<PixelPoint>? ContextMenuRequested;
    public event Action? CopyRequested;
    public event Action? CloseRequested;

    public LayeredHoldSurface(BitmapSource image, int maxSourcePixels, double initialDpiScale)
    {
        ArgumentNullException.ThrowIfNull(image);
        _originalImage = image;
        _dpiScale = Math.Max(0.5, initialDpiScale);

        (_srcDc, _srcBmp, _srcOldBmp, _srcW, _srcH) = BuildSourceDib(image, Math.Clamp(maxSourcePixels, 512, 4096));
        (_shadowDc, _shadowBmp, _shadowOldBmp) = BuildGaussianShadowSprite();
        EnsureCloseSprite(_dpiScale);
    }

    public void Show(PixelRect initialBounds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_hwnd != nint.Zero)
        {
            return;
        }

        EnsureWindowClassRegistered();
        var hInstance = NativeMethods.GetModuleHandleW(null);
        const uint exStyle = (uint)(NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW);
        _hwnd = NativeMethods.CreateWindowExW(
            exStyle,
            WindowClassName,
            "Dryline Hold",
            NativeMethods.WS_POPUP,
            initialBounds.Left,
            initialBounds.Top,
            Math.Max(1, initialBounds.Width),
            Math.Max(1, initialBounds.Height),
            nint.Zero,
            nint.Zero,
            hInstance,
            nint.Zero);

        if (_hwnd == nint.Zero)
        {
            throw new InvalidOperationException($"CreateWindowExW failed with Win32 error {Marshal.GetLastWin32Error()}.");
        }

        s_instances[_hwnd] = this;
        RefreshDpiFromWindow();
        RenderAndCommit(initialBounds, highQuality: true, closeOpacity: _closeOpacity);
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
    }

    public void Present(PixelRect nextBounds, bool highQuality, double closeOpacity)
    {
        if (_disposed || _hwnd == nint.Zero)
        {
            _bounds = nextBounds;
            _closeOpacity = Math.Clamp(closeOpacity, 0.0, 1.0);
            return;
        }

        RenderAndCommit(nextBounds, highQuality, Math.Clamp(closeOpacity, 0.0, 1.0));
    }

    public void SetCloseOverlayOpacity(double closeOpacity, bool highQuality = true)
    {
        var clamped = Math.Clamp(closeOpacity, 0.0, 1.0);
        if (Math.Abs(clamped - _closeOpacity) < 0.002)
        {
            return;
        }

        _closeOpacity = clamped;
        if (_disposed || _hwnd == nint.Zero || _bounds.Width <= 0 || _bounds.Height <= 0)
        {
            return;
        }

        RenderAndCommit(_bounds, highQuality, _closeOpacity);
    }

    public void SetOpacity(double nextOpacity)
    {
        var clamped = Math.Clamp(nextOpacity, 0.25, 1.0);
        if (Math.Abs(clamped - _opacity) < 0.001)
        {
            return;
        }

        _opacity = clamped;
        if (_disposed || _hwnd == nint.Zero)
        {
            return;
        }

        var blend = MakeWindowBlend(_opacity);
        NativeMethods.UpdateLayeredWindowOpacity(
            _hwnd,
            nint.Zero,
            nint.Zero,
            nint.Zero,
            nint.Zero,
            nint.Zero,
            0,
            ref blend,
            NativeMethods.ULW_ALPHA);
    }

    public void MoveTo(int physicalX, int physicalY)
    {
        if (_bounds.Left == physicalX && _bounds.Top == physicalY)
        {
            return;
        }

        _bounds = new PixelRect(physicalX, physicalY, _bounds.Width, _bounds.Height);
        if (_disposed || _hwnd == nint.Zero)
        {
            return;
        }

        var pt = new NativeMethods.POINT { X = physicalX, Y = physicalY };
        NativeMethods.UpdateLayeredWindowPosition(
            _hwnd,
            nint.Zero,
            ref pt,
            nint.Zero,
            nint.Zero,
            nint.Zero,
            0,
            nint.Zero,
            0);
    }

    public void RefreshDpiFromWindow()
    {
        if (_hwnd == nint.Zero)
        {
            return;
        }

        var dpi = NativeMethods.GetDpiForWindow(_hwnd);
        if (dpi > 0)
        {
            var scale = dpi / 96.0;
            if (Math.Abs(scale - _dpiScale) > 0.001)
            {
                _dpiScale = scale;
                EnsureCloseSprite(_dpiScale);
            }
        }
    }

    private void RenderAndCommit(PixelRect targetBounds, bool highQuality, double closeOpacity)
    {
        var w = Math.Max(48, targetBounds.Width);
        var h = Math.Max(48, targetBounds.Height);
        EnsureDestinationDib(w, h);
        EnsureCloseSprite(_dpiScale);

        var padL = (int)Math.Round(ShadowHorizontalPadDip * _dpiScale);
        var padR = padL;
        var padT = (int)Math.Round(ShadowTopPadDip * _dpiScale);
        var padB = (int)Math.Round(ShadowBottomPadDip * _dpiScale);

        var imgX = padL;
        var imgY = padT;
        var imgW = Math.Max(1, w - padL - padR);
        var imgH = Math.Max(1, h - padT - padB);
        var radius = Math.Clamp((int)Math.Round(8.0 * _dpiScale), 4, Math.Max(4, Math.Min(imgW, imgH) / 3));

        var closeMargin = Math.Max(4, (int)Math.Round(8.0 * _dpiScale));
        var closeX = Math.Max(imgX, imgX + imgW - closeMargin - _closeSizePx);
        var closeY = imgY + closeMargin;
        _closeHitRectLocal = new PixelRect(closeX, closeY, _closeSizePx, _closeSizePx);

        ClearActiveDestinationRect(w, h);
        DrawNineSliceShadow(w, h, padL, padT, padR, padB, radius);

        SaveShadowCorners(imgX, imgY, imgW, imgH, radius);
        DrawCardImage(imgX, imgY, imgW, imgH, highQuality);
        ApplyRoundedCornersAndGlassRim(imgX, imgY, imgW, imgH, radius);

        if (closeOpacity > 0.005 && _closeDc != nint.Zero)
        {
            var closeBlend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = (byte)Math.Round(closeOpacity * 255.0),
                AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };
            NativeMethods.AlphaBlend(
                _dstDc,
                closeX,
                closeY,
                _closeSizePx,
                _closeSizePx,
                _closeDc,
                0,
                0,
                _closeSizePx,
                _closeSizePx,
                closeBlend);
        }

        _bounds = new PixelRect(targetBounds.Left, targetBounds.Top, w, h);
        _closeOpacity = closeOpacity;

        var ptDst = new NativeMethods.POINT { X = _bounds.Left, Y = _bounds.Top };
        var size = new NativeMethods.SIZE { cx = w, cy = h };
        var ptSrc = new NativeMethods.POINT { X = 0, Y = 0 };
        var windowBlend = MakeWindowBlend(_opacity);

        NativeMethods.UpdateLayeredWindow(
            _hwnd,
            nint.Zero,
            ref ptDst,
            ref size,
            _dstDc,
            ref ptSrc,
            0,
            ref windowBlend,
            NativeMethods.ULW_ALPHA);
    }

    private unsafe void ClearActiveDestinationRect(int w, int h)
    {
        var basePtr = (byte*)_dstBits;
        var strideBytes = (long)_dstCapW * 4;
        var rowBytes = (uint)(w * 4);
        for (var y = 0; y < h; y++)
        {
            Unsafe.InitBlockUnaligned(basePtr + y * strideBytes, 0, rowBytes);
        }
    }

    private void DrawNineSliceShadow(int w, int h, int padL, int padT, int padR, int padB, int radius)
    {
        var leftSlice = padL + radius;
        var rightSlice = padR + radius;
        var topSlice = padT + radius;
        var bottomSlice = padB + radius;
        var midW = Math.Max(0, w - leftSlice - rightSlice);
        var midH = Math.Max(0, h - topSlice - bottomSlice);
        var blend = MakeWindowBlend(1.0);

        const int c = ShadowCornerSource;
        const int m = ShadowMidSource;
        const int r0 = ShadowSpriteSize - ShadowCornerSource;

        // 4 corners
        NativeMethods.AlphaBlend(_dstDc, 0, 0, leftSlice, topSlice, _shadowDc, 0, 0, c, c, blend);
        NativeMethods.AlphaBlend(_dstDc, w - rightSlice, 0, rightSlice, topSlice, _shadowDc, r0, 0, c, c, blend);
        NativeMethods.AlphaBlend(_dstDc, 0, h - bottomSlice, leftSlice, bottomSlice, _shadowDc, 0, r0, c, c, blend);
        NativeMethods.AlphaBlend(_dstDc, w - rightSlice, h - bottomSlice, rightSlice, bottomSlice, _shadowDc, r0, r0, c, c, blend);

        // 4 stretchable edges
        if (midW > 0)
        {
            NativeMethods.AlphaBlend(_dstDc, leftSlice, 0, midW, topSlice, _shadowDc, c, 0, m, c, blend);
            NativeMethods.AlphaBlend(_dstDc, leftSlice, h - bottomSlice, midW, bottomSlice, _shadowDc, c, r0, m, c, blend);
        }

        if (midH > 0)
        {
            NativeMethods.AlphaBlend(_dstDc, 0, topSlice, leftSlice, midH, _shadowDc, 0, c, c, m, blend);
            NativeMethods.AlphaBlend(_dstDc, w - rightSlice, topSlice, rightSlice, midH, _shadowDc, r0, c, c, m, blend);
        }
    }

    private unsafe void SaveShadowCorners(int imgX, int imgY, int imgW, int imgH, int r)
    {
        var needed = 4 * r * r;
        if (_cornerBackup.Length < needed)
        {
            _cornerBackup = new uint[needed];
        }

        var pixels = (uint*)_dstBits;
        var stride = _dstCapW;
        var rightBase = imgX + imgW - r;
        var bottomBase = imgY + imgH - r;
        var idx = 0;

        for (var y = 0; y < r; y++)
        {
            var topRow = (imgY + y) * stride;
            var botRow = (bottomBase + y) * stride;
            for (var x = 0; x < r; x++)
            {
                _cornerBackup[idx++] = pixels[topRow + imgX + x];
                _cornerBackup[idx++] = pixels[topRow + rightBase + x];
                _cornerBackup[idx++] = pixels[botRow + imgX + x];
                _cornerBackup[idx++] = pixels[botRow + rightBase + x];
            }
        }
    }

    private void DrawCardImage(int imgX, int imgY, int imgW, int imgH, bool highQuality)
    {
        var blend = MakeWindowBlend(1.0);
        if (!highQuality || (imgW == _srcW && imgH == _srcH))
        {
            NativeMethods.AlphaBlend(_dstDc, imgX, imgY, imgW, imgH, _srcDc, 0, 0, _srcW, _srcH, blend);
            return;
        }

        if (_hqDc == nint.Zero || _hqW != imgW || _hqH != imgH)
        {
            ReleaseHighQualityCache();

            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(s_cardBackBrush, null, new Rect(0, 0, imgW, imgH));
                dc.DrawImage(_originalImage, new Rect(0, 0, imgW, imgH));
            }

            var rtb = new RenderTargetBitmap(imgW, imgH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);

            _hqDc = NativeMethods.CreateCompatibleDC(nint.Zero);
            _hqBmp = CreateTopDownDib(_hqDc, imgW, imgH, out var hqBits);
            _hqOldBmp = NativeMethods.SelectObject(_hqDc, _hqBmp);
            var hqStride = imgW * 4;
            rtb.CopyPixels(new Int32Rect(0, 0, imgW, imgH), hqBits, hqStride * imgH, hqStride);
            _hqW = imgW;
            _hqH = imgH;
        }

        NativeMethods.AlphaBlend(_dstDc, imgX, imgY, imgW, imgH, _hqDc, 0, 0, imgW, imgH, blend);
    }

    private void ReleaseHighQualityCache()
    {
        if (_hqDc != nint.Zero)
        {
            if (_hqOldBmp != nint.Zero) NativeMethods.SelectObject(_hqDc, _hqOldBmp);
            if (_hqBmp != nint.Zero) NativeMethods.DeleteObject(_hqBmp);
            NativeMethods.DeleteDC(_hqDc);
        }

        _hqDc = nint.Zero;
        _hqBmp = nint.Zero;
        _hqOldBmp = nint.Zero;
        _hqW = 0;
        _hqH = 0;
    }

    private unsafe void ApplyRoundedCornersAndGlassRim(int imgX, int imgY, int imgW, int imgH, int r)
    {
        var pixels = (uint*)_dstBits;
        var stride = _dstCapW;
        var rightBase = imgX + imgW - r;
        var bottomBase = imgY + imgH - r;
        var outerR = (double)r;
        var idx = 0;

        for (var y = 0; y < r; y++)
        {
            var topRow = (imgY + y) * stride;
            var botRow = (bottomBase + y) * stride;
            var dyTop = r - (y + 0.5);
            var dyBot = y + 0.5;
            for (var x = 0; x < r; x++)
            {
                var shTL = _cornerBackup[idx++];
                var shTR = _cornerBackup[idx++];
                var shBL = _cornerBackup[idx++];
                var shBR = _cornerBackup[idx++];

                var dxLeft = r - (x + 0.5);
                var dxRight = x + 0.5;

                BlendCornerPixel(ref pixels[topRow + imgX + x], shTL, dxLeft, dyTop, outerR);
                BlendCornerPixel(ref pixels[topRow + rightBase + x], shTR, dxRight, dyTop, outerR);
                BlendCornerPixel(ref pixels[botRow + imgX + x], shBL, dxLeft, dyBot, outerR);
                BlendCornerPixel(ref pixels[botRow + rightBase + x], shBR, dxRight, dyBot, outerR);
            }
        }

        // Crisp subtle 1px translucent white rim along the 4 straight edges between corners.
        const int rimAlpha = 74;
        var topEdgeRow = imgY * stride;
        var botEdgeRow = (imgY + imgH - 1) * stride;
        for (var x = imgX + r; x < imgX + imgW - r; x++)
        {
            pixels[topEdgeRow + x] = BlendWhiteOverOpaque(pixels[topEdgeRow + x], rimAlpha);
            pixels[botEdgeRow + x] = BlendWhiteOverOpaque(pixels[botEdgeRow + x], rimAlpha);
        }

        var leftCol = imgX;
        var rightCol = imgX + imgW - 1;
        for (var y = imgY + r; y < imgY + imgH - r; y++)
        {
            var row = y * stride;
            pixels[row + leftCol] = BlendWhiteOverOpaque(pixels[row + leftCol], rimAlpha);
            pixels[row + rightCol] = BlendWhiteOverOpaque(pixels[row + rightCol], rimAlpha);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendCornerPixel(ref uint dstPixel, uint shadowPixel, double dx, double dy, double outerR)
    {
        var dist = Math.Sqrt(dx * dx + dy * dy);
        var sdf = dist - outerR;
        if (sdf >= 0.5)
        {
            dstPixel = shadowPixel;
            return;
        }

        var cardCov = Math.Clamp(0.5 - sdf, 0.0, 1.0);
        var rimCov = Math.Clamp(1.0 - Math.Abs(sdf + 0.5), 0.0, 1.0);
        var cardPixel = rimCov > 0.01
            ? BlendWhiteOverOpaque(dstPixel, (int)Math.Round(rimCov * 74.0))
            : dstPixel;

        if (cardCov >= 0.996)
        {
            dstPixel = cardPixel;
            return;
        }

        // Premultiplied Porter-Duff SrcOver: card * cardCov + shadow * (1 - cardCov)
        var cA = (int)Math.Round(cardCov * 255.0);
        var invA = 255 - cA;

        var cB = (int)(cardPixel & 0xFF);
        var cG = (int)((cardPixel >> 8) & 0xFF);
        var cR = (int)((cardPixel >> 16) & 0xFF);

        var sB = (int)(shadowPixel & 0xFF);
        var sG = (int)((shadowPixel >> 8) & 0xFF);
        var sR = (int)((shadowPixel >> 16) & 0xFF);
        var sA = (int)((shadowPixel >> 24) & 0xFF);

        var outB = (cB * cA + sB * invA + 127) / 255;
        var outG = (cG * cA + sG * invA + 127) / 255;
        var outR = (cR * cA + sR * invA + 127) / 255;
        var outA = cA + (sA * invA + 127) / 255;

        dstPixel = (uint)(outB | (outG << 8) | (outR << 16) | (Math.Min(255, outA) << 24));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint BlendWhiteOverOpaque(uint pixel, int whiteAlpha)
    {
        var inv = 255 - whiteAlpha;
        var b = (int)(pixel & 0xFF);
        var g = (int)((pixel >> 8) & 0xFF);
        var r = (int)((pixel >> 16) & 0xFF);

        var outB = (b * inv + 255 * whiteAlpha + 127) / 255;
        var outG = (g * inv + 255 * whiteAlpha + 127) / 255;
        var outR = (r * inv + 255 * whiteAlpha + 127) / 255;
        return (uint)(outB | (outG << 8) | (outR << 16) | (255 << 24));
    }

    private void EnsureDestinationDib(int w, int h)
    {
        if (_dstDc != nint.Zero && w <= _dstCapW && h <= _dstCapH)
        {
            return;
        }

        var nextW = Math.Max(256, (w + 255) & ~255);
        var nextH = Math.Max(256, (h + 255) & ~255);
        ReleaseDestinationDib();

        _dstDc = NativeMethods.CreateCompatibleDC(nint.Zero);
        _dstBmp = CreateTopDownDib(_dstDc, nextW, nextH, out _dstBits);
        _dstOldBmp = NativeMethods.SelectObject(_dstDc, _dstBmp);
        _dstCapW = nextW;
        _dstCapH = nextH;
    }

    private void ReleaseDestinationDib()
    {
        if (_dstDc != nint.Zero)
        {
            if (_dstOldBmp != nint.Zero) NativeMethods.SelectObject(_dstDc, _dstOldBmp);
            if (_dstBmp != nint.Zero) NativeMethods.DeleteObject(_dstBmp);
            NativeMethods.DeleteDC(_dstDc);
        }

        _dstDc = nint.Zero;
        _dstBmp = nint.Zero;
        _dstOldBmp = nint.Zero;
        _dstBits = nint.Zero;
        _dstCapW = 0;
        _dstCapH = 0;
    }

    private static (nint dc, nint bmp, nint oldBmp, int w, int h) BuildSourceDib(BitmapSource image, int maxPixels)
    {
        var srcW = Math.Max(1, image.PixelWidth);
        var srcH = Math.Max(1, image.PixelHeight);
        var longest = Math.Max(srcW, srcH);
        var scale = longest > maxPixels ? maxPixels / (double)longest : 1.0;
        var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
        var dstH = Math.Max(1, (int)Math.Round(srcH * scale));

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(s_cardBackBrush, null, new Rect(0, 0, dstW, dstH));
            dc.DrawImage(image, new Rect(0, 0, dstW, dstH));
        }

        var rtb = new RenderTargetBitmap(dstW, dstH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var memDc = NativeMethods.CreateCompatibleDC(nint.Zero);
        var bmp = CreateTopDownDib(memDc, dstW, dstH, out var bits);
        var oldBmp = NativeMethods.SelectObject(memDc, bmp);
        var stride = dstW * 4;
        rtb.CopyPixels(new Int32Rect(0, 0, dstW, dstH), bits, stride * dstH, stride);
        return (memDc, bmp, oldBmp, dstW, dstH);
    }

    private static unsafe (nint dc, nint bmp, nint oldBmp) BuildGaussianShadowSprite()
    {
        var dc = NativeMethods.CreateCompatibleDC(nint.Zero);
        var bmp = CreateTopDownDib(dc, ShadowSpriteSize, ShadowSpriteSize, out var bits);
        var oldBmp = NativeMethods.SelectObject(dc, bmp);

        var pixels = (uint*)bits;
        const double center = ShadowSpriteSize * 0.5;
        const double innerHalfBox = 4.0; // (12 half-size - 8 radius)
        const double radius = 8.0;
        const double spread = 20.0;

        for (var y = 0; y < ShadowSpriteSize; y++)
        {
            var dy = Math.Max(0.0, Math.Abs(y + 0.5 - center) - innerHalfBox);
            for (var x = 0; x < ShadowSpriteSize; x++)
            {
                var dx = Math.Max(0.0, Math.Abs(x + 0.5 - center) - innerHalfBox);
                var dist = Math.Sqrt(dx * dx + dy * dy) - radius;
                double alpha;
                if (dist <= 0.0)
                {
                    alpha = 0.42;
                }
                else
                {
                    var t = Math.Clamp(dist / spread, 0.0, 1.0);
                    alpha = Math.Exp(-t * t * 5.0) * (1.0 - t) * 0.42;
                }

                var a = (uint)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
                pixels[y * ShadowSpriteSize + x] = a << 24;
            }
        }

        return (dc, bmp, oldBmp);
    }

    private void EnsureCloseSprite(double dpiScale)
    {
        if (_closeDc != nint.Zero && Math.Abs(_closeSpriteDpi - dpiScale) < 0.01)
        {
            return;
        }

        ReleaseCloseSprite();
        var sizePx = Math.Clamp((int)Math.Round(22.0 * dpiScale), 18, 64);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var c = sizePx * 0.5;
            var r = c - 0.75 * dpiScale;
            var fill = new SolidColorBrush(Color.FromArgb(0xC2, 0x16, 0x19, 0x1F));
            var stroke = new Pen(new SolidColorBrush(Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF)), Math.Max(1.0, 0.9 * dpiScale));
            dc.DrawEllipse(fill, stroke, new Point(c, c), r, r);

            var arm = sizePx * 0.19;
            var crossPen = new Pen(new SolidColorBrush(Color.FromRgb(0xF0, 0xF4, 0xF8)), Math.Max(1.35, 1.45 * dpiScale))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawLine(crossPen, new Point(c - arm, c - arm), new Point(c + arm, c + arm));
            dc.DrawLine(crossPen, new Point(c + arm, c - arm), new Point(c - arm, c + arm));
        }

        var rtb = new RenderTargetBitmap(sizePx, sizePx, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        _closeDc = NativeMethods.CreateCompatibleDC(nint.Zero);
        _closeBmp = CreateTopDownDib(_closeDc, sizePx, sizePx, out var bits);
        _closeOldBmp = NativeMethods.SelectObject(_closeDc, _closeBmp);
        var stride = sizePx * 4;
        rtb.CopyPixels(new Int32Rect(0, 0, sizePx, sizePx), bits, stride * sizePx, stride);
        _closeSizePx = sizePx;
        _closeSpriteDpi = dpiScale;
    }

    private void ReleaseCloseSprite()
    {
        if (_closeDc != nint.Zero)
        {
            if (_closeOldBmp != nint.Zero) NativeMethods.SelectObject(_closeDc, _closeOldBmp);
            if (_closeBmp != nint.Zero) NativeMethods.DeleteObject(_closeBmp);
            NativeMethods.DeleteDC(_closeDc);
        }

        _closeDc = nint.Zero;
        _closeBmp = nint.Zero;
        _closeOldBmp = nint.Zero;
        _closeSizePx = 0;
    }

    private static nint CreateTopDownDib(nint dc, int width, int height, out nint bits)
    {
        var bmi = new NativeMethods.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = NativeMethods.BI_RGB
        };
        return NativeMethods.CreateDIBSection(dc, ref bmi, NativeMethods.DIB_RGB_COLORS, out bits, nint.Zero, 0);
    }

    private static NativeMethods.BLENDFUNCTION MakeWindowBlend(double opacity) => new()
    {
        BlendOp = NativeMethods.AC_SRC_OVER,
        BlendFlags = 0,
        SourceConstantAlpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255),
        AlphaFormat = NativeMethods.AC_SRC_ALPHA
    };

    private static readonly SolidColorBrush s_cardBackBrush = CreateFrozenBrush(Color.FromRgb(0x14, 0x16, 0x1B));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static void EnsureWindowClassRegistered()
    {
        if (s_classRegistered)
        {
            return;
        }

        var wc = new NativeMethods.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEXW>(),
            style = NativeMethods.CS_DBLCLKS,
            lpfnWndProc = s_wndProc,
            hInstance = NativeMethods.GetModuleHandleW(null),
            hCursor = NativeMethods.LoadCursorW(nint.Zero, NativeMethods.IDC_SIZEALL),
            lpszClassName = WindowClassName
        };

        if (NativeMethods.RegisterClassExW(ref wc) != 0 || Marshal.GetLastWin32Error() == 1410)
        {
            s_classRegistered = true;
        }
    }

    private static nint StaticWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (s_instances.TryGetValue(hwnd, out var instance))
        {
            return instance.HandleMessage(hwnd, msg, wParam, lParam);
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private nint HandleMessage(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_MOUSEWHEEL:
            {
                var delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                var ctrl = (wParam.ToInt64() & NativeMethods.MK_CONTROL) != 0;
                var screenPt = UnpackPoint(lParam);
                WheelScrolled?.Invoke(delta, ctrl, screenPt);
                return nint.Zero;
            }

            case NativeMethods.WM_MOUSEMOVE:
            {
                if (!_trackingMouse)
                {
                    var tme = new NativeMethods.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                        dwFlags = NativeMethods.TME_LEAVE,
                        hwndTrack = hwnd
                    };
                    NativeMethods.TrackMouseEvent(ref tme);
                    _trackingMouse = true;
                }

                if (!_isHovering)
                {
                    _isHovering = true;
                    HoverChanged?.Invoke(true);
                }

                if (_isDragging && NativeMethods.GetCursorPos(out var cur))
                {
                    var nextX = _dragStartWindow.X + (cur.X - _dragStartCursor.X);
                    var nextY = _dragStartWindow.Y + (cur.Y - _dragStartCursor.Y);
                    MoveTo(nextX, nextY);
                    RefreshDpiFromWindow();
                }

                return nint.Zero;
            }

            case NativeMethods.WM_MOUSELEAVE:
            {
                _trackingMouse = false;
                if (_isHovering)
                {
                    _isHovering = false;
                    HoverChanged?.Invoke(false);
                }
                return nint.Zero;
            }

            case NativeMethods.WM_SETCURSOR:
            {
                if ((lParam.ToInt64() & 0xFFFF) == NativeMethods.HTCLIENT)
                {
                    var cursorId = IsPointerOverCloseDot() ? NativeMethods.IDC_HAND : NativeMethods.IDC_SIZEALL;
                    NativeMethods.SetCursor(NativeMethods.LoadCursorW(nint.Zero, cursorId));
                    return (nint)1;
                }
                break;
            }

            case NativeMethods.WM_LBUTTONDOWN:
            {
                NativeMethods.SetForegroundWindow(hwnd);
                var localPt = UnpackPoint(lParam);
                if (_closeHitRectLocal.Contains(localPt))
                {
                    _pressingClose = true;
                    NativeMethods.SetCapture(hwnd);
                    return nint.Zero;
                }

                DragStarted?.Invoke();
                if (NativeMethods.GetCursorPos(out var cur))
                {
                    _isDragging = true;
                    _dragStartCursor = new PixelPoint(cur.X, cur.Y);
                    _dragStartWindow = new PixelPoint(_bounds.Left, _bounds.Top);
                    NativeMethods.SetCapture(hwnd);
                }
                return nint.Zero;
            }

            case NativeMethods.WM_LBUTTONUP:
            {
                var wasClose = _pressingClose;
                var wasDrag = _isDragging;
                _pressingClose = false;
                _isDragging = false;
                if (wasClose || wasDrag)
                {
                    NativeMethods.ReleaseCapture();
                }

                if (wasClose && _closeHitRectLocal.Contains(UnpackPoint(lParam)))
                {
                    CloseRequested?.Invoke();
                }
                return nint.Zero;
            }

            case NativeMethods.WM_CAPTURECHANGED:
            {
                _pressingClose = false;
                _isDragging = false;
                return nint.Zero;
            }

            case NativeMethods.WM_LBUTTONDBLCLK:
            {
                _pressingClose = false;
                _isDragging = false;
                NativeMethods.ReleaseCapture();
                CloseRequested?.Invoke();
                return nint.Zero;
            }

            case NativeMethods.WM_RBUTTONUP:
            {
                NativeMethods.SetForegroundWindow(hwnd);
                var pt = NativeMethods.GetCursorPos(out var cur)
                    ? new PixelPoint(cur.X, cur.Y)
                    : new PixelPoint(_bounds.Left + _bounds.Width / 2, _bounds.Top + _bounds.Height / 2);
                ContextMenuRequested?.Invoke(pt);
                return nint.Zero;
            }

            case NativeMethods.WM_KEYDOWN:
            {
                var vk = (int)(wParam.ToInt64() & 0xFFFF);
                if (vk == NativeMethods.VK_ESCAPE)
                {
                    CloseRequested?.Invoke();
                    return nint.Zero;
                }

                if (vk == NativeMethods.VK_C && (NativeMethods.GetKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0)
                {
                    CopyRequested?.Invoke();
                    return nint.Zero;
                }
                break;
            }

            case NativeMethods.WM_DPICHANGED:
            {
                var newDpi = (int)(wParam.ToInt64() & 0xFFFF);
                if (newDpi > 0)
                {
                    _dpiScale = newDpi / 96.0;
                    EnsureCloseSprite(_dpiScale);
                }
                return nint.Zero;
            }

            case NativeMethods.WM_DESTROY:
            {
                s_instances.Remove(hwnd);
                _hwnd = nint.Zero;
                return nint.Zero;
            }
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private bool IsPointerOverCloseDot()
    {
        if (!NativeMethods.GetCursorPos(out var cur))
        {
            return false;
        }

        var local = new PixelPoint(cur.X - _bounds.Left, cur.Y - _bounds.Top);
        return _closeHitRectLocal.Contains(local);
    }

    private static PixelPoint UnpackPoint(nint lParam)
    {
        var raw = lParam.ToInt64();
        var x = (short)(raw & 0xFFFF);
        var y = (short)((raw >> 16) & 0xFFFF);
        return new PixelPoint(x, y);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwnd != nint.Zero)
        {
            var hwnd = _hwnd;
            _hwnd = nint.Zero;
            s_instances.Remove(hwnd);
            NativeMethods.DestroyWindow(hwnd);
        }

        ReleaseDestinationDib();
        ReleaseHighQualityCache();
        ReleaseCloseSprite();

        if (_srcDc != nint.Zero)
        {
            if (_srcOldBmp != nint.Zero) NativeMethods.SelectObject(_srcDc, _srcOldBmp);
            if (_srcBmp != nint.Zero) NativeMethods.DeleteObject(_srcBmp);
            NativeMethods.DeleteDC(_srcDc);
        }

        if (_shadowDc != nint.Zero)
        {
            if (_shadowOldBmp != nint.Zero) NativeMethods.SelectObject(_shadowDc, _shadowOldBmp);
            if (_shadowBmp != nint.Zero) NativeMethods.DeleteObject(_shadowBmp);
            NativeMethods.DeleteDC(_shadowDc);
        }
    }
}
