namespace Dryline.Core.Models;

[Flags]
public enum HotKeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

public sealed record HotKeyBinding(HotKeyModifiers Modifiers, uint VirtualKey)
{
    public static readonly HotKeyBinding Unset = new(HotKeyModifiers.None, 0);
    public static readonly HotKeyBinding DefaultCapture = new(HotKeyModifiers.Alt, 0x41); // Alt+A
    public static readonly HotKeyBinding DefaultToggleLine = new(HotKeyModifiers.Control | HotKeyModifiers.Alt, 0x54); // Ctrl+Alt+T
    public static readonly HotKeyBinding DefaultSearch = new(HotKeyModifiers.Control | HotKeyModifiers.Alt, 0x4B); // Ctrl+Alt+K
    public static readonly HotKeyBinding LegacyDefaultSearch = new(HotKeyModifiers.Control | HotKeyModifiers.Alt, 0x46); // Legacy Ctrl+Alt+F (conflicted with QQ)

    private const HotKeyModifiers ValidModifiers = HotKeyModifiers.Alt | HotKeyModifiers.Control |
        HotKeyModifiers.Shift | HotKeyModifiers.Win;

    public bool IsUnset => Modifiers == HotKeyModifiers.None && VirtualKey == 0;

    public bool IsValid =>
        VirtualKey is > 0 and < 0xFF
            and not (0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5)
        && (Modifiers & ~ValidModifiers) == 0
        && (Modifiers != HotKeyModifiers.None || IsFunctionOrPrintKey(VirtualKey));

    public string ToDisplayString(string unsetLabel = "未设置")
    {
        if (VirtualKey == 0)
        {
            return unsetLabel;
        }

        var parts = new List<string>(4);
        if (Modifiers.HasFlag(HotKeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotKeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotKeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotKeyModifiers.Win)) parts.Add("Win");
        parts.Add(FormatVirtualKey(VirtualKey));
        return string.Join("+", parts);
    }

    private static bool IsFunctionOrPrintKey(uint vk) =>
        (vk >= 0x70 && vk <= 0x87) || vk == 0x2C; // F1..F24 or PrintScreen

    private static string FormatVirtualKey(uint vk) => vk switch
    {
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        0x2C => "PrtScr",
        0x20 => "Space",
        0xC0 => "`",
        0xBD => "-",
        0xBB => "=",
        0xDB => "[",
        0xDD => "]",
        _ => $"0x{vk:X2}"
    };
}
