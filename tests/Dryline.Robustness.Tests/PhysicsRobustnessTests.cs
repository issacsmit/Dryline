using Dryline.Core.Physics;
using Dryline.Core.Text;
using Xunit;

namespace Dryline.Robustness.Tests;

public sealed class PhysicsRobustnessTests
{
    // ---------- SpringDamper1D ----------

    [Fact]
    public void SpringDamper_InvalidDeltaDoesNotPreventSettling()
    {
        var spring = new SpringDamper1D { Target = 100 };
        Assert.Equal(0, spring.Step(double.NaN));
        for (var i = 0; i < 150; i++)
        {
            spring.Step(0.016);
        }
        Assert.True(spring.IsSettled());
    }

    [Fact]
    public void SpringDamper_NegativeDampingFallsBackToStableMotion()
    {
        var spring = new SpringDamper1D(damping: -100) { Target = 100 };
        spring.Impulse(500);
        for (var i = 0; i < 150; i++)
        {
            spring.Step(0.016);
        }
        Assert.True(spring.IsSettled());
    }

    [Fact]
    public void SpringDamper_NoRestoringForceOrDampingSnapsToTarget()
    {
        var spring = new SpringDamper1D(stiffness: 0, damping: 0) { Target = 10 };
        spring.Impulse(120);
        Assert.Equal(10, spring.Step(0.016));
        Assert.True(spring.IsSettled());
    }

    [Fact]
    public void SpringDamper_ClampsExtremeDelta()
    {
        var spring = new SpringDamper1D(0, stiffness: 320, damping: 28) { Target = 100 };
        var position = spring.Step(1000.0); // 模拟休眠 / 断点恢复

        Assert.True(double.IsFinite(position));
        Assert.InRange(position, -1000, 1000);
    }

    [Fact]
    public void SpringDamper_IgnoresNonPositiveDelta()
    {
        var spring = new SpringDamper1D(5, stiffness: 320, damping: 28) { Target = 100 };
        Assert.Equal(5, spring.Step(0));
        Assert.Equal(5, spring.Step(-1));
    }

    [Fact]
    public void SpringDamper_ConvergesForDefaultParameters()
    {
        var spring = new SpringDamper1D(0, stiffness: 320, damping: 28) { Target = 100 };
        for (var i = 0; i < 600; i++)
        {
            spring.Step(0.016);
        }

        Assert.True(spring.IsSettled());
        Assert.Equal(100, spring.Position, 3);
    }

    [Fact]
    public void SpringDamper_NonFiniteDampingDoesNotPoisonMotion()
    {
        var spring = new SpringDamper1D(damping: double.NaN) { Target = 100 };
        Assert.InRange(spring.Step(0.016), 0, 100);
        Assert.True(double.IsFinite(spring.Velocity));
    }

    // ---------- HangingCardPhysics ----------

    [Fact]
    public void HangingCard_NonFiniteTimeSkipsBreeze()
    {
        var card = new HangingCardPhysics(seed: 1);
        card.Step(0.016, double.NaN, includeSubtleBreeze: true);
        Assert.Equal(0, card.AngleDegrees);
    }

    [Fact]
    public void HangingCard_AngleIsClamped()
    {
        var card = new HangingCardPhysics(seed: 1);
        card.ApplySwingImpulse(1_000_000);

        for (var i = 0; i < 200; i++)
        {
            card.Step(0.016, i * 0.016, includeSubtleBreeze: false);
            Assert.InRange(card.AngleDegrees, -11.0, 11.0);
        }
    }

    [Fact]
    public void HangingCard_ExtremeSeed_DoesNotThrow()
    {
        foreach (var seed in new[] { int.MinValue, -1, 0, 1, int.MaxValue })
        {
            var card = new HangingCardPhysics(seed: seed);
            card.Step(0.016, 1.0, includeSubtleBreeze: true);
            Assert.True(double.IsFinite(card.AngleDegrees));
        }
    }

    // ---------- RopeMotion ----------

    [Fact]
    public void RopeMotion_InvalidWidthUsesMinimumSpan()
    {
        var rope = new RopeMotion(double.NaN, grabX: 100);
        var point = rope.EvaluatePoint(0.5);
        Assert.Equal(0.5, point.X);
        Assert.True(double.IsFinite(point.Y));
    }

