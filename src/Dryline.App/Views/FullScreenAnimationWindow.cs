using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;
using Dryline.Core.Physics;
using Dryline.Platform.Windowing;

namespace Dryline.App.Views;

public sealed record DiscardFallCard(
    BitmapSource? Image,
    double CardLeftDip,
    double CardTopDip,
    double CardWidthDip,
    double CardHeightDip,
    double InitialTiltDegrees,
    bool IsPinned);

public sealed record RopeOverlayCard(
    string ItemId,
    string FilePath,
    double NormalizedU,
    double CardWidthDip,
    double CardHeightDip,
    double InitialTiltDegrees,
    bool IsPinned,
    double Opacity);

/// <summary>
/// Full-monitor transparent, non-activating, click-through overlay window (WS_EX_TRANSPARENT)
/// dedicated to unclipped screen-wide physical animations matching Tendedero:
/// 1) CaptureFlight.fall: 520 DIP cubic-ease-in card discard fall over 0.55s.
/// 2) PR #74 RopeDrawing: live stretched rope, 5-strand fray, 0.85s damped cancel spring,
///    and full-screen broken-rope cascade where cards slide toward the broken ends and fall past the bottom edge.
/// </summary>
public sealed class FullScreenAnimationWindow : Window
{
    private readonly AnimationCanvas _canvas;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private nint _hwnd;
    private MonitorInfo? _monitor;
    private bool _renderingHooked;

    public FullScreenAnimationWindow()
    {
        Title = "Dryline Effects";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;

        _canvas = new AnimationCanvas();
        Content = _canvas;

        SourceInitialized += (_, _) =>
        {
            _hwnd = WindowStyleHelperApply();
        };
    }

    public bool IsRopeActive => _canvas.RopePhase != RopeOverlayPhase.Idle;
    public bool IsRopeDragging => _canvas.RopePhase == RopeOverlayPhase.Dragging;
    public RopeMotion? ActiveRopeMotion => _canvas.RopeMotion;

    private nint WindowStyleHelperApply() => NonActivatingWindowBehavior.ApplyClickThroughOverlay(this);

    public void PlayDiscardFall(MonitorInfo monitor, DiscardFallCard card)
    {
        EnsureShownOnMonitor(monitor);
        _canvas.AddDiscardFall(new ActiveFallItem(
            card.Image,
            card.CardLeftDip,
            card.CardTopDip,
            card.CardWidthDip,
            card.CardHeightDip,
            card.InitialTiltDegrees,
            card.IsPinned,
            StartSeconds: _clock.Elapsed.TotalSeconds));
        EnsureRenderingHooked();
    }

    public void BeginRopePull(
        MonitorInfo monitor,
        RopeMotion motion,
        IReadOnlyList<RopeOverlayCard> cards)
    {
        EnsureShownOnMonitor(monitor);

        var renderedCards = cards.Select(c => new ActiveRopeCard(
            c.ItemId,
            LoadFrozenBitmap(c.FilePath),
            c.NormalizedU,
            c.CardWidthDip,
            c.CardHeightDip,
            c.InitialTiltDegrees,
            c.IsPinned,
            c.Opacity)).ToList();

        _canvas.BeginRope(motion, renderedCards);
        EnsureRenderingHooked();
    }

    public void UpdateRopePull(double deltaX, double deltaYDown)
    {
        if (_canvas.RopePhase != RopeOverlayPhase.Dragging || _canvas.RopeMotion is null)
        {
            return;
        }

        _canvas.RopeMotion.DragBy(deltaX, deltaYDown);
        _canvas.InvalidateVisual();
    }

    public void ReleaseRopePull(bool breakArmed, Action<bool> onFinished)
    {
        if (_canvas.RopePhase != RopeOverlayPhase.Dragging)
        {
            return;
        }

        var now = _clock.Elapsed.TotalSeconds;
        var screenHeight = _monitor?.DipHeight ?? 1080.0;
        _canvas.ReleaseRope(breakArmed, now, screenHeight, onFinished);
        EnsureRenderingHooked();
    }

