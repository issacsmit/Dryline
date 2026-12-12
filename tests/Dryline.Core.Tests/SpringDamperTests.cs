using Dryline.Core.Physics;
using Xunit;

namespace Dryline.Core.Tests;

public sealed class SpringDamperTests
{
    [Fact]
    public void Spring_ConvergesToTargetAndSettles()
    {
        var spring = new SpringDamper1D(initialPosition: -220, stiffness: 360, damping: 30)
        {
            Target = 0
        };

        for (var i = 0; i < 180; i++)
        {
            spring.Step(1.0 / 60.0);
        }

        Assert.True(spring.IsSettled(0.05, 0.05));
        Assert.InRange(spring.Position, -0.05, 0.05);
    }

    [Theory]
    [InlineData(-298.0, 0.0, 380.0, 38.0, 0.05)] // Retract/drop stiff spring under 50ms hitch
    [InlineData(0.0, -800.0, 260.0, 28.0, 0.05)] // Scroll spring under 50ms hitch
    [InlineData(1.0, 1.028, 460.0, 38.0, 0.05)]  // Hover scale spring under 50ms hitch
    public void Spring_DoesNotOscillateOrReverseVelocitySignUnderFrameHitches(
        double start,
        double target,
        double stiffness,
        double damping,
        double hitchDt)
    {
        var spring = new SpringDamper1D(initialPosition: start, stiffness: stiffness, damping: damping)
        {
            Target = target
        };

        var expectedDir = Math.Sign(target - start);
        var prevVel = 0.0;
        var signFlips = 0;

        for (var i = 0; i < 40; i++)
        {
            spring.Step(hitchDt);
            if (i > 0 && Math.Abs(spring.Velocity) > 1e-4 && Math.Sign(spring.Velocity) != Math.Sign(prevVel) && prevVel != 0)
            {
                signFlips++;
            }
            prevVel = spring.Velocity;
        }

        // Critically/over-damped or near-critically-damped springs must not violently flip velocity every hitch frame.
        Assert.True(signFlips <= 2, $"Expected smooth convergence without Euler sign-flip jitter, got {signFlips} velocity sign reversals.");
        Assert.True(spring.IsSettled(0.5, 0.5), $"Spring failed to settle cleanly: pos={spring.Position}, target={target}, vel={spring.Velocity}");
        Assert.True(Math.Sign(spring.Position - start) == expectedDir || Math.Abs(spring.Position - target) < 0.5);
    }
}