    [Fact]
    public void RopeMotion_ZeroDurationStartsAtDeparture()
    {
        var rope = new RopeMotion(1200, grabX: 600);
        var slide = new RopeSlideSpec(0.5, true, 0, 0, 100);
        var pose = rope.EvaluateSlidePose(slide, 0);
        Assert.Equal(600, pose.X);
        Assert.True(double.IsFinite(pose.Y));
        Assert.True(double.IsFinite(pose.RotationDegrees));
    }

    [Fact]
    public void RopeMotion_NegativeWidth_IsClampedToOne()
    {
        var rope = new RopeMotion(-500, grabX: 0);
        Assert.Equal(1.0, rope.Width);
        Assert.InRange(rope.GrabNormalized, 0.001, 0.999);
    }

    [Fact]
    public void RopeMotion_NegativeTime_UsesInitialPoint()
    {
        var rope = new RopeMotion(1200, grabX: 600);
        var point = rope.EvaluateBrokenPoint(0.4, left: true, timeSeconds: -5);

        Assert.Equal(rope.EvaluatePoint(0.4), point);
        Assert.True(double.IsFinite(point.Y));
    }

    [Fact]
    public void RopeMotion_IgnoresInvalidDragDelta()
    {
        var rope = new RopeMotion(1200, grabX: 600);
        rope.DragBy(5, 10);
        rope.DragBy(double.NaN, double.NaN);
        Assert.Equal(5, rope.Shift);
        Assert.Equal(10, rope.Pull);
        Assert.False(rope.IsArmed);
    }

    [Fact]
    public void RopeMotion_PullIsBounded()
    {
        var rope = new RopeMotion(1200, grabX: 600);
        rope.DragBy(0, double.MaxValue);
        Assert.True(rope.Pull <= RopeMotion.BreakThresholdDip * 1.65 + 0.001);
    }

    [Fact]
    public void RopeMotion_CreateSlide_ProducesPositiveDuration()
    {
        var rope = new RopeMotion(1200, grabX: 600);
        var slide = rope.CreateSlide(0.5, rank: 0);

        Assert.True(slide.DurationSeconds > 0);
        Assert.True(double.IsFinite(slide.LaunchSpeed));
    }

    // ---------- CatenaryCurve ----------

    [Fact]
    public void CatenaryCurve_InvalidSpanUsesAnchor()
    {
        Assert.Equal(CatenaryCurve.DefaultAnchorY, CatenaryCurve.EvaluateY(double.NaN, double.NaN));
        Assert.Equal(0, CatenaryCurve.EvaluateSlopeAngleDegrees(0, double.NaN));
    }

    [Fact]
    public void CatenaryCurve_NonPositiveSpan_ReturnsAnchor()
    {
        Assert.Equal(CatenaryCurve.DefaultAnchorY, CatenaryCurve.EvaluateY(100, 0));
        Assert.Equal(CatenaryCurve.DefaultAnchorY, CatenaryCurve.EvaluateY(100, -50));
        Assert.Equal(0.0, CatenaryCurve.EvaluateSlopeAngleDegrees(100, 0));
    }

    [Fact]
    public void CatenaryCurve_ClampsOutOfRangeX()
    {
        var left = CatenaryCurve.EvaluateY(-1000, 1200);
        var right = CatenaryCurve.EvaluateY(99999, 1200);
        Assert.Equal(CatenaryCurve.DefaultAnchorY, left, 6);
        Assert.Equal(CatenaryCurve.DefaultAnchorY, right, 6);
    }

    // ---------- 文本 ----------

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("中 文 混 排", "中文混排")]
    [InlineData("hello world", "hello world")]
    public void OcrTextNormalizer_HandlesEdgeInputs(string? input, string expected)
    {
        Assert.Equal(expected, OcrTextNormalizer.Normalize(input));
    }

    [Fact]
    public void OcrTextNormalizer_HandlesSurrogatePairsAndLongInput()
    {
        var emoji = string.Concat(Enumerable.Repeat("😀", 1000));
        var result = OcrTextNormalizer.Normalize(emoji + " 中 文 " + emoji);
        Assert.Contains("中文", result);

        var big = new string('A', 1_000_000);
        Assert.Equal(big, OcrTextNormalizer.Normalize(big));
    }

    [Fact]
    public void PixelColorFormatter_FormatsBoundaries()
    {
        Assert.Equal("#000000", PixelColorFormatter.ToHex(0, 0, 0));
        Assert.Equal("#FFFFFF", PixelColorFormatter.ToHex(255, 255, 255));
        Assert.Equal("#0A0B0C", PixelColorFormatter.ToHex(10, 11, 12));
    }
}
