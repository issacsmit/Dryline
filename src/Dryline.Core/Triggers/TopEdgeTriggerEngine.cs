using Dryline.Core.Models;

namespace Dryline.Core.Triggers;

public readonly record struct TopEdgeSample(
    PixelPoint Cursor,
    MonitorInfo? ActiveMonitor,
    int RawDeltaY,
    bool AnyMouseButtonDown,
    bool IsFullscreenActive,
    bool IsDraggingImage,
    TimeSpan Timestamp);

public readonly record struct TriggerDecision(
    bool ShouldReveal,
    MonitorInfo? TargetMonitor,
    string Reason)
{
    public static TriggerDecision None => new(false, null, string.Empty);

    public static TriggerDecision Reveal(MonitorInfo monitor, string reason) =>
        new(true, monitor, reason);
}

/// <summary>
/// Pure deterministic state machine for top-edge reveal supporting both Short Dwell
/// and Edge Push trigger modes with anti-accidental-trigger suppression.
/// </summary>
public sealed class TopEdgeTriggerEngine
{
    private readonly Queue<(TimeSpan Timestamp, long UpwardUnits)> _pushSamples = new();
    private TopEdgeTriggerConfig _config;
    private TimeSpan? _dwellStart;
    private string? _dwellMonitorId;
    private TimeSpan _cooldownUntil = TimeSpan.MinValue;
    private bool _isExpanded;
    private long _accumulatedPushUnits;
    private TimeSpan _lastSample = TimeSpan.MinValue;

    public TopEdgeTriggerEngine(TopEdgeTriggerConfig? config = null)
    {
        _config = config ?? new TopEdgeTriggerConfig();
    }

    public TopEdgeTriggerConfig Config => _config;
    public bool IsExpanded => _isExpanded;
    public bool IsDwellPending => _dwellStart.HasValue;

    public void UpdateConfig(TopEdgeTriggerConfig config)
    {
        _config = config;
        ResetTracking();
    }

    public void NotifyExpanded(TimeSpan timestamp)
    {
        _isExpanded = true;
        ResetTracking();
    }

    public void NotifyRetracted(TimeSpan timestamp)
    {
        _isExpanded = false;
        var cooldown = TimeSpan.FromMilliseconds(Math.Max(0, _config.PostRetractCooldownMs));
        _cooldownUntil = timestamp > TimeSpan.MaxValue - cooldown ? TimeSpan.MaxValue : timestamp + cooldown;
        _lastSample = timestamp;
        ResetTracking();
    }

    public bool IsInHotZone(PixelPoint cursor, MonitorInfo monitor)
    {
        if (!monitor.Bounds.Contains(cursor))
        {
            return false;
        }
        double startX;
        double endX;

        if (_config.HotZoneWidthDip is > 0 and var widthDip)
        {
            var scaleX = monitor.DpiScaleX > 0 ? monitor.DpiScaleX : 1.0;
            var halfWidthPx = Math.Round(widthDip * scaleX * 0.5);
            var centerX = (long)monitor.Bounds.Left + (monitor.Bounds.Width / 2);
            startX = centerX - halfWidthPx;
            endX = centerX + halfWidthPx;
        }
        else
        {
            startX = monitor.Bounds.Left + Math.Round(monitor.Bounds.Width * _config.HotZoneStartRatio);
            endX = monitor.Bounds.Left + Math.Round(monitor.Bounds.Width * _config.HotZoneEndRatio);
        }

        var scaleY = monitor.DpiScaleY > 0 ? monitor.DpiScaleY : 1.0;
        var thicknessPx = Math.Max(Math.Max(0, _config.HotZoneThicknessPx), (int)Math.Ceiling(2.5 * scaleY));
        var maxY = (long)monitor.Bounds.Top + thicknessPx;

        return cursor.X >= startX
               && cursor.X <= endX
               && cursor.Y >= monitor.Bounds.Top
               && cursor.Y <= maxY;
    }

