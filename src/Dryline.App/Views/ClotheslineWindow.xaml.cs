using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Core.Physics;
using Dryline.Platform.DragDrop;
using Dryline.Platform.Input;
using Dryline.Platform.Windowing;
using Dryline.ViewModel;

namespace Dryline.App.Views;

public partial class ClotheslineWindow : Window
{
    private const double ExpandedDipHeight = 286;
    private const double HintDipHeight = 8;
    private const double RetractedOffsetY = -298;
    private const double RopeAnchorY = CatenaryCurve.DefaultAnchorY;
    private const double PinAboveRope = 9.5;
    private const double CardGap = 20.0;
    private const double KnotGap = 32.0;
    private const double SidePadding = 36.0;
    private const double ViewportCullMarginDip = 48.0;
    private const double OverflowEdgeFadeDip = 28.0;

    private readonly ClotheslineViewModel _viewModel;
    private readonly FullScreenAnimationWindow _effectsWindow;
    private readonly IAppLogger _logger;
    private readonly NonActivatingWindowBehavior _nonActivating = new();
    // Matched to Tendedero LineView reveal spring (.spring(response: 0.42, dampingFraction: 0.82))
    private readonly SpringDamper1D _dropSpring = new(RetractedOffsetY, stiffness: 224, damping: 24.5);
    private readonly SpringDamper1D _scrollSpring = new(0.0, stiffness: 240, damping: 30);
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private readonly DispatcherTimer _retractGraceTimer;
    private readonly DispatcherTimer _peekTimer;
    private readonly List<PeggedCardControl> _cardControls = new();
    private readonly Dictionary<string, PeggedCardControl> _cardPool = new(StringComparer.Ordinal);
    private readonly List<double> _cardBaseX = new();

    private nint _hwnd;
    private MonitorInfo? _activeMonitor;
    private double _lastFrameSeconds;
    private double _scrollQuietUntilSeconds;
    private bool _renderingHooked;
    private bool _isDraggingCard;
    private bool _isContextMenuOpen;
    private ContextMenu? _activeCardContextMenu;
    private bool _isHoveringEmptyRope;
    private bool _pointerInZone;
    private bool _hideEmptyRopeAfterBreak;
    private double _totalContentWidth;
    private double _maxScrollOffset;
    private bool _hasKnot;
    private double _baseKnotX;
    private double _currentKnotX;
    private readonly RectangleGeometry _gripClip = new();
    private double _lastRopeGeometryWidth = -1;
    private double _lastRopeClipWidth = -1;
    private bool _lastRopeHovered;
    private string? _lastClippedItemId;
    private DrylineItemViewModel? _hoveredItem;
    private Point _ropeDragOriginDip;
    private HashSet<string>? _ropeOverlayIds;

    public ClotheslineWindow(
        ClotheslineViewModel viewModel,
        FullScreenAnimationWindow effectsWindow,
        IAppLogger logger)
    {
        InitializeComponent();
        RopeGrip.Clip = _gripClip;
        _viewModel = viewModel;
        _effectsWindow = effectsWindow;
        _logger = logger;
        DataContext = viewModel;

        _retractGraceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(240)
        };
        _retractGraceTimer.Tick += (_, _) =>
        {
            _retractGraceTimer.Stop();
            if (CanAutoRetract())
            {
                Retract();
            }
        };