    public void InterruptRopePull()
    {
        if (_canvas.RopePhase == RopeOverlayPhase.Idle)
        {
            return;
        }

        _canvas.FinishRope(committed: false);
        CheckIdleHide();
    }

    private void EnsureShownOnMonitor(MonitorInfo monitor)
    {
        _monitor = monitor;
        Left = monitor.DipLeft;
        Top = monitor.DipTop;
        Width = monitor.DipWidth;
        Height = monitor.DipHeight;

        if (!IsVisible)
        {
            Show();
        }

        if (_hwnd != nint.Zero)
        {
            NonActivatingWindowBehavior.SetPhysicalBoundsTopmost(
                _hwnd,
                monitor.Bounds.Left,
                monitor.Bounds.Top,
                monitor.Bounds.Width,
                monitor.Bounds.Height,
                showWindow: true);
        }
    }

    private void EnsureRenderingHooked()
    {
        if (_renderingHooked)
        {
            return;
        }

        CompositionTarget.Rendering += OnRenderFrame;
        _renderingHooked = true;
    }

    private void DetachRendering()
    {
        if (!_renderingHooked)
        {
            return;
        }

        CompositionTarget.Rendering -= OnRenderFrame;
        _renderingHooked = false;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        _canvas.Tick(now);
        _canvas.InvalidateVisual();
        CheckIdleHide();
    }

    private void CheckIdleHide()
    {
        if (!_canvas.HasActiveWork)
        {
            DetachRendering();
            if (IsVisible)
            {
                Hide();
            }
        }
    }

