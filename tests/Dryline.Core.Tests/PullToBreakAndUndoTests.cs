using Dryline.Core.Collections;
using Dryline.Core.Models;
using Dryline.Core.Physics;
using Xunit;

namespace Dryline.Core.Tests;

public sealed class PullToBreakAndUndoTests
{
    [Fact]
    public void RopeMotion_EndpointsStayAnchoredWhilePulling()
    {
        var rope = new RopeMotion(width: 1440, grabX: 410);
        var left = rope.EvaluatePoint(0);
        var right = rope.EvaluatePoint(1);

        rope.DragBy(deltaX: 110, deltaYDown: 160);

        Assert.Equal(left, rope.EvaluatePoint(0));
        Assert.Equal(right, rope.EvaluatePoint(1));
        Assert.True(rope.EvaluatePoint(rope.GrabNormalized).Y > 100);
        Assert.True(rope.IsArmed);
    }

    [Fact]
    public void RopeMotion_PullingBackDisarmsTheGesture()
    {
        var rope = new RopeMotion(width: 1440, grabX: 800);
        rope.DragBy(0, 150);
        Assert.True(rope.IsArmed);
        Assert.True(rope.Fray > 0);

        rope.DragBy(0, 25);
        Assert.False(rope.IsArmed);
        Assert.Equal(0, rope.Fray);

        rope.DragBy(0, -40);
        Assert.Equal(0, rope.Pull);
    }

    [Fact]
    public void RopeMotion_PinnedEndLeftOfKnotDoesNotMoveWithLooseRope()
    {
        var rope = new RopeMotion(width: 1440, grabX: 800, leftAnchorX: 460);
        var knot = rope.EvaluatePoint(rope.LeftAnchorNormalized);
        var pinned = rope.EvaluatePoint(0.2);

        rope.DragBy(50, 150);

        Assert.Equal(pinned, rope.EvaluatePoint(0.2));
        Assert.Equal(knot, rope.EvaluatePoint(rope.LeftAnchorNormalized));
        Assert.Equal(knot, rope.EvaluateBrokenPoint(rope.LeftAnchorNormalized, left: true, timeSeconds: 0.5));
        Assert.True(rope.EvaluatePoint(rope.GrabNormalized).Y > 100);
    }

    [Fact]
    public void RopeMotion_BreakStartsAtGrabbedPointAndOpensToBothSides()
    {
        var rope = new RopeMotion(width: 1920, grabX: 530);
        rope.DragBy(45, 145);
        var grip = rope.EvaluatePoint(rope.GrabNormalized);

        Assert.Equal(rope.EvaluatePoint(0.15), rope.EvaluateBrokenPoint(0.15, left: true, timeSeconds: 0));
        Assert.Equal(rope.EvaluatePoint(0.85), rope.EvaluateBrokenPoint(0.85, left: false, timeSeconds: 0));
        Assert.Equal(grip, rope.EvaluateBrokenPoint(rope.GrabNormalized, left: true, timeSeconds: 0));
        Assert.Equal(grip, rope.EvaluateBrokenPoint(rope.GrabNormalized, left: false, timeSeconds: 0));

        Assert.True(rope.EvaluateBrokenPoint(rope.GrabNormalized, left: true, timeSeconds: 0.3).X < grip.X);
        Assert.True(rope.EvaluateBrokenPoint(rope.GrabNormalized, left: false, timeSeconds: 0.3).X > grip.X);
    }

    [Fact]
    public void RopeMotion_PhotosSlideTowardBreakBeforeFallingPastScreenBottom()
    {
        var rope = new RopeMotion(width: 1440, grabX: 700);
        rope.DragBy(0, 150);

        foreach (var u in new[] { 0.1, 0.35, 0.7, 0.9 })
        {
            var slide = rope.CreateSlide(u, rank: 0);
            var start = rope.EvaluateSlidePose(slide, 0);
            var halfway = rope.EvaluateSlidePose(slide, slide.DurationSeconds * 0.5);

            // Photos slide TOWARD the break point along the sloping broken rope before falling
            Assert.True(u < rope.GrabNormalized ? halfway.X > start.X : halfway.X < start.X);
            Assert.True(halfway.Y > start.Y);

            // Continuous seam at departure into free-fall
            var before = rope.EvaluateSlidePose(slide, slide.DurationSeconds - 0.0001);
            var after = rope.EvaluateSlidePose(slide, slide.DurationSeconds + 0.0001);
            Assert.True(double.Hypot(after.X - before.X, after.Y - before.Y) < 1.5);

            // Reaches far past bottom of tall monitor
            Assert.True(rope.EvaluateSlidePose(slide, 3.0).Y > 1600);
        }
    }

    [Fact]
    public void RopeMotion_CancelSpringStartsAtOneAndDampsNearZero()
    {
        Assert.Equal(1.0, RopeMotion.CancelSpring(0.0), precision: 4);
        Assert.InRange(RopeMotion.CancelSpring(0.85), -0.05, 0.05);
    }

    [Fact]
    public void ClotheslineStore_ActionUndoRevertsPinToggleAndPullToBreakClear()
    {
        var store = new ClotheslineStore();
        store.Add(MakeItem("a", "HA"));
        store.Add(MakeItem("b", "HB"));
        store.Add(MakeItem("c", "HC"));

        Assert.True(store.TogglePin("a", out var pinned));
        Assert.True(pinned?.IsPinned);
        Assert.True(store.TryUndoBatch(out var pinReverted));
        Assert.False(pinReverted[0].IsPinned);
        Assert.Equal(0, store.PinnedCount);

        var cleared = store.RemoveMany(["a", "b", "c"]);
        Assert.Equal(3, cleared.Count);
        Assert.Empty(store.Items);

        Assert.True(store.TryUndoBatch(out var restored));
        Assert.Equal(3, restored.Count);
        Assert.Equal(3, store.Items.Count);
    }

    [Fact]
    public void HangingCardPhysics_HoverBrushSwayRemainsRestrainedWithinCalmAngle()
    {
        var physics = new HangingCardPhysics(seed: 7);
        physics.SetHovered(true);

        for (var i = 0; i < 20; i++)
        {
            physics.ApplySwingImpulse(-30, isHoverBrush: true);
            physics.Step(1.0 / 60.0, i / 60.0, includeSubtleBreeze: true);
            Assert.InRange(physics.AngleDegrees, -4.25, 4.25);
        }
    }

    private static DrylineItem MakeItem(string id, string hash) =>
        new(id, $"C:\\items\\{id}.png", hash, 800, 600, DateTimeOffset.UtcNow, CaptureSource.RegionCapture);
}