    public TriggerDecision Evaluate(TopEdgeSample sample)
    {
        if (sample.Timestamp < _lastSample)
        {
            ResetTracking();
            _cooldownUntil = TimeSpan.MinValue;
        }
        _lastSample = sample.Timestamp;

        if (_isExpanded || sample.ActiveMonitor is null)
        {
            ResetTracking();
            return TriggerDecision.None;
        }

        if (sample.Timestamp < _cooldownUntil && !sample.IsDraggingImage)
        {
            ResetTracking();
            return TriggerDecision.None;
        }

        if (sample.IsFullscreenActive)
        {
            ResetTracking();
            return TriggerDecision.None;
        }

        if (sample.AnyMouseButtonDown && !sample.IsDraggingImage)
        {
            ResetTracking();
            return TriggerDecision.None;
        }

        var monitor = sample.ActiveMonitor;
        if (!IsInHotZone(sample.Cursor, monitor))
        {
            ResetTracking();
            return TriggerDecision.None;
        }

        // Dragging an image file into the top hot zone opens the line immediately.
        if (sample.IsDraggingImage)
        {
            ResetTracking();
            return TriggerDecision.Reveal(monitor, "DragImageToTopEdge");
        }

        return _config.Mode switch
        {
            TopEdgeTriggerMode.EdgePush => EvaluateEdgePush(sample.Timestamp, sample.RawDeltaY, monitor),
            _ => EvaluateShortDwell(sample.Timestamp, monitor)
        };
    }

    private TriggerDecision EvaluateShortDwell(TimeSpan now, MonitorInfo monitor)
    {
        if (_dwellStart is null || !string.Equals(_dwellMonitorId, monitor.DeviceName, StringComparison.Ordinal))
        {
            _dwellStart = now;
            _dwellMonitorId = monitor.DeviceName;
            return TriggerDecision.None;
        }

        var elapsedMs = ElapsedTicks(now, _dwellStart.Value) / (double)TimeSpan.TicksPerMillisecond;
        if (elapsedMs >= _config.DwellDelayMs)
        {
            ResetTracking();
            return TriggerDecision.Reveal(monitor, $"ShortDwell({elapsedMs:F0}ms)");
        }

        return TriggerDecision.None;
    }

    private TriggerDecision EvaluateEdgePush(TimeSpan now, int rawDeltaY, MonitorInfo monitor)
    {
        if (!string.Equals(_dwellMonitorId, monitor.DeviceName, StringComparison.Ordinal))
        {
            ClearPushSamples();
            _dwellMonitorId = monitor.DeviceName;
        }

        var window = TimeSpan.FromMilliseconds(Math.Max(50, _config.EdgePushWindowMs));
        while (_pushSamples.Count > 0 && ElapsedTicks(now, _pushSamples.Peek().Timestamp) > (ulong)window.Ticks)
        {
            _accumulatedPushUnits -= _pushSamples.Dequeue().UpwardUnits;
        }

        if (rawDeltaY < 0)
        {
            var upward = -(long)rawDeltaY;
            _pushSamples.Enqueue((now, upward));
            _accumulatedPushUnits += upward;
        }
        else if (rawDeltaY > 4)
        {
            // Explicit downward pull cancels push gesture.
            ClearPushSamples();
            return TriggerDecision.None;
        }

        if (_accumulatedPushUnits >= Math.Max(1, _config.EdgePushThresholdUnits))
        {
            var units = _accumulatedPushUnits;
            ResetTracking();
            return TriggerDecision.Reveal(monitor, $"EdgePush({units}u)");
        }

        return TriggerDecision.None;
    }

    // Samples are monotonic after the clock reset check. The difference can exceed long.MaxValue.
    private static ulong ElapsedTicks(TimeSpan end, TimeSpan start) => unchecked((ulong)(end.Ticks - start.Ticks));

    public void ResetTracking()
    {
        _dwellStart = null;
        _dwellMonitorId = null;
        ClearPushSamples();
    }

    private void ClearPushSamples()
    {
        _pushSamples.Clear();
        _accumulatedPushUnits = 0;
    }
}
