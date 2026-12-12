namespace Dryline.Core.Physics;

/// <summary>
/// Critically/under-damped spring oscillator for smooth clothesline reveal and card swing.
/// </summary>
public sealed class SpringDamper1D
{
    public SpringDamper1D(double initialPosition = 0, double stiffness = 320, double damping = 28)
    {
        Position = initialPosition;
        Target = initialPosition;
        Stiffness = stiffness;
        Damping = damping;
    }

    public double Position { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; set; }
    public double Stiffness { get; set; }
    public double Damping { get; set; }

    public bool IsSettled(double positionEpsilon = 0.001, double velocityEpsilon = 0.001) =>
        Math.Abs(Target - Position) <= positionEpsilon && Math.Abs(Velocity) <= velocityEpsilon;

    public void Impulse(double deltaVelocity)
    {
        Velocity += deltaVelocity;
    }

    public void SnapTo(double position)
    {
        Position = position;
        Target = position;
        Velocity = 0;
    }

    public double Step(double deltaSeconds)
    {
        if (!double.IsFinite(deltaSeconds) || deltaSeconds <= 0)
        {
            return Position;
        }

        if (!double.IsFinite(Damping) || Damping < 0)
        {
            Damping = 28;
        }
        if (!double.IsFinite(Stiffness) || (Stiffness <= 0 && Damping == 0))
        {
            SnapTo(Target);
            return Position;
        }

        // Clamp extreme pauses (e.g. debugger/sleep) while using an exact closed-form damped harmonic
        // oscillator solution so ANY frame rate or hitch dt is 100% unconditionally stable without
        // Euler velocity sign-flip oscillation.
        var dt = Math.Min(deltaSeconds, 0.1);
        var x0 = Position - Target;
        var v0 = Velocity;

        if (Stiffness <= 0)
        {
            var decay = Damping > 0 ? Math.Exp(-Damping * dt) : 1.0;
            Position += v0 * dt;
            Velocity = v0 * decay;
        }
        else
        {
            var gamma = Math.Max(0.0, Damping) * 0.5;
            var k = Stiffness;
            var discriminant = gamma * gamma - k;

            double x;
            double v;

            if (discriminant < -1e-9)
            {
                // Underdamped
                var omegaD = Math.Sqrt(-discriminant);
                var exp = Math.Exp(-gamma * dt);
                var cos = Math.Cos(omegaD * dt);
                var sin = Math.Sin(omegaD * dt);
                var a = x0;
                var b = (v0 + gamma * x0) / omegaD;

                x = exp * (a * cos + b * sin);
                v = exp * ((b * omegaD - a * gamma) * cos - (a * omegaD + b * gamma) * sin);
            }
            else if (discriminant > 1e-9)
            {
                // Overdamped
                var r = Math.Sqrt(discriminant);
                var r1 = -gamma + r;
                var r2 = -gamma - r;
                var c1 = (v0 - r2 * x0) / (r1 - r2);
                var c2 = x0 - c1;
                var e1 = Math.Exp(r1 * dt);
                var e2 = Math.Exp(r2 * dt);

                x = c1 * e1 + c2 * e2;
                v = c1 * r1 * e1 + c2 * r2 * e2;
            }
            else
            {
                // Critically damped
                var exp = Math.Exp(-gamma * dt);
                var a = x0;
                var b = v0 + gamma * x0;

                x = exp * (a + b * dt);
                v = exp * (b - gamma * (a + b * dt));
            }

            Position = Target + x;
            Velocity = v;
        }

        if (IsSettled())
        {
            Position = Target;
            Velocity = 0;
        }

        return Position;
    }
}
