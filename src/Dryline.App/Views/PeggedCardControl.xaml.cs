using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Dryline.Core.Physics;
using Dryline.ViewModel;

namespace Dryline.App.Views;

public partial class PeggedCardControl : UserControl, IDisposable
{
    private static readonly Brush SilverMetalClipBrush = CreateHorizontalMetalBrush(
        Color.FromRgb(0xB3, 0xB3, 0xB6),
        Color.FromRgb(0xED, 0xED, 0xF0),
        Color.FromRgb(0xD1, 0xD1, 0xD4),
        Color.FromRgb(0x9E, 0x9E, 0xA2));

    private static readonly Brush SpaceGreyClipBrush = CreateHorizontalMetalBrush(
        Color.FromRgb(0x4D, 0x4E, 0x54),
        Color.FromRgb(0x78, 0x7A, 0x82),
        Color.FromRgb(0x61, 0x63, 0x6B),
        Color.FromRgb(0x3D, 0x3E, 0x44));

    private static readonly Brush RestingBorderBrush = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
    private static readonly Brush HoverBorderBrush = new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SelectedBorderBrush = new SolidColorBrush(Color.FromArgb(0xF2, 0x5B, 0x8C, 0xFF));
    private static readonly Brush CopiedBorderBrush = new SolidColorBrush(Color.FromArgb(0xEE, 0x7C, 0xE8, 0xA0));
    private static readonly Brush HoldArmedBorderBrush = new SolidColorBrush(Color.FromArgb(0xEE, 0xFF, 0xC9, 0x78));

    private readonly DispatcherTimer _holdTimer;
    private readonly double _organicTiltDegrees;

    private CancellationTokenSource? _thumbLoadCts;
    private string? _loadedFilePath;
    private Point _pressOrigin;
    private double _lastParentMouseX;
    private bool _hasLastParentMouseX;
    private bool _isPointerDown;
    private bool _dragTriggered;
    private bool _longPressTriggered;
    private bool _isDragDetaching;
    private bool _isHiddenForRopeOverlay;
    private bool _disposed;
    private double _edgeFadeOpacity = 1.0;
    private double _dropStaggerDelayRemaining;
    private ModifierKeys _pressModifiers;

    static PeggedCardControl()
    {
        SilverMetalClipBrush.Freeze();
        SpaceGreyClipBrush.Freeze();
        RestingBorderBrush.Freeze();
        HoverBorderBrush.Freeze();
        SelectedBorderBrush.Freeze();
        CopiedBorderBrush.Freeze();
        HoldArmedBorderBrush.Freeze();
    }

    public PeggedCardControl(DrylineItemViewModel item, int seed)
    {
        InitializeComponent();
        Item = item;
        Physics = new HangingCardPhysics(seed);
        DataContext = item;

        // Subtle deterministic organic hanging tilt (-1.3° .. +1.3°), matching Tendedero Pegged.tilt
        var h = Math.Abs(seed * 1103515245L + 12345L) % 260;
        _organicTiltDegrees = (h / 100.0) - 1.3;

        _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        _holdTimer.Tick += OnHoldTimerTick;

        BindItem(item);
    }

    public DrylineItemViewModel Item { get; private set; }
    public HangingCardPhysics Physics { get; }
    public double CardVisualHeight => Item.PreferredCardHeight;
    public double CurrentAngleDegrees => CardRotate.Angle;
    public double LayoutX { get; private set; }
    public double LayoutY { get; private set; }
    public Func<bool>? IsScrollingActiveProvider { get; set; }

    public event EventHandler<(DrylineItemViewModel Item, ModifierKeys Modifiers)>? SingleClicked;
    public event EventHandler<DrylineItemViewModel>? DoubleClicked;
    public event EventHandler<DrylineItemViewModel>? MiddleClicked;
    public event EventHandler<DrylineItemViewModel>? LongPressed;
    public event EventHandler<DrylineItemViewModel>? DragRequested;
    public event EventHandler<(FrameworkElement Anchor, DrylineItemViewModel Item)>? ContextMenuRequested;
    public event EventHandler<DrylineItemViewModel?>? HoverChanged;
    public event EventHandler? InteractionActivity;

