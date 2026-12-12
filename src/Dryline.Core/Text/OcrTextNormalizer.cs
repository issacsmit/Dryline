using System.Text;

namespace Dryline.Core.Text;

/// <summary>
/// Normalizes Windows.Media.Ocr output by collapsing spurious spaces inserted between
/// adjacent CJK characters while preserving spaces between Latin words and numbers.
/// </summary>
public static class OcrTextNormalizer
{
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        var previousWasCjk = false;
        var spaces = 0;
        foreach (var rune in raw.EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                spaces++;
                continue;
            }

            var currentIsCjk = IsCjk(rune.Value);
            if (spaces > 0 && !(previousWasCjk && currentIsCjk))
            {
                sb.Append(' ', spaces);
            }
            spaces = 0;
            sb.Append(rune);
            previousWasCjk = currentIsCjk;
        }

        return sb.ToString().Trim();
    }

    private static bool IsCjk(int codePoint) => codePoint is
        >= 0x4E00 and <= 0x9FFF or
        >= 0x3400 and <= 0x4DBF or
        >= 0x20000 and <= 0x2FA1F or
        >= 0x30000 and <= 0x323AF or
        >= 0x3000 and <= 0x30FF or
        >= 0xFF00 and <= 0xFFEF;
}
