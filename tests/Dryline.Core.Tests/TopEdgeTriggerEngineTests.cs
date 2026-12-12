using Dryline.Core.Models;
using Dryline.Core.Triggers;
using Xunit;

namespace Dryline.Core.Tests;

public sealed class TopEdgeTriggerEngineTests
{
    private static readonly MonitorInfo Primary1080 = new(
        "DISPLAY1",
        new PixelRect(0, 0, 1920, 1080),
        new PixelRect(0, 0, 1920, 1040),
        1.0,
        1.0,
        true);

    private static readonly MonitorInfo LeftSecondary = new(
        "DISPLAY2",
        new PixelRect(-2560, 0, 2560, 1440),
        new PixelRect(-2560, 0, 2560, 1400),
        1.25,
        1.25,
        false);

    [Theory]
    [InlineData(200, 0, false)]   // Left browser tab area
    [InlineData(895, 0, false)]   // Just left of the 128px centered white bar [896..1024]
    [InlineData(1025, 0, false)]  // Just right of the 128px centered white bar
    [InlineData(1880, 0, false)]  // Right window close button area
    [InlineData(960, 10, false)]  // Below hot zone thickness
    [InlineData(960, 0, true)]    // Centered top edge
    [InlineData(896, 4, true)]    // Exact left edge of centered white bar at y=4
    [InlineData(1024, 1, true)]   // Exact right edge of centered white bar
    public void HotZone_MatchesCenteredWhiteBarAndAvoidsSurroundingTopEdge(int x, int y, bool expected)
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig());
        Assert.Equal(expected, engine.IsInHotZone(new PixelPoint(x, y), Primary1080));
    }

    [Fact]
    public void HotZone_ScalesWhiteBarWidthWithDpi()
    {
        var hiDpiMonitor = new MonitorInfo(
            "DISPLAY_HIDPI",
            new PixelRect(0, 0, 2560, 1600),
            new PixelRect(0, 0, 2560, 1528),
            1.5,
            1.5,
            true);

        // 128 DIP @ 150% DPI = 192 px centered around x=1280 => [1184..1376]
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig());
        Assert.False(engine.IsInHotZone(new PixelPoint(1183, 0), hiDpiMonitor));
        Assert.True(engine.IsInHotZone(new PixelPoint(1184, 0), hiDpiMonitor));
        Assert.True(engine.IsInHotZone(new PixelPoint(1376, 4), hiDpiMonitor));
        Assert.False(engine.IsInHotZone(new PixelPoint(1377, 0), hiDpiMonitor));
    }

    [Fact]
    public void ShortDwell_RevealsOnlyAfterContinuousThreshold()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: 200));

        var t0 = TimeSpan.FromSeconds(10);
        Assert.False(engine.Evaluate(Sample(960, 0, 0, t0)).ShouldReveal);
        Assert.True(engine.IsDwellPending);

        // Still below threshold at 150ms
        Assert.False(engine.Evaluate(Sample(965, 1, 0, t0 + TimeSpan.FromMilliseconds(150))).ShouldReveal);

        // Crosses 200ms threshold
        var decision = engine.Evaluate(Sample(965, 1, 0, t0 + TimeSpan.FromMilliseconds(205)));
        Assert.True(decision.ShouldReveal);
        Assert.Equal("DISPLAY1", decision.TargetMonitor?.DeviceName);
    }

    [Fact]
    public void ShortDwell_ResetsWhenCursorLeavesHotZoneBeforeThreshold()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: 200));

        var t0 = TimeSpan.FromSeconds(10);
        engine.Evaluate(Sample(960, 0, 0, t0));
        // Cursor drops down to click a browser tab at 120ms
        engine.Evaluate(Sample(960, 20, 0, t0 + TimeSpan.FromMilliseconds(120)));
        Assert.False(engine.IsDwellPending);

        // Re-enters at 180ms: must wait a fresh 200ms
        Assert.False(engine.Evaluate(Sample(960, 0, 0, t0 + TimeSpan.FromMilliseconds(180))).ShouldReveal);
        Assert.False(engine.Evaluate(Sample(960, 0, 0, t0 + TimeSpan.FromMilliseconds(320))).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(960, 0, 0, t0 + TimeSpan.FromMilliseconds(385))).ShouldReveal);
    }

    [Fact]
    public void EdgePush_RevealsImmediatelyWhenUpwardRawDeltaExceedsThreshold()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 28,
            EdgePushWindowMs: 220));

        var t0 = TimeSpan.FromSeconds(20);
        // Reaching top edge without pushing upward does not trigger
        Assert.False(engine.Evaluate(Sample(960, 0, 0, t0)).ShouldReveal);
        // Small upward jitter stays below threshold
        Assert.False(engine.Evaluate(Sample(960, 0, -10, t0 + TimeSpan.FromMilliseconds(30))).ShouldReveal);
        // Continued upward push crosses 28 units
        var decision = engine.Evaluate(Sample(960, 0, -20, t0 + TimeSpan.FromMilliseconds(60)));
        Assert.True(decision.ShouldReveal);
        Assert.Contains("EdgePush", decision.Reason);
    }

    [Fact]
    public void EdgePush_ExpiresOldSamplesOutsideWindow()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 28,
            EdgePushWindowMs: 200));

        var t0 = TimeSpan.FromSeconds(20);
        Assert.False(engine.Evaluate(Sample(960, 0, -20, t0)).ShouldReveal);
        // 300ms later, previous -20 has expired
        Assert.False(engine.Evaluate(Sample(960, 0, -15, t0 + TimeSpan.FromMilliseconds(300))).ShouldReveal);
        // Immediate follow-up push completes it
        Assert.True(engine.Evaluate(Sample(960, 0, -15, t0 + TimeSpan.FromMilliseconds(330))).ShouldReveal);
    }

    [Fact]
    public void Suppression_BlocksFullscreenAndMouseButtonHeld_ExceptImageDrag()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 10));

        var t0 = TimeSpan.FromSeconds(30);

        // Fullscreen app active -> blocked
        Assert.False(engine.Evaluate(new TopEdgeSample(
            new PixelPoint(960, 0), Primary1080, -40, false, IsFullscreenActive: true, false, t0)).ShouldReveal);

        // Dragging a window to top edge -> blocked
        Assert.False(engine.Evaluate(new TopEdgeSample(
            new PixelPoint(960, 0), Primary1080, -40, AnyMouseButtonDown: true, false, IsDraggingImage: false, t0 + TimeSpan.FromMilliseconds(50))).ShouldReveal);

        // Dragging an image to hang -> allowed immediately
        Assert.True(engine.Evaluate(new TopEdgeSample(
            new PixelPoint(960, 0), Primary1080, 0, AnyMouseButtonDown: true, false, IsDraggingImage: true, t0 + TimeSpan.FromMilliseconds(100))).ShouldReveal);
    }

    [Fact]
    public void Cooldown_SuppressesImmediateRetriggerAfterRetract()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 10,
            PostRetractCooldownMs: 350));

        var t0 = TimeSpan.FromSeconds(40);
        engine.NotifyExpanded(t0);
        engine.NotifyRetracted(t0 + TimeSpan.FromMilliseconds(100));

        // Inside 350ms cooldown
        Assert.False(engine.Evaluate(Sample(960, 0, -40, t0 + TimeSpan.FromMilliseconds(300))).ShouldReveal);
        // After cooldown expires
        Assert.True(engine.Evaluate(Sample(960, 0, -40, t0 + TimeSpan.FromMilliseconds(500))).ShouldReveal);
    }

    [Fact]
    public void MultiMonitor_HandlesNegativeXCoordinates()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 15));

        var centerX = -1280; // 50% of [-2560..0]
        var decision = engine.Evaluate(new TopEdgeSample(
            new PixelPoint(centerX, 0),
            LeftSecondary,
            -25,
            false,
            false,
            false,
            TimeSpan.FromSeconds(5)));

        Assert.True(decision.ShouldReveal);
        Assert.Equal("DISPLAY2", decision.TargetMonitor?.DeviceName);
    }

    private static TopEdgeSample Sample(int x, int y, int rawDeltaY, TimeSpan ts) =>
        new(new PixelPoint(x, y), Primary1080, rawDeltaY, false, false, false, ts);
}