        _peekTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(2100)
        };
        _peekTimer.Tick += (_, _) =>
        {
            _peekTimer.Stop();
            if (_viewModel.IsExpanded && CanAutoRetract())
            {
                Retract();
            }
        };

        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => LayoutHangingElements();
        Closed += (_, _) =>
        {
            _retractGraceTimer.Stop();
            _peekTimer.Stop();
            DetachRendering();
            foreach (var card in _cardPool.Values)
            {
                DetachCardHandlers(card);
                card.Dispose();
            }
            _cardPool.Clear();
            _cardControls.Clear();
        };
        Deactivated += (_, _) =>
        {
            if (_activeCardContextMenu is { IsOpen: true })
            {
                _activeCardContextMenu.IsOpen = false;
            }
        };

        _viewModel.ItemsLayoutChanged += (_, _) => Dispatcher.InvokeAsync(RebuildCards);
        _viewModel.SelectionChanged += (_, _) => Dispatcher.InvokeAsync(RefreshSelectionVisuals);
        _viewModel.ItemAdded += (_, item) =>
        {
            _lastClippedItemId = item.Id;
            _hideEmptyRopeAfterBreak = false;
            Dispatcher.InvokeAsync(EnsureRenderingHooked);
        };
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ClotheslineViewModel.HasItems))
            {
                Dispatcher.InvokeAsync(UpdateRetractedHintVisibility);
            }
            else if (e.PropertyName == nameof(ClotheslineViewModel.IsOcrIndexing))
            {
                Dispatcher.InvokeAsync(UpdateEmptyStateVisuals);
            }
        };
    }

    public event EventHandler? Expanded;
    public event EventHandler<DrylineItemViewModel>? SaveRequested;
    public event EventHandler? Retracted;
    public event EventHandler<DrylineItemViewModel>? PreviewRequested;
    public event EventHandler<DrylineItemViewModel>? HoldRequested;
    public event EventHandler? UndoBlocked;

    public bool IsLineExpanded => _viewModel.IsExpanded;

    private bool IsRopeInteractionActive => _ropeOverlayIds is not null || _effectsWindow.IsRopeActive;

    private bool IsScrollActive =>
        _frameClock.Elapsed.TotalSeconds < _scrollQuietUntilSeconds
        || Math.Abs(_scrollSpring.Velocity) > 12.0;

    private bool CanAutoRetract() =>
        !_captureSuspended
        && !_isDraggingCard
        && !_isContextMenuOpen
        && !_viewModel.IsSearchOpen
        && !IsRopeInteractionActive
        && !_pointerInZone
        && !LineContainer.IsMouseOver;

    internal void ObservePointer(PixelPoint cursor, bool pressed)
    {
        if (_captureSuspended || !_viewModel.IsExpanded || _activeMonitor is not { } screen) return;

        // Keep the line open while crossing gaps, without putting a window
        // surface over the application that should receive the click.
        var inside = screen.Bounds.Contains(cursor) &&
            cursor.Y - screen.Bounds.Top < ExpandedDipHeight * screen.DpiScaleY;
        if (_pointerInZone != inside)
        {
            _pointerInZone = inside;
            if (inside) _retractGraceTimer.Stop();
            else if (CanAutoRetract() && !_peekTimer.IsEnabled) _retractGraceTimer.Start();
        }
        if (!pressed || _isDraggingCard || _isContextMenuOpen || IsRopeInteractionActive ||
            IsMouseCaptureWithin) return;
        if (inside && LineContainer.InputHitTest(LineContainer.PointFromScreen(new Point(cursor.X, cursor.Y))) is not null)
            return;
        Retract();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = _nonActivating.Apply(this);
        RebuildCards();
        _logger.Info("Window", $"SourceInitialized hwnd=0x{_hwnd:X}, NonActivating={NonActivatingWindowBehavior.HasNonActivatingStyle(_hwnd)}");
    }

    public void PositionOnMonitor(MonitorInfo monitor, bool showWindow = false)
    {
        _activeMonitor = monitor;
        var logicalHeight = _viewModel.IsExpanded
            ? ExpandedDipHeight
            : (_viewModel.HasItems ? HintDipHeight : 1);

        if (_hwnd != nint.Zero)
        {
            var physicalHeight = Math.Max(1, (int)Math.Ceiling(logicalHeight * monitor.DpiScaleY));
            NonActivatingWindowBehavior.SetPhysicalBoundsTopmost(
                _hwnd,
                monitor.Bounds.Left,
                monitor.Bounds.Top,
                monitor.Bounds.Width,
                physicalHeight,
                showWindow);
        }
        else
        {
            Left = monitor.DipLeft;
            Top = monitor.DipTop;
            Width = monitor.DipWidth;
            Height = logicalHeight;
        }

        LayoutHangingElements();
    }

    public void Expand(MonitorInfo monitor, bool focusSearch = false)
    {
        _retractGraceTimer.Stop();
        _peekTimer.Stop();
        _activeMonitor = monitor;
        _hideEmptyRopeAfterBreak = false;

        var wasAlreadyExpanded = _viewModel.IsExpanded;
        _viewModel.IsExpanded = true;
        TopEdgeHint.Visibility = Visibility.Collapsed;
        LineContainer.Visibility = Visibility.Visible;

        if (!IsVisible)
        {
            Left = monitor.DipLeft;
            Top = monitor.DipTop;
            Width = monitor.DipWidth;
            Height = ExpandedDipHeight;
            Show();
        }

        PositionOnMonitor(monitor, showWindow: true);

        // Graceful Tendedero reveal spring (response ~0.42s, dampingRatio ~0.82)
        _dropSpring.Stiffness = 224;
        _dropSpring.Damping = 24.5;
        _dropSpring.Target = 0;

        if (!wasAlreadyExpanded)
        {
            var visibleRank = 0;
            for (var i = 0; i < _cardControls.Count; i++)
            {
                var card = _cardControls[i];
                if (card.Visibility != Visibility.Visible)
                {
                    continue;
                }

                var sign = (visibleRank % 2 == 0) ? 1.0 : -1.0;
                var stagger = Math.Min(visibleRank * 0.022, 0.12);
                card.PrepareStaggeredEntrance(stagger, sign);
                visibleRank++;
            }
            Expanded?.Invoke(this, EventArgs.Empty);
        }

        if (focusSearch)
        {
            OpenSearchOverlay();
        }

        UpdateEmptyStateVisuals();
        EnsureRenderingHooked();
    }

    public void Peek(MonitorInfo monitor, int durationMs = 2100)
    {
        // Keep a manually opened line (and any search or drag) on its current screen.
        if (_viewModel.IsExpanded && !_peekTimer.IsEnabled) return;
        if (!_viewModel.IsExpanded) Expand(monitor);
        _retractGraceTimer.Stop();
        _peekTimer.Stop();
        _peekTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        _peekTimer.Start();
    }

    private bool _captureSuspended;
    private DispatcherTimer? _pausedRetraction;

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    internal void SuspendForCapture()
    {
        if (_captureSuspended) return;
        _captureSuspended = true;
        if (_viewModel.IsExpanded)
        {
            // Keep the visible cards in the frozen desktop. Selection clicks
            // belong to the capture overlay, not to the line underneath it.
            _pausedRetraction = _peekTimer.IsEnabled ? _peekTimer :
                _retractGraceTimer.IsEnabled ? _retractGraceTimer : null;
            _peekTimer.Stop();
            _retractGraceTimer.Stop();
            return;
        }

        // Once the user has dismissed the line, omit both the trailing
        // animation and the small top-edge hint from the next screenshot.
        DetachRendering();
        _dropSpring.SnapTo(RetractedOffsetY);
        LineTranslate.Y = RetractedOffsetY;
        LineContainer.Visibility = Visibility.Collapsed;
        if (IsVisible)
        {
            Hide();
            DwmFlush();
        }
    }

    internal void ResumeAfterCapture()
    {
        if (!_captureSuspended) return;
        _captureSuspended = false;
        if (_viewModel.IsExpanded) _pausedRetraction?.Start();
        else UpdateRetractedHintVisibility();
        _pausedRetraction = null;
    }

    public void Retract()
    {
        _retractGraceTimer.Stop();
        _peekTimer.Stop();
        InterruptActiveRopePull();
        CloseSearchOverlay();
        _viewModel.ClearSelection();

        if (!_viewModel.IsExpanded)
        {
            return;
        }

        // Crisp Tendedero tuck-away (~0.22s)
        _dropSpring.Stiffness = 380;
        _dropSpring.Damping = 38;
        _viewModel.IsExpanded = false;
        _pointerInZone = false;
        _dropSpring.Target = RetractedOffsetY;
        EnsureRenderingHooked();
        Retracted?.Invoke(this, EventArgs.Empty);
    }

    public void Toggle(MonitorInfo monitor)
    {
        if (_viewModel.IsExpanded)
        {
            Retract();
        }
        else
        {
            Expand(monitor);
        }
    }

    public void OpenSearchOverlay()
    {
        InterruptActiveRopePull();
        _viewModel.IsSearchOpen = true;
        SearchCapsule.Visibility = Visibility.Visible;
        _nonActivating.SetAllowActivation(_hwnd, allow: true);
        Activate();
        SearchTextBox.Focus();
        SearchTextBox.SelectAll();
        UpdateEmptyStateVisuals();
    }

    public void CloseSearchOverlay()
    {
        if (!_viewModel.IsSearchOpen)
        {
            return;
        }

        _viewModel.IsSearchOpen = false;
        SearchCapsule.Visibility = Visibility.Collapsed;
        _nonActivating.SetAllowActivation(_hwnd, allow: false);
        UpdateEmptyStateVisuals();
    }

    /// <summary>
    /// Incrementally reconciles card controls against ViewModel.Items, reusing existing
    /// PeggedCardControl instances (and their cached thumbnails & physics) instead of
    /// destroying and re-decoding all thumbnails on every item addition/removal/pin.
    /// </summary>
    private void RebuildCards()
    {
        var activeIds = new HashSet<string>(_viewModel.Items.Count, StringComparer.Ordinal);
        for (var i = 0; i < _viewModel.Items.Count; i++)
        {
            activeIds.Add(_viewModel.Items[i].Id);
        }

        // Dispose and remove only cards that are no longer present in the visible collection.
        List<string>? toRemove = null;
        foreach (var (id, existingCard) in _cardPool)
        {
            if (!activeIds.Contains(id))
            {
                toRemove ??= new List<string>();
                toRemove.Add(id);
                LineCanvas.Children.Remove(existingCard);
                DetachCardHandlers(existingCard);
                existingCard.Dispose();
            }
        }
        if (toRemove is not null)
        {
            foreach (var id in toRemove)
            {
                _cardPool.Remove(id);
            }
        }

        if (_hoveredItem is not null && !activeIds.Contains(_hoveredItem.Id))
        {
            _hoveredItem = null;
        }

        _cardControls.Clear();
        var newlyAddedIndex = -1;

        for (var i = 0; i < _viewModel.Items.Count; i++)
        {
            var item = _viewModel.Items[i];
            if (!_cardPool.TryGetValue(item.Id, out var card))
            {
                card = new PeggedCardControl(item, seed: item.Id.GetHashCode(StringComparison.Ordinal))
                {
                    IsScrollingActiveProvider = () => IsScrollActive
                };
                AttachCardHandlers(card);
                Canvas.SetLeft(card, 0);
                Canvas.SetTop(card, 0);
                _cardPool[item.Id] = card;
                LineCanvas.Children.Add(card);
            }
            else
            {
                card.BindItem(item);
            }

            card.SetRopeOverlayHidden(_ropeOverlayIds is not null && _ropeOverlayIds.Contains(item.Id));

            if (string.Equals(item.Id, _lastClippedItemId, StringComparison.Ordinal))
            {
                card.Physics.TriggerClipInBounce(directionSign: 1.0);
                newlyAddedIndex = i;
            }

            _cardControls.Add(card);
        }

        if (newlyAddedIndex >= 0)
        {
            if (newlyAddedIndex - 1 >= 0)
            {
                _cardControls[newlyAddedIndex - 1].Physics.ApplySwingImpulse(-16, isHoverBrush: true);
            }
            if (newlyAddedIndex + 1 < _cardControls.Count)
            {
                _cardControls[newlyAddedIndex + 1].Physics.ApplySwingImpulse(16, isHoverBrush: true);
            }
            _lastClippedItemId = null;
        }

        LayoutHangingElements();
        if (newlyAddedIndex >= 0 && newlyAddedIndex == _cardControls.Count - 1 && _maxScrollOffset > 0)
        {
            // Keep the newest screenshot on the far right scrolled into view.
            _scrollSpring.Target = -_maxScrollOffset;
        }
        UpdateEmptyStateVisuals();

        if (_viewModel.IsExpanded)
        {
            EnsureRenderingHooked();
        }
    }

    private void AttachCardHandlers(PeggedCardControl card)
    {
        card.SingleClicked += OnCardSingleClicked;
        card.DoubleClicked += OnCardDoubleClicked;
        card.MiddleClicked += OnCardMiddleClicked;
        card.LongPressed += OnCardLongPressed;
        card.DragRequested += OnCardDragRequested;
        card.ContextMenuRequested += OnCardContextMenuRequested;
        card.HoverChanged += OnCardHoverChanged;
        card.InteractionActivity += OnCardInteractionActivity;
    }

    private void DetachCardHandlers(PeggedCardControl card)
    {
        card.SingleClicked -= OnCardSingleClicked;
        card.DoubleClicked -= OnCardDoubleClicked;
        card.MiddleClicked -= OnCardMiddleClicked;
        card.LongPressed -= OnCardLongPressed;
        card.DragRequested -= OnCardDragRequested;
        card.ContextMenuRequested -= OnCardContextMenuRequested;
        card.HoverChanged -= OnCardHoverChanged;
        card.InteractionActivity -= OnCardInteractionActivity;
    }

    private void OnCardLongPressed(object? sender, DrylineItemViewModel pressedItem) =>
        HoldRequested?.Invoke(this, pressedItem);

    private void OnCardHoverChanged(object? sender, DrylineItemViewModel? hovered) =>
        _hoveredItem = hovered;

    private void OnCardInteractionActivity(object? sender, EventArgs e) =>
        EnsureRenderingHooked();

    private void RefreshSelectionVisuals()
    {
        foreach (var card in _cardControls)
        {
            card.UpdateVisualState();
        }
        EnsureRenderingHooked();
    }

    private void UpdateEmptyStateVisuals()
    {
        var isSearching = _viewModel.IsSearchOpen && !string.IsNullOrWhiteSpace(_viewModel.SearchQuery);
        var hideEmptyAll = _hideEmptyRopeAfterBreak && _cardControls.Count == 0;

        RopeLayer.Visibility = hideEmptyAll ? Visibility.Collapsed : Visibility.Visible;
        RopeGrip.Visibility = !hideEmptyAll && !_viewModel.IsSearchOpen && _viewModel.UnpinnedCount > 0
            ? Visibility.Visible : Visibility.Collapsed;

        var emptySearch = isSearching && _cardControls.Count == 0;
        RopeLayer.Opacity = emptySearch ? 0.38 : 1.0;

        if (emptySearch)
        {
            var statusKey = !_viewModel.HasOcrLanguages
                ? "StrSearchNoOcrPack"
                : _viewModel.IsOcrIndexing
                    ? "StrSearchIndexing"
                    : "StrSearchNoMatches";
            SearchStatusText.Text = LocalizationManager.Get(statusKey);
            SearchStatusBadge.Visibility = Visibility.Visible;
        }
        else
        {
            SearchStatusBadge.Visibility = Visibility.Collapsed;
        }
    }

    private double ResolveViewportWidth()
    {
        if (ActualWidth > 0) return ActualWidth;
        if (RootGrid.ActualWidth > 0) return RootGrid.ActualWidth;
        if (_activeMonitor is not null && _activeMonitor.DipWidth > 0) return _activeMonitor.DipWidth;
        return Width > 0 ? Width : 1440;
    }

    private void LayoutHangingElements()
    {
        var width = ResolveViewportWidth();
        var sag = CatenaryCurve.ComputeSag(width);

        ComputeStripLayout(width);
        UpdateVisibleCardPositions(width, sag);
        UpdateRopeLayer(width, sag);
    }

    private void ComputeStripLayout(double width)
    {
        _cardBaseX.Clear();
        _hasKnot = false;
        _baseKnotX = 0;

        if (_cardControls.Count == 0)
        {
            _totalContentWidth = 0;
            _maxScrollOffset = 0;
            _currentKnotX = 0;
            _scrollSpring.SnapTo(0);
            return;
        }

        var pinnedCount = 0;
        for (var i = 0; i < _cardControls.Count; i++)
        {
            if (_cardControls[i].Item.IsPinned)
            {
                pinnedCount++;
            }
        }

        _hasKnot = pinnedCount > 0 && !_viewModel.IsSearchOpen;

        var cursor = 0.0;
        double? knotBase = null;
        for (var i = 0; i < _cardControls.Count; i++)
        {
            if (_hasKnot && i == pinnedCount)
            {
                knotBase = cursor + KnotGap * 0.5 - CardGap * 0.5;
                cursor += KnotGap;
            }

            _cardBaseX.Add(cursor);
            cursor += _cardControls[i].Width + CardGap;
        }

        if (_hasKnot && !knotBase.HasValue)
        {
            knotBase = cursor + 4.0;
        }

        _baseKnotX = knotBase ?? 0.0;
        _totalContentWidth = Math.Max(0, cursor - CardGap);

        var availableWidth = Math.Max(200, width - SidePadding * 2);
        _maxScrollOffset = Math.Max(0, _totalContentWidth - availableWidth);

        if (_maxScrollOffset <= 0)
        {
            _scrollSpring.SnapTo(0);
        }
        else
        {
            if (_scrollSpring.Target < -_maxScrollOffset) _scrollSpring.Target = -_maxScrollOffset;
            else if (_scrollSpring.Target > 0) _scrollSpring.Target = 0;

            if (_scrollSpring.Position < -_maxScrollOffset - 40) _scrollSpring.SnapTo(-_maxScrollOffset);
            else if (_scrollSpring.Position > 40) _scrollSpring.SnapTo(0);
        }
    }

    /// <summary>
    /// Fast zero-layout position pass for reveal & horizontal wheel scrolling:
    /// culls off-screen cards to Visibility.Collapsed and updates visible cards strictly via TranslateTransform.
    /// </summary>
    private void UpdateVisibleCardPositions(double width, double sag)
    {
        if (_cardControls.Count == 0)
        {
            CentralKnot.Visibility = Visibility.Collapsed;
            _currentKnotX = 0;
            return;
        }

        var availableWidth = Math.Max(200, width - SidePadding * 2);
        var originX = _totalContentWidth <= availableWidth
            ? (width - _totalContentWidth) * 0.5
            : SidePadding + _scrollSpring.Position;

        var isOverflowing = _maxScrollOffset > 0;
        var count = Math.Min(_cardControls.Count, _cardBaseX.Count);

        for (var i = 0; i < count; i++)
        {
            var card = _cardControls[i];
            var screenX = originX + _cardBaseX[i];
            var cardRight = screenX + card.Width;

            // Viewport culling: keep off-screen cards Collapsed so WPF skips layout, hit-testing,
            // physics, and layered-window rasterization completely (O(visible <= 12) regardless of item count).
            if (cardRight < -ViewportCullMarginDip || screenX > width + ViewportCullMarginDip)
            {
                if (card.Visibility != Visibility.Collapsed)
                {
                    card.ClearHoverStateForScroll();
                    card.Visibility = Visibility.Collapsed;
                }
                continue;
            }

            if (card.Visibility != Visibility.Visible)
            {
                card.Visibility = Visibility.Visible;
            }

            var centerX = screenX + card.Width * 0.5;
            var ropeY = CatenaryCurve.EvaluateY(centerX, width, RopeAnchorY, sag);
            var slope = CatenaryCurve.EvaluateSlopeAngleDegrees(centerX, width, sag);

            var edgeOpacity = 1.0;
            if (isOverflowing)
            {
                var leftFade = Math.Clamp((centerX + 12.0) / OverflowEdgeFadeDip, 0.0, 1.0);
                var rightFade = Math.Clamp((width - centerX + 12.0) / OverflowEdgeFadeDip, 0.0, 1.0);
                edgeOpacity = Math.Min(leftFade, rightFade);
            }

            card.Physics.SetRestingSlopeAngle(slope);
            card.SetBaseLayoutPosition(screenX, ropeY - PinAboveRope, edgeOpacity);
        }

        if (_hasKnot)
        {
            var knotX = originX + _baseKnotX;
            _currentKnotX = knotX;
            if (knotX >= -20 && knotX <= width + 20)
            {
                var ky = CatenaryCurve.EvaluateY(knotX, width, RopeAnchorY, sag);
                KnotTranslate.X = knotX - CentralKnot.Width * 0.5;
                KnotTranslate.Y = ky - 2.5;
                if (CentralKnot.Visibility != Visibility.Visible)
                {
                    CentralKnot.Visibility = Visibility.Visible;
                }
            }
            else if (CentralKnot.Visibility != Visibility.Collapsed)
            {
                CentralKnot.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            _currentKnotX = 0;
            if (CentralKnot.Visibility != Visibility.Collapsed)
            {
                CentralKnot.Visibility = Visibility.Collapsed;
            }
        }

        // The fixed section and the two anchors cannot be grabbed.
        var gripStart = Math.Max(0, _currentKnotX) + 12;
        _gripClip.Rect = new Rect(gripStart, 0, Math.Max(0, width - 12 - gripStart), 140);
    }

    private void UpdateRopeLayer(double width, double sag)
    {
        var clipWidth = IsRopeInteractionActive ? Math.Clamp(_currentKnotX, 0, width) : width;

        if (Math.Abs(clipWidth - _lastRopeClipWidth) > 0.5)
        {
            RopeLayer.Height = 140;
            RopeLayer.Width = clipWidth;
            _lastRopeClipWidth = clipWidth;
        }

        if (_isHoveringEmptyRope != _lastRopeHovered)
        {
            RopeMainPath.StrokeThickness = _isHoveringEmptyRope ? 1.85 : 1.4;
            _lastRopeHovered = _isHoveringEmptyRope;
        }

        if (Math.Abs(width - _lastRopeGeometryWidth) > 0.5)
        {
            _lastRopeGeometryWidth = width;
            var controlY = RopeAnchorY + sag * 2.0;
            RopeMainPath.Data = BuildFrozenQuadraticGeometry(width, RopeAnchorY, controlY);
            RopeGrip.Data = RopeMainPath.Data;
            RopeShadowPath.Data = BuildFrozenQuadraticGeometry(width, RopeAnchorY + 1.4, controlY + 1.4);
            RopeHighlightPath.Data = BuildFrozenQuadraticGeometry(width, RopeAnchorY - 0.4, controlY - 0.4);
        }
    }

    private static PathGeometry BuildFrozenQuadraticGeometry(double width, double startY, double controlY)
    {
        var figure = new PathFigure { StartPoint = new Point(-20, startY) };
        figure.Segments.Add(new QuadraticBezierSegment(
            new Point(width * 0.5, controlY),
            new Point(width + 20, startY),
            isStroked: true));

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    private bool CanGrabRopeAt(Point pos)
    {
        if (IsRopeInteractionActive || !_viewModel.IsExpanded || _viewModel.IsSearchOpen || _isDraggingCard || _isContextMenuOpen)
        {
            return false;
        }

        if (!_cardControls.Any(c => !c.Item.IsPinned))
        {
            return false;
        }

        var width = ResolveViewportWidth();
        var minGrabX = Math.Max(0, _currentKnotX) + 12.0;
        if (pos.X < minGrabX || pos.X > width - 12.0)
        {
            return false;
        }

        var ropeY = CatenaryCurve.EvaluateY(pos.X, width, RopeAnchorY);
        if (Math.Abs(pos.Y - ropeY) > 12.0)
        {
            return false;
        }

        foreach (var card in _cardControls)
        {
            if (card.Visibility != Visibility.Visible)
            {
                continue;
            }

            var left = card.LayoutX;
            var top = card.LayoutY;
            if (pos.X >= left - 4 && pos.X <= left + card.Width + 4 &&
                pos.Y >= top - 4 && pos.Y <= top + card.CardVisualHeight + 24)
            {
                return false;
            }
        }

        return true;
    }

    private void OnBandMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(LineCanvas);

        if (_effectsWindow.IsRopeDragging)
        {
            var dx = pos.X - _ropeDragOriginDip.X;
            var dyDown = pos.Y - _ropeDragOriginDip.Y;
            _effectsWindow.UpdateRopePull(dx, dyDown);
            RopeGrip.Cursor = DrylineCursors.ClosedHand;
            return;
        }

        var canGrab = CanGrabRopeAt(pos);
        if (canGrab != _isHoveringEmptyRope)
        {
            _isHoveringEmptyRope = canGrab;
            RopeGrip.Cursor = canGrab ? DrylineCursors.OpenHand : Cursors.Arrow;
            var width = ResolveViewportWidth();
            UpdateRopeLayer(width, CatenaryCurve.ComputeSag(width));
        }
    }

    private void OnBandMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(LineCanvas);
        if (_activeMonitor is not null && CanGrabRopeAt(pos))
        {
            BeginRopePullGesture(pos);
            e.Handled = true;
            return;
        }

        _viewModel.ClearSelection();
    }

    private void BeginRopePullGesture(Point grabPosDip)
    {
        if (_activeMonitor is null)
        {
            return;
        }

        _retractGraceTimer.Stop();
        _peekTimer.Stop();
        _viewModel.ClearSelection();

        var width = ResolveViewportWidth();
        var sag = CatenaryCurve.ComputeSag(width);
        var looseCards = _cardControls.Where(c => !c.Item.IsPinned).ToList();
        if (looseCards.Count == 0)
        {
            return;
        }

        _ropeDragOriginDip = grabPosDip;
        _ropeOverlayIds = new HashSet<string>(looseCards.Select(c => c.Item.Id), StringComparer.Ordinal);

        var overlayCards = new List<RopeOverlayCard>(looseCards.Count);
        foreach (var card in looseCards)
        {
            if (card.Visibility == Visibility.Visible)
            {
                var centerX = card.LayoutX + card.Width * 0.5;
                if (centerX > Math.Max(0, _currentKnotX) && centerX < width)
                {
                    var edgeFade = Math.Clamp(Math.Min(centerX, width - centerX) / 90.0, 0.0, 1.0);
                    overlayCards.Add(new RopeOverlayCard(
                        card.Item.Id,
                        card.Item.FilePath,
                        NormalizedU: centerX / width,
                        CardWidthDip: card.Width,
                        CardHeightDip: card.CardVisualHeight,
                        InitialTiltDegrees: card.CurrentAngleDegrees,
                        IsPinned: card.Item.IsPinned,
                        Opacity: edgeFade));
                }
            }

            card.SetRopeOverlayHidden(true);
        }

        var motion = new RopeMotion(width, grabPosDip.X, leftAnchorX: _currentKnotX, anchorY: RopeAnchorY, sag: sag);
        _effectsWindow.BeginRopePull(_activeMonitor, motion, overlayCards);

        RopeGrip.CaptureMouse();
        RopeGrip.Cursor = DrylineCursors.ClosedHand;
        UpdateRopeLayer(width, sag);
        EnsureRenderingHooked();
    }

    private void OnBandMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_effectsWindow.IsRopeDragging)
        {
            return;
        }

        var pos = e.GetPosition(LineCanvas);
        _effectsWindow.UpdateRopePull(pos.X - _ropeDragOriginDip.X, pos.Y - _ropeDragOriginDip.Y);
        FinishRopePullDrag(cancelled: false);
        e.Handled = true;
    }

    private void OnBandMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_effectsWindow.IsRopeDragging)
        {
            FinishRopePullDrag(cancelled: true);
            e.Handled = true;
        }
    }

    private void FinishRopePullDrag(bool cancelled)
    {
        RopeGrip.ReleaseMouseCapture();
        RopeGrip.Cursor = Cursors.Arrow;
        _isHoveringEmptyRope = false;

        var armed = !cancelled && (_effectsWindow.ActiveRopeMotion?.IsArmed == true) && !_viewModel.IsSearchOpen;
        var snapshotIds = _ropeOverlayIds?.ToArray() ?? Array.Empty<string>();

        if (armed && snapshotIds.Length > 0)
        {
            armed = _viewModel.RemoveItems(snapshotIds) > 0;
            if (armed) _logger.Info("PullToBreak", $"Rope snapped; took down {snapshotIds.Length} loose item(s).");
        }

        _effectsWindow.ReleaseRopePull(armed && snapshotIds.Length > 0, committed =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                _ropeOverlayIds = null;
                if (committed && !_viewModel.HasItems)
                {
                    _hideEmptyRopeAfterBreak = true;
                    RebuildCards();
                    Retract();
                }
                else
                {
                    RebuildCards();
                    if (CanAutoRetract())
                    {
                        _retractGraceTimer.Start();
                    }
                }
            });
        });
    }

    private void InterruptActiveRopePull()
    {
        if (!IsRopeInteractionActive)
        {
            return;
        }

        if (RopeGrip.IsMouseCaptured)
        {
            RopeGrip.ReleaseMouseCapture();
        }
        RopeGrip.Cursor = Cursors.Arrow;
        _isHoveringEmptyRope = false;
        _effectsWindow.InterruptRopePull();
        _ropeOverlayIds = null;
        RebuildCards();
    }

    private void EnsureRenderingHooked()
    {
        if (_renderingHooked)
        {
            return;
        }

        _lastFrameSeconds = _frameClock.Elapsed.TotalSeconds;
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
        var now = _frameClock.Elapsed.TotalSeconds;
        var dt = now - _lastFrameSeconds;
        _lastFrameSeconds = now;

        if (_effectsWindow.IsRopeDragging && Keyboard.IsKeyDown(Key.Escape))
        {
            FinishRopePullDrag(cancelled: true);
            return;
        }

        var y = _dropSpring.Step(dt);
        if (Math.Abs(LineTranslate.Y - y) > 0.05)
        {
            LineTranslate.Y = y;
        }

        var prevScroll = _scrollSpring.Position;
        var scrollSettledBefore = _scrollSpring.IsSettled(positionEpsilon: 0.25, velocityEpsilon: 0.8);
        _scrollSpring.Step(dt);
        var scrollSettled = _scrollSpring.IsSettled(positionEpsilon: 0.25, velocityEpsilon: 0.8);

        if (Math.Abs(_scrollSpring.Position - prevScroll) > 0.02 || (!scrollSettledBefore && scrollSettled))
        {
            if (scrollSettled)
            {
                _scrollSpring.SnapTo(_scrollSpring.Target);
            }

            var width = ResolveViewportWidth();
            var sag = CatenaryCurve.ComputeSag(width);
            UpdateVisibleCardPositions(width, sag);
        }

        // Step physics ONLY for currently visible cards and let them settle cleanly to 0 FPS idle
        // instead of burning 60-144 FPS forever with continuous layered-window DWM recomposition.
        var anyCardActive = false;
        for (var i = 0; i < _cardControls.Count; i++)
        {
            var card = _cardControls[i];
            if (card.Visibility != Visibility.Visible)
            {
                continue;
            }

            if (card.ApplyPhysicsFrame(dt, now, includeBreeze: false))
            {
                anyCardActive = true;
            }
        }

        var dropSettled = _dropSpring.IsSettled(positionEpsilon: 0.4, velocityEpsilon: 1.0);
        if (!_viewModel.IsExpanded && dropSettled)
        {
            _dropSpring.SnapTo(_dropSpring.Target);
            LineTranslate.Y = _dropSpring.Position;
            DetachRendering();
            LineContainer.Visibility = Visibility.Collapsed;
            UpdateRetractedHintVisibility();
            return;
        }

        if (_viewModel.IsExpanded && dropSettled && scrollSettled && !anyCardActive && !IsRopeInteractionActive)
        {
            _dropSpring.SnapTo(_dropSpring.Target);
            LineTranslate.Y = _dropSpring.Position;
            DetachRendering();
        }
    }

    private void UpdateRetractedHintVisibility()
    {
        if (_captureSuspended) return;
        if (_viewModel.IsExpanded)
        {
            TopEdgeHint.Visibility = Visibility.Collapsed;
            return;
        }

        if (_viewModel.HasItems)
        {
            TopEdgeHint.Visibility = Visibility.Visible;
            if (!IsVisible && _activeMonitor is not null)
            {
                Left = _activeMonitor.DipLeft;
                Top = _activeMonitor.DipTop;
                Width = _activeMonitor.DipWidth;
                Height = HintDipHeight;
                Show();
            }
            if (_activeMonitor is not null)
            {
                PositionOnMonitor(_activeMonitor, showWindow: true);
            }
        }
        else
        {
            TopEdgeHint.Visibility = Visibility.Collapsed;
            if (IsVisible)
            {
                Hide();
            }
        }
    }

    private void OnLineContainerMouseEnter(object sender, MouseEventArgs e)
    {
        _retractGraceTimer.Stop();
        _peekTimer.Stop();
    }

    private void OnLineContainerMouseLeave(object sender, MouseEventArgs e)
    {
        if (_isHoveringEmptyRope && !_effectsWindow.IsRopeDragging)
        {
            _isHoveringEmptyRope = false;
            RopeGrip.Cursor = Cursors.Arrow;
            var width = ResolveViewportWidth();
            UpdateRopeLayer(width, CatenaryCurve.ComputeSag(width));
        }

        if (_viewModel.IsExpanded && CanAutoRetract())
        {
            _retractGraceTimer.Stop();
            _retractGraceTimer.Start();
        }
    }

    private void OnLinePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_maxScrollOffset <= 0 || IsRopeInteractionActive)
        {
            return;
        }

        var delta = e.Delta * 0.95;
        var nextTarget = Math.Clamp(_scrollSpring.Target + delta, -_maxScrollOffset, 0);
        if (Math.Abs(nextTarget - _scrollSpring.Target) < 0.01 && Math.Abs(_scrollSpring.Position - nextTarget) < 0.1)
        {
            e.Handled = true;
            return;
        }

        _scrollSpring.Target = nextTarget;
        _scrollQuietUntilSeconds = _frameClock.Elapsed.TotalSeconds + 0.16;

        // Calm hover state on passing cards and apply a subtle, restrained sway ONLY to visible cards.
        var swayImpulse = -Math.Sign(delta) * 4.5;
        for (var i = 0; i < _cardControls.Count; i++)
        {
            var card = _cardControls[i];
            if (card.Visibility != Visibility.Visible)
            {
                continue;
            }

            card.ClearHoverStateForScroll();
            card.Physics.ApplySwingImpulse(swayImpulse, isHoverBrush: true);
        }

        EnsureRenderingHooked();
        e.Handled = true;
    }

    private void OnCardSingleClicked(object? sender, (DrylineItemViewModel Item, ModifierKeys Modifiers) args)
    {
        var ctrl = (args.Modifiers & ModifierKeys.Control) != 0;
        var shift = (args.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl || shift)
        {
            _viewModel.ToggleSelection(args.Item.Id, ctrl, shift);
            return;
        }

        _viewModel.ClearSelection();
        if (_viewModel.CopyItem(args.Item.Id) && sender is PeggedCardControl card)
        {
            card.PlayCopyConfirmation();
        }
    }

    private void OnCardDoubleClicked(object? sender, DrylineItemViewModel item)
    {
        PreviewRequested?.Invoke(this, item);
    }

    private void OnCardMiddleClicked(object? sender, DrylineItemViewModel item)
    {
        var idsToRemove = _viewModel.GetDragIdsFor(item.Id);
        DiscardCardsWithFullScreenFall(idsToRemove);
    }

    private void DiscardCardsWithFullScreenFall(IReadOnlyList<string> idsToRemove)
    {
        // Capture the current visuals before staging the files, animate only after commit.
        var cards = _cardControls.Where(c => c.Visibility == Visibility.Visible && idsToRemove.Contains(c.Item.Id))
            .Select(c => new DiscardFallCard(c.ThumbnailImage.Source as BitmapSource, c.LayoutX,
                c.LayoutY + LineTranslate.Y, c.Width, c.CardVisualHeight, c.CurrentAngleDegrees, c.Item.IsPinned))
            .ToArray();
        if (_viewModel.RemoveItems(idsToRemove) == 0 || _activeMonitor is null) return;
        foreach (var card in cards) _effectsWindow.PlayDiscardFall(_activeMonitor, card);
    }

    internal delegate DragDropEffects DragSelectedImages(
        DependencyObject source, IReadOnlyList<string> filePaths, out string[] offeredPaths);

    internal void OnCardDragRequested(object? sender, DrylineItemViewModel item) =>
        OnCardDragRequested(sender, item, WindowsOleDragDropHelper.BeginMultiImageDrag);

    internal void OnCardDragRequested(object? sender, DrylineItemViewModel item, DragSelectedImages performDrag)
    {
        if (_isDraggingCard || sender is not DependencyObject dragSource)
        {
            return;
        }

        var dragIds = _viewModel.GetDragIdsFor(item.Id);
        var draggedItems = dragIds.Select(_viewModel.FindItem).OfType<DrylineItemViewModel>().ToArray();
        if (draggedItems.Length == 0)
        {
            return;
        }

        var filePaths = draggedItems.Select(card => card.FilePath).ToArray();
        var affectedCards = _cardControls.Where(c => dragIds.Contains(c.Item.Id)).ToList();

        _isDraggingCard = true;
        _retractGraceTimer.Stop();
        _peekTimer.Stop();

        foreach (var card in affectedCards)
        {
            card.ClearValue(ToolTipProperty);
            card.SetDragDetaching(true);
        }

        try
        {
            string[] offeredPaths;
            try
            {
                performDrag(dragSource, filePaths, out offeredPaths);
                if (offeredPaths.Length < filePaths.Length)
                {
                    var offered = offeredPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var card in affectedCards.Where(c => !offered.Contains(c.Item.FilePath)))
                    {
                        card.SetResourceReference(ToolTipProperty, "StrCardDragFailed");
                    }
                    _logger.Warn("DragDrop", $"Skipped {filePaths.Length - offeredPaths.Length} unavailable image(s).");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                or FormatException or COMException)
            {
                foreach (var card in affectedCards)
                {
                    card.SetResourceReference(ToolTipProperty, "StrCardDragFailed");
                }
                _logger.Warn("DragDrop", $"Could not drag the selected images: {ex.Message}");
                return;
            }

            // A target can report Move before accepting the image, and the Shell can move
            // the files itself. Reconcile only the offered files that actually left.
            var movedPaths = offeredPaths.Where(BackingFileIsMissing).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _viewModel.RemoveItems(
                draggedItems.Where(card => movedPaths.Contains(card.FilePath)).Select(card => card.Id),
                sendToRecycleBin: false);
        }
        finally
        {
            _isDraggingCard = false;
            foreach (var card in affectedCards)
            {
                card.SetDragDetaching(false);
            }

            if (CanAutoRetract())
            {
                _retractGraceTimer.Start();
            }
        }
    }

    private static bool BackingFileIsMissing(string path)
    {
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex is FileNotFoundException or DirectoryNotFoundException;
        }
    }

    private void OnCardContextMenuRequested(object? sender, (FrameworkElement Anchor, DrylineItemViewModel Item) args)
    {
        var item = args.Item;
        var batchIds = _viewModel.GetDragIdsFor(item.Id);
        var isBatch = batchIds.Count > 1;

        var menu = new ContextMenu
        {
            StaysOpen = false,
            PlacementTarget = args.Anchor
        };

        var copyItem = new MenuItem
        {
            Header = LocalizationManager.Get("StrCardCopyImage"),
            InputGestureText = LocalizationManager.Get("StrGestureClick")
        };
        copyItem.Click += (_, _) =>
        {
            if (_viewModel.CopyItem(item.Id) && sender is PeggedCardControl card)
            {
                card.PlayCopyConfirmation();
            }
        };

        var previewItem = new MenuItem
        {
            Header = LocalizationManager.Get("StrCardPreview"),
            InputGestureText = LocalizationManager.Get("StrGestureDoubleClick")
        };
        previewItem.Click += (_, _) => PreviewRequested?.Invoke(this, item);

        var holdItem = new MenuItem
        {
            Header = LocalizationManager.Get("StrCardHold"),
            InputGestureText = LocalizationManager.Get("StrGestureLongPress")
        };
        holdItem.Click += (_, _) => HoldRequested?.Invoke(this, item);

        var pinItem = new MenuItem
        {
            Header = item.IsPinned
                ? LocalizationManager.Get("StrCardUnpin")
                : LocalizationManager.Get("StrCardPin")
        };
        pinItem.Click += (_, _) => _viewModel.TogglePin(item.Id);

        var saveItem = new MenuItem { Header = LocalizationManager.Get("StrSaveImageAs") };
        saveItem.Click += (_, _) => SaveRequested?.Invoke(this, item);

        var copyPathItem = new MenuItem { Header = LocalizationManager.Get("StrCardCopyPath") };
        copyPathItem.Click += (_, _) => _viewModel.CopyText(item.FilePath);

        var revealItem = new MenuItem { Header = LocalizationManager.Get("StrCardRevealExplorer") };
        revealItem.Click += (_, _) => RevealInExplorer(item.FilePath);

        var removeItem = new MenuItem
        {
            Header = isBatch
                ? LocalizationManager.Format("StrCardMoveToTrashBatchFormat", batchIds.Count)
                : LocalizationManager.Get("StrCardMoveToTrash"),
            InputGestureText = LocalizationManager.Get("StrGestureMiddleClick")
        };
        removeItem.Click += (_, _) => DiscardCardsWithFullScreenFall(batchIds);

        menu.Items.Add(copyItem);
        menu.Items.Add(previewItem);
        menu.Items.Add(holdItem);
        menu.Items.Add(pinItem);
        menu.Items.Add(new Separator());
        if (!isBatch) menu.Items.Add(saveItem);
        menu.Items.Add(copyPathItem);
        menu.Items.Add(revealItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(removeItem);

        if (_viewModel.CanUndo)
        {
            var undoItem = new MenuItem
            {
                Header = LocalizationManager.Get("StrCardUndo"),
                InputGestureText = "Ctrl+Z"
            };
            undoItem.Click += (_, _) => RequestUndo();
            menu.Items.Add(undoItem);
        }

        menu.Opened += (_, _) =>
        {
            _isContextMenuOpen = true;
            _retractGraceTimer.Stop();
            _peekTimer.Stop();
        };
        menu.Closed += (_, _) =>
        {
            _activeCardContextMenu = null;
            _isContextMenuOpen = false;
            if (!_viewModel.IsSearchOpen)
            {
                _nonActivating.SetAllowActivation(_hwnd, allow: false);
            }
            if (CanAutoRetract())
            {
                _retractGraceTimer.Start();
            }
        };

        _activeCardContextMenu = menu;
        _nonActivating.SetAllowActivation(_hwnd, allow: true);
        NonActivatingWindowBehavior.FocusForPopupMenu(_hwnd);
        Activate();
        args.Anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private static void RevealInExplorer(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{filePath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors.
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_effectsWindow.IsRopeDragging)
            {
                FinishRopePullDrag(cancelled: true);
            }
            else if (_viewModel.IsSearchOpen)
            {
                CloseSearchOverlay();
            }
            else if (_viewModel.HasSelection)
            {
                _viewModel.ClearSelection();
            }
            else
            {
                Retract();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Space && !_viewModel.IsSearchOpen && _hoveredItem is not null)
        {
            PreviewRequested?.Invoke(this, _hoveredItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && !_viewModel.IsSearchOpen)
        {
            if (RequestUndo())
            {
                e.Handled = true;
            }
        }
        else if ((e.Key == Key.Delete || e.Key == Key.Back) && !_viewModel.IsSearchOpen)
        {
            if (_viewModel.HasSelection)
            {
                var ids = _viewModel.Items.Where(i => i.IsSelected).Select(i => i.Id).ToArray();
                DiscardCardsWithFullScreenFall(ids);
                e.Handled = true;
            }
            else if (_hoveredItem is not null)
            {
                DiscardCardsWithFullScreenFall(new[] { _hoveredItem.Id });
                e.Handled = true;
            }
        }
    }

    private bool RequestUndo()
    {
        if (_viewModel.UndoRemove())
        {
            return true;
        }

        if (_viewModel.CanUndo)
        {
            UndoBlocked?.Invoke(this, EventArgs.Empty);
        }
        return false;
    }

    private void OnSearchTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseSearchOverlay();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _viewModel.Items.Count > 0)
        {
            var first = _viewModel.Items[0];
            if (_viewModel.CopyItem(first.Id))
            {
                CloseSearchOverlay();
                Retract();
            }
            e.Handled = true;
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files)
        {
            return;
        }

        foreach (var path in files)
        {
            TryIngestDroppedImageFile(path);
        }
    }

    private void TryIngestDroppedImageFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var rawBytes = File.ReadAllBytes(path);
                using var ms = new MemoryStream(rawBytes);
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];

                byte[] pngBytes;
                if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    pngBytes = rawBytes;
                }
                else
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(frame));
                    using var outMs = new MemoryStream();
                    encoder.Save(outMs);
                    pngBytes = outMs.ToArray();
                }

                var captured = new CapturedImage(
                    pngBytes,
                    frame.PixelWidth,
                    frame.PixelHeight,
                    Convert.ToHexString(SHA256.HashData(pngBytes)));

                Dispatcher.InvokeAsync(() => _viewModel.IngestCapturedImage(captured, CaptureSource.FileDrop));
            }
            catch (Exception ex)
            {
                _logger.Warn("Drop", $"Could not hang dropped file {path}: {ex.Message}");
            }
        });
    }
}
