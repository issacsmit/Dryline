using Dryline.Core.Models;
using Dryline.Core.Triggers;
using Xunit;

namespace Dryline.Robustness.Tests;

/// <summary>
/// TopEdgeTriggerEngine 的边界 / 极端输入测试。
/// </summary>
public sealed class TriggerEngineRobustnessTests
{
    private static MonitorInfo Monitor(
        string name = "D1",
        int left = 0,
        int top = 0,
        int width = 1920,
        int height = 1080,
        double scale = 1.0) =>
        new(name, new PixelRect(left, top, width, height), new PixelRect(left, top, width, height - 40), scale, scale, true);

    private static TopEdgeSample Sample(
        int x = 960,
        int y = 0,
        MonitorInfo? monitor = null,
        int rawDeltaY = 0,
        bool buttonDown = false,
        bool fullscreen = false,
        bool draggingImage = false,
        double timeMs = 0) =>
        new(
            new PixelPoint(x, y),
            monitor ?? Monitor(),
            rawDeltaY,
            buttonDown,
            fullscreen,
            draggingImage,
            TimeSpan.FromMilliseconds(timeMs));

    // ---------- 溢出 ----------

    [Fact]
    public void EdgePush_IntMinValueDeltaDoesNotBreakLaterGestures()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(Mode: TopEdgeTriggerMode.EdgePush));
        Assert.True(engine.Evaluate(Sample(rawDeltaY: int.MinValue, timeMs: 10)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(rawDeltaY: -30, timeMs: 20)).ShouldReveal);
    }

    [Fact]
    public void EdgePush_SumCrossingIntMaxTriggersAndResets()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush, EdgePushThresholdUnits: int.MaxValue));
        Assert.False(engine.Evaluate(Sample(rawDeltaY: -2_000_000_000)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(rawDeltaY: -2_000_000_000)).ShouldReveal);
        Assert.False(engine.Evaluate(Sample(rawDeltaY: -1)).ShouldReveal);
    }

    [Fact]
    public void HotZone_HugeThicknessStaysWithinSecondaryMonitor()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(HotZoneThicknessPx: int.MaxValue));
        var monitor = Monitor(top: 1000, height: 1080);
        Assert.True(engine.IsInHotZone(new PixelPoint(960, 1000), monitor));
        Assert.False(engine.IsInHotZone(new PixelPoint(960, 2080), monitor));
    }

    [Fact]
    public void HotZone_HugeWidthCoversOnlyMonitor()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(HotZoneWidthDip: double.MaxValue));
        Assert.True(engine.IsInHotZone(new PixelPoint(0, 0), Monitor(scale: 2)));
        Assert.False(engine.IsInHotZone(new PixelPoint(-1, 0), Monitor(scale: 2)));
    }

    // ---------- 时间异常 ----------

    [Fact]
    public void ShortDwell_RestartsTimingWhenClockMovesBackwards()
    {
        var engine = new TopEdgeTriggerEngine();
        engine.Evaluate(Sample(timeMs: 10_000));
        Assert.False(engine.Evaluate(Sample(timeMs: 5_000)).ShouldReveal);
        Assert.False(engine.Evaluate(Sample(timeMs: 5_199)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(timeMs: 5_200)).ShouldReveal);
    }

    [Fact]
    public void EdgePush_DiscardsSamplesFromFuture()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush, EdgePushThresholdUnits: 2));
        for (var i = 20_000; i > 0; i--)
        {
            Assert.False(engine.Evaluate(Sample(rawDeltaY: -1, timeMs: i)).ShouldReveal);
        }
        Assert.True(engine.Evaluate(Sample(rawDeltaY: -1, timeMs: 2)).ShouldReveal);
    }

    [Fact]
    public void ShortDwell_ZeroDelay_RevealsOnSecondSample()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: 0));

        Assert.False(engine.Evaluate(Sample(timeMs: 0)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(timeMs: 0)).ShouldReveal);
    }

    [Fact]
    public void ShortDwell_NegativeDelay_RevealsOnSecondSample()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: -500));

        Assert.False(engine.Evaluate(Sample(timeMs: 0)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(timeMs: 0)).ShouldReveal);
    }

    // ---------- 模式与配置 ----------

    [Fact]
    public void UnknownTriggerMode_FallsBackToDwell()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(Mode: (TopEdgeTriggerMode)99));
        Assert.False(engine.Evaluate(Sample()).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(timeMs: 250)).ShouldReveal);
    }

    [Fact]
    public void EdgePush_ZeroThresholdStillRequiresUpwardMotion()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush, EdgePushThresholdUnits: 0));
        Assert.False(engine.Evaluate(Sample(rawDeltaY: 0)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(rawDeltaY: -1)).ShouldReveal);
    }

    [Fact]
    public void Cooldown_AllowsExplicitImageDropButStillBlocksFullscreen()
    {
        var engine = new TopEdgeTriggerEngine();
        engine.NotifyExpanded(TimeSpan.Zero);
        engine.NotifyRetracted(TimeSpan.FromMilliseconds(100));
        Assert.False(engine.Evaluate(Sample(fullscreen: true, draggingImage: true, timeMs: 200)).ShouldReveal);
        Assert.True(engine.Evaluate(Sample(draggingImage: true, timeMs: 200)).ShouldReveal);
    }

    // ---------- 正确行为回归 ----------

    [Fact]
    public void ShortDwell_RequiresContinuousPresence()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: 200));

        engine.Evaluate(Sample(timeMs: 0));
        engine.Evaluate(Sample(y: 500, timeMs: 100)); // 离开热区 -> 重置
        var decision = engine.Evaluate(Sample(timeMs: 250));
        Assert.False(decision.ShouldReveal);
    }

    [Fact]
    public void Suppression_BlocksWhenMouseButtonDown()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(DwellDelayMs: 100));
        engine.Evaluate(Sample(buttonDown: true, timeMs: 0));
        var decision = engine.Evaluate(Sample(buttonDown: true, timeMs: 500));
        Assert.False(decision.ShouldReveal);
    }

    [Fact]
    public void Suppression_BlocksWhenFullscreen()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(DwellDelayMs: 100));
        engine.Evaluate(Sample(fullscreen: true, timeMs: 0));
        var decision = engine.Evaluate(Sample(fullscreen: true, timeMs: 500));
        Assert.False(decision.ShouldReveal);
    }

    [Fact]
    public void NoMonitor_ReturnsNone()
    {
        var engine = new TopEdgeTriggerEngine();
        var decision = engine.Evaluate(Sample(draggingImage: true) with { ActiveMonitor = null });
        Assert.False(decision.ShouldReveal);
    }

    [Fact]
    public void WhileExpanded_NeverTriggers()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(DwellDelayMs: 0));
        engine.NotifyExpanded(TimeSpan.Zero);
        Assert.False(engine.Evaluate(Sample(timeMs: 0)).ShouldReveal);
        Assert.False(engine.Evaluate(Sample(timeMs: 1000)).ShouldReveal);
    }

    [Fact]
    public void EdgePush_DownwardPull_CancelsGesture()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 10));

        engine.Evaluate(Sample(rawDeltaY: -9, timeMs: 0));
        var cancelled = engine.Evaluate(Sample(rawDeltaY: 50, timeMs: 10));
        Assert.False(cancelled.ShouldReveal);

        var after = engine.Evaluate(Sample(rawDeltaY: -9, timeMs: 20));
        Assert.False(after.ShouldReveal, "向下拉应清空累积，之前的 9 个单位不应继续生效");
    }

    [Fact]
    public void EdgePush_SamplesExpireOutsideWindow()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            Mode: TopEdgeTriggerMode.EdgePush,
            EdgePushThresholdUnits: 20,
            EdgePushWindowMs: 220));

        engine.Evaluate(Sample(rawDeltaY: -15, timeMs: 0));
        // 500ms 后窗口外的样本应被淘汰，累积归零。
        var decision = engine.Evaluate(Sample(rawDeltaY: -10, timeMs: 500));
        Assert.False(decision.ShouldReveal);
    }

    [Fact]
    public void HotZone_IsCenteredOnActiveMonitor()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(
            HotZoneWidthDip: 128,
            HotZoneThicknessPx: 4));

        var monitor = Monitor(left: -1920, top: 0, width: 1920, height: 1080);
        Assert.True(engine.IsInHotZone(new PixelPoint(-960, 0), monitor));
        Assert.False(engine.IsInHotZone(new PixelPoint(-1900, 0), monitor));
        Assert.False(engine.IsInHotZone(new PixelPoint(-960, 10), monitor));
    }

    [Fact]
    public void DegenerateMonitor_ZeroSize_DoesNotThrow()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(DwellDelayMs: 0));
        var monitor = Monitor(width: 0, height: 0);

        var decision = engine.Evaluate(Sample(x: 0, y: 0, monitor: monitor, timeMs: 0));
        Assert.False(decision.ShouldReveal);
    }

}