    public void BindItem(DrylineItemViewModel item)
    {
        Item = item;
        DataContext = item;

        var photoW = item.PreferredPhotoWidth;
        var photoH = item.PreferredPhotoHeight;
        var cardW = item.PreferredCardWidth;
        var cardH = item.PreferredCardHeight;
        var totalH = cardH + 14.0;

        if (double.IsNaN(Width) || Math.Abs(Width - cardW) > 0.1)
        {
            Width = cardW;
        }
        if (double.IsNaN(Height) || Math.Abs(Height - totalH) > 0.1)
        {
            Height = totalH;
        }

        if (double.IsNaN(OuterContrastRim.Width) || Math.Abs(OuterContrastRim.Width - cardW) > 0.1 ||
            double.IsNaN(OuterContrastRim.Height) || Math.Abs(OuterContrastRim.Height - cardH) > 0.1)
        {
            OuterContrastRim.Width = cardW;
            OuterContrastRim.Height = cardH;
            SoftShadowGroup.Width = cardW;
            SoftShadowGroup.Height = cardH;
        }

        if (double.IsNaN(PhotoViewport.Width) || Math.Abs(PhotoViewport.Width - photoW) > 0.1 ||
            double.IsNaN(PhotoViewport.Height) || Math.Abs(PhotoViewport.Height - photoH) > 0.1)
        {
            PhotoViewport.Width = photoW;
            PhotoViewport.Height = photoH;
            ThumbnailImage.Width = photoW;
            ThumbnailImage.Height = photoH;

            // Concentric 7.5 DIP rounded clip matching GlassFrame (radius 11 - inset 3.5)
            var clip = new RectangleGeometry(new Rect(0, 0, photoW, photoH), 7.5, 7.5);
            clip.Freeze();
            PhotoViewport.Clip = clip;
        }

        // Pivot scale & swing rotation precisely around the clothespin rope slot (center-top, y = 9.5 DIP)
        var pivotX = cardW * 0.5;
        const double pivotY = 9.5;
        CardScale.CenterX = pivotX;
        CardScale.CenterY = pivotY;
        CardRotate.CenterX = pivotX;
        CardRotate.CenterY = pivotY;

        if (!string.Equals(_loadedFilePath, item.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            _loadedFilePath = item.FilePath;
            LoadThumbnailAsync(item.FilePath, item.PixelWidth, item.PixelHeight);
        }

        UpdateVisualState();
    }

    public void UpdateVisualState()
    {
        ClipBody.Background = Item.IsPinned ? SpaceGreyClipBrush : SilverMetalClipBrush;
        SelectionDot.Visibility = Item.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        GlassFrame.BorderBrush = ResolveFrameBorderBrush();
        GlassFrame.BorderThickness = Item.IsSelected ? new Thickness(2.2) : new Thickness(0.85);
        // Keep BorderThickness + Padding constant (4.35 DIP) so selecting never squeezes PhotoViewport
        GlassFrame.Padding = Item.IsSelected ? new Thickness(2.15) : new Thickness(3.5);
        SoftShadowGroup.Opacity = Physics.IsHovered ? 1.0 : 0.82;
    }

    public void SetRopeOverlayHidden(bool hidden)
    {
        _isHiddenForRopeOverlay = hidden;
        IsHitTestVisible = !hidden;
        ApplyEffectiveOpacity();
    }

    public void SetBaseLayoutPosition(double x, double y, double edgeOpacity = 1.0)
    {
        LayoutX = x;
        LayoutY = y;
        _edgeFadeOpacity = edgeOpacity;

        if (Math.Abs(CardTranslate.X - x) > 0.05)
        {
            CardTranslate.X = x;
        }

        var targetY = y + Physics.LiftY + (Item.IsSelected ? -4.0 : 0.0);
        if (Math.Abs(CardTranslate.Y - targetY) > 0.05)
        {
            CardTranslate.Y = targetY;
        }

        ApplyEffectiveOpacity();
    }

    public void ClearHoverStateForScroll()
    {
        _hasLastParentMouseX = false;
        if (!Physics.IsHovered)
        {
            return;
        }

        Physics.SetHovered(false);
        GlassFrame.BorderBrush = ResolveFrameBorderBrush();
        SoftShadowGroup.Opacity = 0.82;
    }

    public void PrepareStaggeredEntrance(double delaySeconds, double directionSign)
    {
        _dropStaggerDelayRemaining = Math.Max(0, delaySeconds);
        Physics.TriggerRevealDrop(directionSign);
    }

    public void SetDragDetaching(bool detaching)
    {
        _isDragDetaching = detaching;
        var targetOpacity = detaching ? 0.42 : (_isHiddenForRopeOverlay ? 0.0 : _edgeFadeOpacity);
        BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(detaching ? 90 : 180)));
        if (!detaching)
        {
            Physics.ApplySwingImpulse(16, isHoverBrush: true);
            InteractionActivity?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Advances per-card spring physics by one frame and updates transforms only when changed.
    /// Returns true while this card still has active motion and needs further frames.
    /// </summary>
    public bool ApplyPhysicsFrame(double deltaSeconds, double elapsedSeconds, bool includeBreeze)
    {
        if (_dropStaggerDelayRemaining > 0)
        {
            _dropStaggerDelayRemaining = Math.Max(0, _dropStaggerDelayRemaining - deltaSeconds);
            if (_dropStaggerDelayRemaining > 0)
            {
                return true;
            }
        }

        Physics.Step(deltaSeconds, elapsedSeconds, includeBreeze);

        var scale = Physics.Scale;
        if (Math.Abs(CardScale.ScaleX - scale) > 0.0005)
        {
            CardScale.ScaleX = scale;
            CardScale.ScaleY = scale;
        }

        var angle = Physics.AngleDegrees + _organicTiltDegrees;
        if (Math.Abs(CardRotate.Angle - angle) > 0.01)
        {
            CardRotate.Angle = angle;
        }

        if (Math.Abs(CardTranslate.X - LayoutX) > 0.05)
        {
            CardTranslate.X = LayoutX;
        }

        var targetY = LayoutY + Physics.LiftY + (Item.IsSelected ? -4.0 : 0.0);
        if (Math.Abs(CardTranslate.Y - targetY) > 0.05)
        {
            CardTranslate.Y = targetY;
        }

        return includeBreeze || !Physics.IsSettled();
    }

    public void PlayCopyConfirmation()
    {
        Physics.TriggerCopyPop();
        InteractionActivity?.Invoke(this, EventArgs.Empty);

        GlassFrame.BorderBrush = CopiedBorderBrush;

        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.92, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
        anim.Completed += (_, _) => GlassFrame.BorderBrush = ResolveFrameBorderBrush();
        CopyFlashOverlay.BeginAnimation(OpacityProperty, anim);
    }

    private void ApplyEffectiveOpacity()
    {
        if (_isDragDetaching)
        {
            return;
        }

        var target = _isHiddenForRopeOverlay ? 0.0 : _edgeFadeOpacity;
        if (Math.Abs(Opacity - target) > 0.01)
        {
            // Clear any completed opacity animation before setting local opacity directly.
            BeginAnimation(OpacityProperty, null);
            Opacity = target;
        }
    }

    private void OnHoldTimerTick(object? sender, EventArgs e)
    {
        _holdTimer.Stop();
        if (!_isPointerDown || _dragTriggered)
        {
            return;
        }

        _longPressTriggered = true;
        _isPointerDown = false;
        Physics.SetPressed(false);
        GlassFrame.BorderBrush = HoldArmedBorderBrush;
        Physics.TriggerCopyPop();
        LongPressed?.Invoke(this, Item);
        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(260);
            if (!_disposed)
            {
                GlassFrame.BorderBrush = ResolveFrameBorderBrush();
            }
        });
    }

    private Brush ResolveFrameBorderBrush()
    {
        if (Item.IsSelected) return SelectedBorderBrush;
        if (Physics.IsHovered) return HoverBorderBrush;
        return RestingBorderBrush;
    }

    private void LoadThumbnailAsync(string path, int pixelWidth, int pixelHeight)
    {
        _thumbLoadCts?.Cancel();
        _thumbLoadCts?.Dispose();
        _thumbLoadCts = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            ThumbnailImage.Source = null;
            return;
        }

        if (ThumbnailCache.TryGetCached(path, out var cached) && cached is not null)
        {
            ThumbnailImage.Source = cached;
            return;
        }

        var cts = new CancellationTokenSource();
        _thumbLoadCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            var bmp = await ThumbnailCache.LoadAsync(path, pixelWidth, pixelHeight, token).ConfigureAwait(false);
            if (bmp is null || token.IsCancellationRequested || _disposed)
            {
                return;
            }

            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested && !_disposed &&
                    string.Equals(_loadedFilePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    ThumbnailImage.Source = bmp;
                }
            }, DispatcherPriority.Background);
        }, token);
    }

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        var scrolling = IsScrollingActiveProvider?.Invoke() == true;
        if (!scrolling)
        {
            Physics.SetHovered(true);
            GlassFrame.BorderBrush = ResolveFrameBorderBrush();
            SoftShadowGroup.Opacity = 1.0;
            InteractionActivity?.Invoke(this, EventArgs.Empty);
        }

        if (Parent is IInputElement parentInput)
        {
            _lastParentMouseX = e.GetPosition(parentInput).X;
            _hasLastParentMouseX = !scrolling;
        }
        else
        {
            _hasLastParentMouseX = false;
        }

        HoverChanged?.Invoke(this, Item);
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        _holdTimer.Stop();
        Physics.SetHovered(false);
        Physics.SetPressed(false);
        _isPointerDown = false;
        _hasLastParentMouseX = false;
        GlassFrame.BorderBrush = ResolveFrameBorderBrush();
        SoftShadowGroup.Opacity = 0.82;
        HoverChanged?.Invoke(this, null);
        InteractionActivity?.Invoke(this, EventArgs.Empty);
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        var scrolling = IsScrollingActiveProvider?.Invoke() == true;

        if (scrolling)
        {
            _hasLastParentMouseX = false;
        }
        else
        {
            if (!Physics.IsHovered)
            {
                Physics.SetHovered(true);
                GlassFrame.BorderBrush = ResolveFrameBorderBrush();
                SoftShadowGroup.Opacity = 1.0;
                InteractionActivity?.Invoke(this, EventArgs.Empty);
            }

            // Measure pointer velocity in stationary parent (LineCanvas) coordinates so card movement
            // or rotation never generates phantom opposite-direction brush impulses.
            if (Parent is IInputElement parentInput)
            {
                var parentX = e.GetPosition(parentInput).X;
                if (_hasLastParentMouseX && !_isPointerDown)
                {
                    var dx = parentX - _lastParentMouseX;
                    if (Math.Abs(dx) > 1.8)
                    {
                        var dampedDx = Math.Clamp(dx, -8.0, 8.0);
                        Physics.ApplySwingImpulse(-dampedDx * 0.22, isHoverBrush: true);
                        InteractionActivity?.Invoke(this, EventArgs.Empty);
                    }
                }
                _lastParentMouseX = parentX;
                _hasLastParentMouseX = true;
            }
        }

        if (!_isPointerDown || _dragTriggered || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _pressOrigin.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(pos.Y - _pressOrigin.Y) >= SystemParameters.MinimumVerticalDragDistance)
        {
            _holdTimer.Stop();
            _dragTriggered = true;
            _isPointerDown = false;
            Physics.SetPressed(false);
            DragRequested?.Invoke(this, Item);
        }
    }

    private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle)
        {
            _holdTimer.Stop();
            MiddleClicked?.Invoke(this, Item);
            e.Handled = true;
        }
    }

    private void OnCardMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _holdTimer.Stop();
            _isPointerDown = false;
            _dragTriggered = false;
            _longPressTriggered = false;
            Physics.SetPressed(false);
            DoubleClicked?.Invoke(this, Item);
            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        _dragTriggered = false;
        _longPressTriggered = false;
        _pressOrigin = e.GetPosition(this);
        _pressModifiers = Keyboard.Modifiers;
        Physics.SetPressed(true);
        if (_pressModifiers == ModifierKeys.None)
        {
            _holdTimer.Stop();
            _holdTimer.Start();
        }
        InteractionActivity?.Invoke(this, EventArgs.Empty);
    }

    private void OnCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _holdTimer.Stop();
        if (!_isPointerDown)
        {
            return;
        }

        _isPointerDown = false;
        Physics.SetPressed(false);
        InteractionActivity?.Invoke(this, EventArgs.Empty);

        if (!_dragTriggered && !_longPressTriggered)
        {
            SingleClicked?.Invoke(this, (Item, _pressModifiers));
        }
    }

    private void OnCardMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        _holdTimer.Stop();
        ContextMenuRequested?.Invoke(this, (this, Item));
        e.Handled = true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _holdTimer.Stop();
        _holdTimer.Tick -= OnHoldTimerTick;
        _thumbLoadCts?.Cancel();
        _thumbLoadCts?.Dispose();
        _thumbLoadCts = null;
        ThumbnailImage.Source = null;
        IsScrollingActiveProvider = null;
    }

    private static LinearGradientBrush CreateHorizontalMetalBrush(Color c0, Color c1, Color c2, Color c3)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        brush.GradientStops.Add(new GradientStop(c0, 0.0));
        brush.GradientStops.Add(new GradientStop(c1, 0.35));
        brush.GradientStops.Add(new GradientStop(c2, 0.65));
        brush.GradientStops.Add(new GradientStop(c3, 1.0));
        return brush;
    }
}
