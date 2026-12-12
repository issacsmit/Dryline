namespace Dryline.Core.Physics;

public readonly record struct RopePoint(double X, double Y);

public readonly record struct RopeSlideSpec(
    double NormalizedU,
    bool IsLeftOfBreak,
    double DelaySeconds,
    double DurationSeconds,
    double LaunchSpeed);

public readonly record struct RopeCardPose(
    double X,
    double Y,
    double RotationDegrees);

/// <summary>
/// Faithful port of Tendedero PR #74's RopeMotion:
/// - Anchors endpoints (and pins left of the knot via LeftAnchor)
/// - Knee tension curve + horizontal shift while dragging
/// - Subtle fray ramping past 58% of threshold
/// - Damped spring-return formula on early release / cancel
/// - Broken rope ends with recoil, settle, and traveling flutter wave
/// - Cards slide along the broken rope halves TOWARD the broken ends in sequence,
///   then launch tangentially into full-screen gravitational free-fall.
/// </summary>
public sealed class RopeMotion
{
    public const double BreakThresholdDip = 92.0;

    public RopeMotion(double width, double grabX, double leftAnchorX = 0.0, double anchorY = CatenaryCurve.DefaultAnchorY, double? sag = null)
    {
        Width = double.IsFinite(width) ? Math.Max(1.0, width) : 1.0;
        AnchorY = anchorY;
        Sag = sag ?? CatenaryCurve.ComputeSag(Width);
        GrabNormalized = Math.Clamp(grabX / Width, 0.001, 0.999);
        LeftAnchorNormalized = Math.Clamp(leftAnchorX / Width, 0.0, Math.Max(0.0, GrabNormalized - 0.001));
    }

    public double Width { get; }
    public double AnchorY { get; }
    public double Sag { get; }
    public double GrabNormalized { get; }
    public double LeftAnchorNormalized { get; }

    public double Pull { get; private set; }
    public double Shift { get; private set; }

    public bool IsArmed => Pull >= BreakThresholdDip;

    public double Fray => Math.Clamp((Pull / BreakThresholdDip - 0.58) / 0.5, 0.0, 1.0);

    public void DragBy(double deltaX, double deltaYDown)
    {
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaYDown))
        {
            return;
        }
        var raw = Math.Max(0.0, deltaYDown);
        var knee = BreakThresholdDip * 0.7;
        Pull = Math.Min(BreakThresholdDip * 1.65, raw <= knee ? raw : knee + (raw - knee) * 0.7);
        Shift = Math.Clamp(deltaX, -Width * 0.12, Width * 0.12);
    }

    public static double CancelSpring(double timeSeconds) =>
        Math.Exp(-5.2 * timeSeconds) * (Math.Cos(15.0 * timeSeconds) + (5.2 / 15.0) * Math.Sin(15.0 * timeSeconds));

    public RopePoint EvaluatePoint(double u, double amount = 1.0)
    {
        var f = Math.Clamp(u, 0.0, 1.0);
        var influence = Math.Pow(ProximityToGrip(f, left: f <= GrabNormalized), 1.13);
        var x = f * Width + Shift * influence * amount;
        var y = AnchorY + 4.0 * Sag * f * (1.0 - f) + Pull * influence * amount;
        return new RopePoint(x, y);
    }

    public RopePoint EvaluateBrokenPoint(double u, bool left, double timeSeconds)
    {
        timeSeconds = double.IsFinite(timeSeconds) ? Math.Max(0, timeSeconds) : 0;
        var v = ProximityToGrip(u, left);
        var original = EvaluatePoint(u, amount: 1.0);
        var recoil = 20.0 * (1.0 - Math.Exp(-timeSeconds * 12.0));
        var settle = 40.0 * (1.0 - Math.Exp(-timeSeconds * 3.5));
        var flutter = 3.5
                      * Math.Sin(timeSeconds * 20.0 - v * 4.0)
                      * Math.Exp(-timeSeconds * 4.0)
                      * Math.Sin(v * Math.PI)
                      * (1.0 - Math.Exp(-timeSeconds * 12.0));

        return new RopePoint(
            original.X + (left ? -1.0 : 1.0) * recoil * v * v,
            original.Y + settle * v * v + flutter);
    }

    public RopeSlideSpec CreateSlide(double u, int rank)
    {
        var a = EvaluatePoint(u);
        var b = EvaluatePoint(GrabNormalized);
        var distance = Math.Max(8.0, double.Hypot(a.X - b.X, a.Y - b.Y));
        return new RopeSlideSpec(
            NormalizedU: u,
            IsLeftOfBreak: u <= GrabNormalized,
            DelaySeconds: rank * 0.022,
            DurationSeconds: Math.Sqrt(2.0 * distance / 1800.0),
            LaunchSpeed: Math.Sqrt(2.0 * 1800.0 * distance));
    }

    public RopeCardPose EvaluateSlidePose(RopeSlideSpec slide, double timeSeconds)
    {
        var elapsed = Math.Max(0.0, timeSeconds - slide.DelaySeconds);
        var sign = slide.IsLeftOfBreak ? -1.0 : 1.0;

        if (slide.DurationSeconds > 0 && elapsed <= slide.DurationSeconds)
        {
            var progress = Math.Pow(elapsed / slide.DurationSeconds, 2.0);
            var u = slide.NormalizedU + (GrabNormalized - slide.NormalizedU) * progress;
            var pt = EvaluateBrokenPoint(u, slide.IsLeftOfBreak, timeSeconds);
            return new RopeCardPose(pt.X, pt.Y, sign * 6.0 * progress);
        }

        var departure = slide.DelaySeconds + slide.DurationSeconds;
        var flight = timeSeconds - departure;
        var start = EvaluateBrokenPoint(GrabNormalized, slide.IsLeftOfBreak, departure);
        var previous = EvaluateBrokenPoint(GrabNormalized + sign * 0.006, slide.IsLeftOfBreak, departure);
        var len = Math.Max(1.0, double.Hypot(start.X - previous.X, start.Y - previous.Y));
        var vx = (start.X - previous.X) / len * slide.LaunchSpeed * 0.5;
        var vy = (start.Y - previous.Y) / len * slide.LaunchSpeed * 0.65;

        return new RopeCardPose(
            start.X + vx * flight,
            start.Y + vy * flight + 850.0 * flight * flight,
            sign * (6.0 + 36.0 * flight));
    }

    private double ProximityToGrip(double u, bool left)
    {
        if (left)
        {
            var denom = Math.Max(0.0001, GrabNormalized - LeftAnchorNormalized);
            return Math.Clamp((u - LeftAnchorNormalized) / denom, 0.0, 1.0);
        }
        else
        {
            var denom = Math.Max(0.0001, 1.0 - GrabNormalized);
            return Math.Clamp((1.0 - u) / denom, 0.0, 1.0);
        }
    }
}
