namespace Dryline.Core.Physics;

/// <summary>
/// Per-card physical state tuned to Tendedero's calm, weighted hanging feel:
/// controlled rotational pendulum sway, restrained hover elevation, crisp press-down response,
/// and gentle staggered drop-in.
/// </summary>
public sealed class HangingCardPhysics
{
    private const double RestingAngleDamping = 14.5;
    private const double HoveredAngleDamping = 22.0;

    private readonly SpringDamper1D _angleSpring;
    private readonly SpringDamper1D _scaleSpring;
    private readonly SpringDamper1D _liftSpring;
    private readonly SpringDamper1D _entryDropSpring;
    private readonly double _breezePhase;
    private readonly double _breezeFrequency;

    public HangingCardPhysics(int seed = 0, double initialAngle = 0, double initialDropY = 0)
    {
        // Calm, weighted pendulum (damping ratio ~0.69): smooth 1-2 gentle swings, never hyperactive.
        _angleSpring = new SpringDamper1D(initialAngle, stiffness: 110, damping: RestingAngleDamping);
        _scaleSpring = new SpringDamper1D(1.0, stiffness: 460, damping: 38);
        _liftSpring = new SpringDamper1D(0.0, stiffness: 420, damping: 36);
        _entryDropSpring = new SpringDamper1D(initialDropY, stiffness: 280, damping: 24);

        var hash = Math.Abs(seed * 2654435761L);
        _breezePhase = (hash % 628) / 100.0;
        _breezeFrequency = 0.85 + ((hash % 30) / 100.0);
    }

    public double AngleDegrees { get; private set; }
    public double Scale => _scaleSpring.Position;
    public double LiftY => _liftSpring.Position + _entryDropSpring.Position;
    public bool IsHovered { get; private set; }
    public bool IsPressed { get; private set; }

    public void SetRestingSlopeAngle(double slopeDegrees)
    {
        _angleSpring.Target = Math.Clamp(slopeDegrees * 0.22, -4.0, 4.0);
    }

    public void ApplySwingImpulse(double angularVelocityDegPerSec, bool isHoverBrush = false)
    {
        if (!double.IsFinite(angularVelocityDegPerSec))
        {
            return;
        }
        var limit = isHoverBrush ? 24.0 : 90.0;
        var clamped = Math.Clamp(angularVelocityDegPerSec, -limit, limit);

        if (isHoverBrush && IsHovered)
        {
            // Prevent repeated hover-brush events from accumulating unbounded velocity;
            // smoothly taper outward push near the calm ±4.0° hover sway envelope.
            var pushingOutward = Math.Sign(clamped) == Math.Sign(_angleSpring.Position) && Math.Abs(_angleSpring.Position) > 0.1;
            var headroom = pushingOutward
                ? Math.Clamp((3.8 - Math.Abs(_angleSpring.Position)) / 3.8, 0.0, 1.0)
                : 1.0;

            var nextVel = _angleSpring.Velocity + clamped * headroom;
            var maxHoverVel = 36.0 * (pushingOutward ? headroom : 1.0);
            var boundedVel = Math.Clamp(nextVel, -Math.Max(maxHoverVel, Math.Abs(_angleSpring.Velocity)), Math.Max(maxHoverVel, Math.Abs(_angleSpring.Velocity)));
            if (Math.Abs(nextVel) > maxHoverVel && Math.Sign(nextVel) == Math.Sign(clamped))
            {
                boundedVel = Math.Sign(nextVel) * maxHoverVel;
            }
            _angleSpring.Impulse(boundedVel - _angleSpring.Velocity);
            return;
        }

        // Also cap total angular velocity so rapid scroll notches cannot wind up extreme spin.
        var maxTotalVel = isHoverBrush ? 60.0 : 140.0;
        var targetVel = Math.Clamp(_angleSpring.Velocity + clamped, -maxTotalVel, maxTotalVel);
        _angleSpring.Impulse(targetVel - _angleSpring.Velocity);
    }

    public void TriggerClipInBounce(double directionSign = 1.0)
    {
        _entryDropSpring.SnapTo(-36);
        _entryDropSpring.Target = 0;
        _entryDropSpring.Impulse(75);

        _scaleSpring.SnapTo(0.91);
        _scaleSpring.Target = 1.0;

        ApplySwingImpulse(directionSign * 44, isHoverBrush: false);
    }

    public void TriggerRevealDrop(double directionSign = 1.0)
    {
        _entryDropSpring.SnapTo(-26);
        _entryDropSpring.Target = 0;
        _entryDropSpring.Impulse(42);

        ApplySwingImpulse(directionSign * 26, isHoverBrush: false);
    }

    public void TriggerCopyPop()
    {
        _scaleSpring.SnapTo(0.955);
        _scaleSpring.Target = IsHovered ? 1.028 : 1.0;
        _scaleSpring.Impulse(0.9);
        ApplySwingImpulse(12, isHoverBrush: true);
    }

    public void SetHovered(bool hovered)
    {
        if (IsHovered == hovered)
        {
            return;
        }

        IsHovered = hovered;
        UpdateInteractionTargets();
    }

    public void SetPressed(bool pressed)
    {
        if (IsPressed == pressed)
        {
            return;
        }

        IsPressed = pressed;
        UpdateInteractionTargets();
    }

    public void Step(double deltaSeconds, double elapsedSeconds, bool includeSubtleBreeze)
    {
        var baseAngle = _angleSpring.Step(deltaSeconds);
        _scaleSpring.Step(deltaSeconds);
        _liftSpring.Step(deltaSeconds);
        _entryDropSpring.Step(deltaSeconds);

        var breeze = includeSubtleBreeze && double.IsFinite(elapsedSeconds) && !IsHovered && !IsPressed
            ? Math.Sin(elapsedSeconds * _breezeFrequency + _breezePhase) * 0.28
            : 0.0;

        // Keep a single consistent physical clamp so entering/leaving hover while swinging
        // never discontinuously teleports AngleDegrees; hover calms motion via higher damping instead.
        AngleDegrees = Math.Clamp(baseAngle + breeze, -11.0, 11.0);
    }

    public bool IsSettled() =>
        _angleSpring.IsSettled(0.05, 0.2)
        && _scaleSpring.IsSettled(0.001, 0.005)
        && _liftSpring.IsSettled(0.1, 0.5)
        && _entryDropSpring.IsSettled(0.1, 0.5);

    private void UpdateInteractionTargets()
    {
        _angleSpring.Damping = (IsHovered || IsPressed) ? HoveredAngleDamping : RestingAngleDamping;

        if (IsPressed)
        {
            _scaleSpring.Target = 0.972;
            _liftSpring.Target = 1.2;
        }
        else if (IsHovered)
        {
            _scaleSpring.Target = 1.028;
            _liftSpring.Target = -2.8;
        }
        else
        {
            _scaleSpring.Target = 1.0;
            _liftSpring.Target = 0.0;
        }
    }
}
