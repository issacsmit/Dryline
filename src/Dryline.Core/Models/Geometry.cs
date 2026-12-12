namespace Dryline.Core.Models;

public readonly record struct PixelPoint(int X, int Y);

public readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    public int Right => int.CreateSaturating((long)Left + Width);
    public int Bottom => int.CreateSaturating((long)Top + Height);

    public bool Contains(PixelPoint point) =>
        point.X >= Left && point.X < (long)Left + Width && point.Y >= Top && point.Y < (long)Top + Height;
}

public sealed record MonitorInfo(
    string DeviceName,
    PixelRect Bounds,
    PixelRect WorkArea,
    double DpiScaleX,
    double DpiScaleY,
    bool IsPrimary)
{
    private static double ValidScale(double value) => double.IsFinite(value) && value > 0 ? value : 1.0;

    public double DipLeft => Bounds.Left / ValidScale(DpiScaleX);
    public double DipTop => Bounds.Top / ValidScale(DpiScaleY);
    public double DipWidth => Bounds.Width / ValidScale(DpiScaleX);
    public double DipHeight => Bounds.Height / ValidScale(DpiScaleY);
}