    private static BitmapSource? LoadFrozenBitmap(string path)
    {
        if (ThumbnailCache.TryGetCached(path, out var cached) && cached is not null)
        {
            return cached;
        }

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.DecodePixelHeight = 240;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    internal enum RopeOverlayPhase
    {
        Idle,
        Dragging,
        Returning,
        Breaking
    }

    private sealed record ActiveFallItem(
        BitmapSource? Image,
        double CardLeftDip,
        double CardTopDip,
        double CardWidthDip,
        double CardHeightDip,
        double InitialTiltDegrees,
        bool IsPinned,
        double StartSeconds);

    private sealed class ActiveRopeCard
    {
        public ActiveRopeCard(
            string itemId,
            BitmapSource? image,
            double normalizedU,
            double cardWidthDip,
            double cardHeightDip,
            double initialTiltDegrees,
            bool isPinned,
            double opacity)
        {
            ItemId = itemId;
            Image = image;
            NormalizedU = normalizedU;
            CardWidthDip = cardWidthDip;
            CardHeightDip = cardHeightDip;
            InitialTiltDegrees = initialTiltDegrees;
            IsPinned = isPinned;
            Opacity = opacity;
        }

        public string ItemId { get; }
        public BitmapSource? Image { get; }
        public double NormalizedU { get; }
        public double CardWidthDip { get; }
        public double CardHeightDip { get; }
        public double InitialTiltDegrees { get; }
        public bool IsPinned { get; }
        public double Opacity { get; }
        public RopeSlideSpec? Slide { get; set; }
    }

    private sealed class AnimationCanvas : FrameworkElement
    {
        private const double DiscardFallDuration = 0.55;
        private const double DiscardFallDistance = 520.0;
        private const double PinAboveRope = 9.5;
        private const double CardBelowPinTop = 14.0;
        private const double FrameRadius = 11.5;
        private const double FrameInset = 5.0;

        private static readonly Brush SilverClipBrush = CreateMetalBrush(
            Color.FromRgb(0xB3, 0xB3, 0xB6),
            Color.FromRgb(0xED, 0xED, 0xF0),
            Color.FromRgb(0xD1, 0xD1, 0xD4),
            Color.FromRgb(0x9E, 0x9E, 0xA2));

        private static readonly Brush SpaceGreyClipBrush = CreateMetalBrush(
            Color.FromRgb(0x4D, 0x4E, 0x54),
            Color.FromRgb(0x78, 0x7A, 0x82),
            Color.FromRgb(0x61, 0x63, 0x6B),
            Color.FromRgb(0x3D, 0x3E, 0x44));

        private static readonly Brush GlassBackBrush = new SolidColorBrush(Color.FromArgb(0xD8, 0xF4, 0xF5, 0xF8));
        private static readonly Brush DarkPhotoBackBrush = new SolidColorBrush(Color.FromRgb(0x18, 0x1A, 0x1F));
        private static readonly Pen GlassEdgePen = new(new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)), 0.85);
        private static readonly Pen OuterRimPen = new(new SolidColorBrush(Color.FromArgb(0x36, 0x00, 0x00, 0x00)), 0.65);
        private static readonly Pen ClipEdgePen = new(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)), 0.6);
        private static readonly Brush SlotBrush = new SolidColorBrush(Color.FromArgb(0x58, 0x00, 0x00, 0x00));
        private static readonly Brush ShadowBrush = new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00));
        private static readonly Pen FullRopeShadowPen = CreateFrozenPen(Color.FromArgb(72, 0, 0, 0), 2.2);
        private static readonly Pen FullRopeMainPen = CreateFrozenPen(Color.FromArgb(220, 0xA2, 0xA6, 0xAE), 1.5);
        private static readonly Pen FullRopeHiPen = CreateFrozenPen(Color.FromArgb(140, 0xFF, 0xFF, 0xFF), 0.55);

        private readonly List<ActiveFallItem> _discardFalls = new();
        private List<ActiveRopeCard> _ropeCards = new();
        private double _currentTime;
        private double _phaseStartTime;
        private double _ropeDuration = 2.0;
        private double _ropeFadeStart = 1.0;
        private Action<bool>? _onRopeFinished;

        static AnimationCanvas()
        {
            SilverClipBrush.Freeze();
            SpaceGreyClipBrush.Freeze();
            GlassBackBrush.Freeze();
            DarkPhotoBackBrush.Freeze();
            GlassEdgePen.Freeze();
            OuterRimPen.Freeze();
            ClipEdgePen.Freeze();
            SlotBrush.Freeze();
            ShadowBrush.Freeze();
        }

        public RopeOverlayPhase RopePhase { get; private set; } = RopeOverlayPhase.Idle;
        public RopeMotion? RopeMotion { get; private set; }

        public bool HasActiveWork => _discardFalls.Count > 0 || RopePhase != RopeOverlayPhase.Idle;

        public void AddDiscardFall(ActiveFallItem item)
        {
            _discardFalls.Add(item);
        }

        public void BeginRope(RopeMotion motion, List<ActiveRopeCard> cards)
        {
            RopeMotion = motion;
            _ropeCards = cards;
            RopePhase = RopeOverlayPhase.Dragging;
            _onRopeFinished = null;
        }

        public void ReleaseRope(bool breakArmed, double nowSeconds, double screenHeightDip, Action<bool> onFinished)
        {
            _phaseStartTime = nowSeconds;
            _onRopeFinished = onFinished;

            if (!breakArmed || RopeMotion is null || _ropeCards.Count == 0)
            {
                RopePhase = RopeOverlayPhase.Returning;
                _ropeDuration = 0.85;
                return;
            }

            RopePhase = RopeOverlayPhase.Breaking;
            var orderedIndices = Enumerable.Range(0, _ropeCards.Count)
                .OrderBy(i => Math.Abs(_ropeCards[i].NormalizedU - RopeMotion.GrabNormalized))
                .ToList();

            double lastSlide = 0.0;
            for (var rank = 0; rank < orderedIndices.Count; rank++)
            {
                var idx = orderedIndices[rank];
                var slide = RopeMotion.CreateSlide(_ropeCards[idx].NormalizedU, rank);
                _ropeCards[idx].Slide = slide;
                lastSlide = Math.Max(lastSlide, slide.DelaySeconds + slide.DurationSeconds);
            }

            _ropeFadeStart = lastSlide + 0.12;
            _ropeDuration = lastSlide + Math.Sqrt((screenHeightDip + 160.0) / 850.0) + 0.35;
        }

        public void FinishRope(bool committed)
        {
            var callback = _onRopeFinished;
            _onRopeFinished = null;
            RopePhase = RopeOverlayPhase.Idle;
            RopeMotion = null;
            _ropeCards.Clear();
            callback?.Invoke(committed);
        }

        public void Tick(double nowSeconds)
        {
            _currentTime = nowSeconds;

            for (var i = _discardFalls.Count - 1; i >= 0; i--)
            {
                if (nowSeconds - _discardFalls[i].StartSeconds >= DiscardFallDuration)
                {
                    _discardFalls.RemoveAt(i);
                }
            }

            if (RopePhase == RopeOverlayPhase.Returning)
            {
                if (nowSeconds - _phaseStartTime >= _ropeDuration)
                {
                    FinishRope(committed: false);
                }
            }
            else if (RopePhase == RopeOverlayPhase.Breaking)
            {
                if (nowSeconds - _phaseStartTime >= _ropeDuration)
                {
                    FinishRope(committed: true);
                }
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);

            // 1. Render CaptureFlight-style 520 DIP discard falls
            foreach (var fall in _discardFalls)
            {
                var raw = Math.Clamp((_currentTime - fall.StartSeconds) / DiscardFallDuration, 0.0, 1.0);
                var e = raw * raw * raw; // Cubic ease-in matching CaptureFlight.swift
                var anchorX = fall.CardLeftDip + fall.CardWidthDip * 0.5;
                var anchorY = fall.CardTopDip + DiscardFallDistance * e;
                var angle = fall.InitialTiltDegrees + (fall.InitialTiltDegrees * 7.0 + 20.0) * e;
                var opacity = Math.Clamp(1.0 - e, 0.0, 1.0);

                DrawHangingCard(dc, fall.Image, anchorX, anchorY, fall.CardWidthDip, fall.CardHeightDip, angle, fall.IsPinned, opacity);
            }

            // 2. Render PR #74 Pull-to-Break rope & cascading cards across the full monitor
            if (RopePhase != RopeOverlayPhase.Idle && RopeMotion is not null)
            {
                var elapsed = Math.Max(0.0, _currentTime - _phaseStartTime);
                var breaking = RopePhase == RopeOverlayPhase.Breaking;
                var fade = breaking ? Math.Clamp(1.0 - (elapsed - _ropeFadeStart) / 0.18, 0.0, 1.0) : 1.0;
                var amount = RopePhase == RopeOverlayPhase.Returning ? RopeMotion.CancelSpring(elapsed) : 1.0;

                if (breaking)
                {
                    DrawSampledRope(dc, RopeMotion, RopeMotion.LeftAnchorNormalized, Math.Max(RopeMotion.LeftAnchorNormalized, RopeMotion.GrabNormalized - 0.002), fade,
                        u => RopeMotion.EvaluateBrokenPoint(u, left: true, elapsed));
                    DrawSampledRope(dc, RopeMotion, Math.Min(1.0, RopeMotion.GrabNormalized + 0.002), 1.0, fade,
                        u => RopeMotion.EvaluateBrokenPoint(u, left: false, elapsed));
                }
                else
                {
                    DrawSampledRope(dc, RopeMotion, RopeMotion.LeftAnchorNormalized, 1.0, 1.0,
                        u => RopeMotion.EvaluatePoint(u, amount));
                }

                if (RopePhase == RopeOverlayPhase.Dragging && RopeMotion.Fray > 0.0)
                {
                    DrawFrayStrands(dc, RopeMotion);
                }

                foreach (var card in _ropeCards)
                {
                    double px, py, rot;
                    if (breaking && card.Slide is { } slide)
                    {
                        var pose = RopeMotion.EvaluateSlidePose(slide, elapsed);
                        px = pose.X;
                        py = pose.Y;
                        rot = card.InitialTiltDegrees + pose.RotationDegrees;
                    }
                    else
                    {
                        var pt = RopeMotion.EvaluatePoint(card.NormalizedU, amount);
                        px = pt.X;
                        py = pt.Y;
                        rot = card.InitialTiltDegrees + (card.NormalizedU - RopeMotion.GrabNormalized) * RopeMotion.Pull * 0.025 * amount;
                    }

                    if (py < ActualHeight + card.CardHeightDip + 80)
                    {
                        DrawHangingCard(dc, card.Image, px, py - PinAboveRope, card.CardWidthDip, card.CardHeightDip, rot, card.IsPinned, card.Opacity);
                    }
                }
            }
        }

        private static void DrawSampledRope(
            DrawingContext dc,
            RopeMotion motion,
            double fromU,
            double toU,
            double alpha,
            Func<double, RopePoint> eval)
        {
            if (alpha <= 0.01 || toU - fromU <= 0.0005)
            {
                return;
            }

            var steps = Math.Max(4, (int)Math.Ceiling((toU - fromU) * motion.Width / 8.0));
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                for (var i = 0; i <= steps; i++)
                {
                    var u = fromU + (toU - fromU) * i / steps;
                    var p = eval(u);
                    if (i == 0) ctx.BeginFigure(new Point(p.X, p.Y), isFilled: false, isClosed: false);
                    else ctx.LineTo(new Point(p.X, p.Y), isStroked: true, isSmoothJoin: true);
                }
            }
            geo.Freeze();

            var shadowPen = alpha >= 0.99 ? FullRopeShadowPen : CreateFrozenPen(Color.FromArgb((byte)(alpha * 72), 0, 0, 0), 2.2);
            var mainPen = alpha >= 0.99 ? FullRopeMainPen : CreateFrozenPen(Color.FromArgb((byte)(alpha * 220), 0xA2, 0xA6, 0xAE), 1.5);
            var hiPen = alpha >= 0.99 ? FullRopeHiPen : CreateFrozenPen(Color.FromArgb((byte)(alpha * 140), 0xFF, 0xFF, 0xFF), 0.55);

            dc.PushTransform(new TranslateTransform(0, 1.3));
            dc.DrawGeometry(null, shadowPen, geo);
            dc.Pop();

            dc.DrawGeometry(null, mainPen, geo);

            dc.PushTransform(new TranslateTransform(0, -0.4));
            dc.DrawGeometry(null, hiPen, geo);
            dc.Pop();
        }

        private static Pen CreateFrozenPen(Color color, double thickness)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            var pen = new Pen(brush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();
            return pen;
        }

        private static void DrawFrayStrands(DrawingContext dc, RopeMotion motion)
        {
            // Exact 5-strand curved fray from Tendedero PR #74 RopeDrawing.drawFray()
            var pt = motion.EvaluatePoint(motion.GrabNormalized);
            var strain = motion.Fray;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                for (var i = 0; i < 5; i++)
                {
                    var sign = (i % 2 == 0) ? -1.0 : 1.0;
                    var spread = (2.0 + i * 0.7) * strain;

                    ctx.BeginFigure(new Point(pt.X - 9, pt.Y - 4), false, false);
                    ctx.BezierTo(
                        new Point(pt.X - 5, pt.Y + sign * spread),
                        new Point(pt.X - 3, pt.Y + sign * spread),
                        new Point(pt.X - 1, pt.Y + 3 + sign * spread),
                        true, true);

                    ctx.BeginFigure(new Point(pt.X + 9, pt.Y - 4), false, false);
                    ctx.LineTo(new Point(pt.X + 1, pt.Y + 2 - sign * spread), true, true);
                }
            }
            geo.Freeze();

            var frayPen = CreateFrozenPen(Color.FromArgb((byte)(strain * 215), 0x90, 0x94, 0x9E), 0.85);
            dc.DrawGeometry(null, frayPen, geo);
        }

        private static void DrawHangingCard(
            DrawingContext dc,
            BitmapSource? image,
            double anchorX,
            double anchorTopY,
            double cardWidth,
            double cardHeight,
            double angleDegrees,
            bool isPinned,
            double opacity)
        {
            if (opacity <= 0.01)
            {
                return;
            }

            dc.PushOpacity(opacity);
            dc.PushTransform(new TranslateTransform(anchorX, anchorTopY));
            dc.PushTransform(new RotateTransform(angleDegrees, 0, PinAboveRope));

            var cardRect = new Rect(-cardWidth * 0.5, CardBelowPinTop, cardWidth, cardHeight);
            var shadowRect = new Rect(cardRect.X, cardRect.Y + 6, cardRect.Width, cardRect.Height);
            dc.DrawRoundedRectangle(ShadowBrush, null, shadowRect, FrameRadius + 1, FrameRadius + 1);

            // Frosted glass outer card frame
            dc.DrawRoundedRectangle(GlassBackBrush, OuterRimPen, cardRect, FrameRadius, FrameRadius);
            dc.DrawRoundedRectangle(null, GlassEdgePen, cardRect, FrameRadius, FrameRadius);

            // Inner rounded photo
            var photoRect = new Rect(
                cardRect.X + FrameInset,
                cardRect.Y + FrameInset,
                Math.Max(4, cardRect.Width - FrameInset * 2),
                Math.Max(4, cardRect.Height - FrameInset * 2));
            var innerRadius = 7.5;
            var clipGeo = new RectangleGeometry(photoRect, innerRadius, innerRadius);
            clipGeo.Freeze();

            dc.PushClip(clipGeo);
            if (image is not null)
            {
                dc.DrawImage(image, ComputeUniformToFillRect(image, photoRect));
            }
            else
            {
                dc.DrawRectangle(DarkPhotoBackBrush, null, photoRect);
            }
            dc.Pop();

            // Sleek brushed silver / space-grey aluminium clip (9x26 matching Tendedero Clothespin)
            var clipRect = new Rect(-4.5, 0, 9, 26);
            dc.DrawRoundedRectangle(isPinned ? SpaceGreyClipBrush : SilverClipBrush, ClipEdgePen, clipRect, 3.5, 3.5);
            dc.DrawRoundedRectangle(SlotBrush, null, new Rect(-2.5, 8.5, 5, 1.4), 0.7, 0.7);

            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        private static Rect ComputeUniformToFillRect(BitmapSource image, Rect target)
        {
            if (image.PixelWidth <= 0 || image.PixelHeight <= 0 || target.Width <= 0 || target.Height <= 0)
            {
                return target;
            }

            var scale = Math.Max(target.Width / image.PixelWidth, target.Height / image.PixelHeight);
            var drawW = image.PixelWidth * scale;
            var drawH = image.PixelHeight * scale;
            var x = target.X + (target.Width - drawW) * 0.5;
            var y = target.Y + (target.Height - drawH) * 0.5;
            return new Rect(x, y, drawW, drawH);
        }

        private static LinearGradientBrush CreateMetalBrush(Color c0, Color c1, Color c2, Color c3)
        {
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            brush.GradientStops.Add(new GradientStop(c0, 0.0));
            brush.GradientStops.Add(new GradientStop(c1, 0.35));
            brush.GradientStops.Add(new GradientStop(c2, 0.65));
            brush.GradientStops.Add(new GradientStop(c3, 1.0));
            return brush;
        }
    }
}
