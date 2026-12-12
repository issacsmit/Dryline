namespace Dryline.Core.Models;

public enum TopEdgeTriggerMode
{
    ShortDwell,
    EdgePush
}

public sealed record TopEdgeTriggerConfig(
    TopEdgeTriggerMode Mode = TopEdgeTriggerMode.ShortDwell,
    double HotZoneStartRatio = 0.30,
    double HotZoneEndRatio = 0.70,
    double? HotZoneWidthDip = 128.0,
    int HotZoneThicknessPx = 4,
    int DwellDelayMs = 200,
    int EdgePushThresholdUnits = 28,
    int EdgePushWindowMs = 220,
    int PostRetractCooldownMs = 350);
