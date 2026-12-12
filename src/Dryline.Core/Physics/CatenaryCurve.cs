namespace Dryline.Core.Physics;

/// <summary>
/// Evaluates Tendedero's edge-to-edge parabolic hanging curve with graceful sag.
/// </summary>
public static class CatenaryCurve
{
    public const double DefaultAnchorY = 14.0;

    public static double ComputeSag(double spanWidth)
    {
        if (!double.IsFinite(spanWidth) || spanWidth <= 0)
        {
            return 24.0;
        }

        // Generous graceful arc inspired by Tendedero's min(30, width * 0.018), slightly deeper for Windows top edge (no menu bar).
        return Math.Min(38.0, Math.Max(18.0, spanWidth * 0.022));
    }

    public static double EvaluateY(double x, double spanWidth, double anchorY = DefaultAnchorY, double? maxSag = null)
    {
        if (!double.IsFinite(spanWidth) || spanWidth <= 0 || !double.IsFinite(x))
        {
            return anchorY;
        }

        var sag = maxSag ?? ComputeSag(spanWidth);
        var t = Math.Clamp(x / spanWidth, 0.0, 1.0);
        return anchorY + 4.0 * t * (1.0 - t) * sag;
    }

    public static double EvaluateSlopeAngleDegrees(double x, double spanWidth, double? maxSag = null)
    {
        if (!double.IsFinite(spanWidth) || spanWidth <= 0 || !double.IsFinite(x))
        {
            return 0.0;
        }

        var sag = maxSag ?? ComputeSag(spanWidth);
        var t = Math.Clamp(x / spanWidth, 0.0, 1.0);
        var dyDx = (4.0 * sag * (1.0 - 2.0 * t)) / spanWidth;
        return Math.Atan(dyDx) * (180.0 / Math.PI);
    }
}
