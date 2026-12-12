namespace Dryline.Core.Text;

public static class PixelColorFormatter
{
    public static string ToHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";
}
