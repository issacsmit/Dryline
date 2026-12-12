using Dryline.Core.Collections;
using Dryline.Core.Models;
using Dryline.Core.Physics;
using Xunit;

namespace Dryline.Core.Tests;

public sealed class CatenaryAndPendulumTests
{
    [Fact]
    public void CatenaryCurve_HitsExactAnchorsAndMidpointSagSymmetrically()
    {
        const double width = 1600.0;
        const double anchorY = 8.0;
        const double sag = 18.0;

        Assert.Equal(anchorY, CatenaryCurve.EvaluateY(0, width, anchorY, sag), precision: 4);
        Assert.Equal(anchorY, CatenaryCurve.EvaluateY(width, width, anchorY, sag), precision: 4);
        Assert.Equal(anchorY + sag, CatenaryCurve.EvaluateY(width * 0.5, width, anchorY, sag), precision: 4);

        // Symmetry around center
        Assert.Equal(
            CatenaryCurve.EvaluateY(width * 0.25, width, anchorY, sag),
            CatenaryCurve.EvaluateY(width * 0.75, width, anchorY, sag),
            precision: 4);

        // Zero slope at center, opposite slopes on left vs right
        Assert.Equal(0.0, CatenaryCurve.EvaluateSlopeAngleDegrees(width * 0.5, width, sag), precision: 4);
        Assert.True(CatenaryCurve.EvaluateSlopeAngleDegrees(width * 0.2, width, sag) > 0);
        Assert.True(CatenaryCurve.EvaluateSlopeAngleDegrees(width * 0.8, width, sag) < 0);
    }

    [Fact]
    public void HangingCardPhysics_RespondsToClipInHoverPressAndSettles()
    {
        var physics = new HangingCardPhysics(seed: 42);
        physics.TriggerClipInBounce(directionSign: 1.0);

        // Step once: card should deflect from resting 0°
        physics.Step(1.0 / 60.0, 0.016, includeSubtleBreeze: false);
        Assert.NotEqual(0.0, physics.AngleDegrees);

        // Step until settled without breeze
        for (var i = 0; i < 300; i++)
        {
            physics.Step(1.0 / 60.0, i / 60.0, includeSubtleBreeze: false);
        }

        Assert.True(physics.IsSettled());
        Assert.InRange(physics.Scale, 0.99, 1.01);
        Assert.InRange(physics.LiftY, -0.2, 0.2);

        // Hover elevates and scales subtly up (calm Tendedero restraint)
        physics.SetHovered(true);
        for (var i = 0; i < 60; i++)
        {
            physics.Step(1.0 / 60.0, i / 60.0, includeSubtleBreeze: false);
        }
        Assert.InRange(physics.Scale, 1.02, 1.035);
        Assert.True(physics.LiftY < -2.0);

        // Pointer-down compresses immediately toward 0.972
        physics.SetPressed(true);
        for (var i = 0; i < 40; i++)
        {
            physics.Step(1.0 / 60.0, i / 60.0, includeSubtleBreeze: false);
        }
        Assert.True(physics.Scale < 0.985);
    }

    [Fact]
    public void HangingCardPhysics_HoverDuringActiveSwing_DoesNotDiscontinuouslySnapAngle()
    {
        var physics = new HangingCardPhysics(seed: 7, initialAngle: 8.5);
        physics.Step(1.0 / 60.0, 0.016, includeSubtleBreeze: false);

        var angleBeforeHover = physics.AngleDegrees;
        Assert.True(Math.Abs(angleBeforeHover) > 6.0, $"Setup expected active swing > 6.0°, got {angleBeforeHover:F2}°");

        // Card slides underneath stationary cursor while scrolling
        physics.SetHovered(true);
        physics.Step(1.0 / 60.0, 0.032, includeSubtleBreeze: false);
        var angleAfterHover = physics.AngleDegrees;

        var singleFrameDelta = Math.Abs(angleAfterHover - angleBeforeHover);
        Assert.True(
            singleFrameDelta < 1.8,
            $"Hovering a swinging card snapped AngleDegrees discontinuously by {singleFrameDelta:F2}° ({angleBeforeHover:F2}° -> {angleAfterHover:F2}°).");
    }

    [Fact]
    public void ClotheslineStore_HydrateOrdersPinnedFirstAndCapsUnpinned()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 2);
        var items = new[]
        {
            new DrylineItem("u1", "C:\\u1.png", "H1", 100, 100, DateTimeOffset.UtcNow, CaptureSource.Clipboard, IsPinned: false),
            new DrylineItem("p1", "C:\\p1.png", "H2", 100, 100, DateTimeOffset.UtcNow, CaptureSource.RegionCapture, IsPinned: true),
            new DrylineItem("u2", "C:\\u2.png", "H3", 100, 100, DateTimeOffset.UtcNow, CaptureSource.Clipboard, IsPinned: false),
            new DrylineItem("u3", "C:\\u3.png", "H4", 100, 100, DateTimeOffset.UtcNow, CaptureSource.Clipboard, IsPinned: false),
            new DrylineItem("dup", "C:\\dup.png", "H2", 100, 100, DateTimeOffset.UtcNow, CaptureSource.Clipboard, IsPinned: false),
        };

        store.Hydrate(items);

        Assert.Equal(new[] { "p1", "u2", "u3" }, store.Items.Select(i => i.Id).ToArray());
    }
}
