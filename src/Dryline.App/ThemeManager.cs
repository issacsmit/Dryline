using System.Windows;
using System.Windows.Media;
using Dryline.Core.Models;
using Dryline.Platform.Tray;

namespace Dryline.App;

/// <summary>
/// Manages Dryline's dynamic Light / Dark / Follow-System UI theme tokens across
/// ContextMenus, SettingsWindow, and the OCR SearchCapsule.
/// </summary>
public static class ThemeManager
{
    public static AppThemeMode CurrentMode { get; private set; } = AppThemeMode.System;
    public static bool IsDarkActive { get; private set; } = true;

    public static event EventHandler<bool>? ThemeApplied;

    public static bool ResolveIsDark(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => !DrylineIconFactory.IsLightAppTheme()
    };

    public static void Apply(AppThemeMode mode)
    {
        CurrentMode = mode;
        ApplyResolved(ResolveIsDark(mode));
    }

    public static void Preview(AppThemeMode mode)
    {
        ApplyResolved(ResolveIsDark(mode));
    }

    public static void RefreshIfFollowingSystem()
    {
        if (CurrentMode == AppThemeMode.System)
        {
            ApplyResolved(ResolveIsDark(AppThemeMode.System));
        }
    }

    private static void ApplyResolved(bool isDark)
    {
        IsDarkActive = isDark;
        var res = Application.Current?.Resources;
        if (res is null)
        {
            return;
        }

        if (isDark)
        {
            SetBrush(res, "MenuBackgroundBrush", Color.FromArgb(0xF5, 0x1A, 0x1D, 0x24));
            SetBrush(res, "MenuBorderBrush", Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "MenuTextBrush", Color.FromRgb(0xEF, 0xF2, 0xF7));
            SetBrush(res, "MenuMutedTextBrush", Color.FromRgb(0x7E, 0x88, 0x98));
            SetBrush(res, "MenuHoverBrush", Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "MenuHoverTextBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "MenuSeparatorBrush", Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "MenuDisabledBrush", Color.FromRgb(0x5C, 0x65, 0x74));
            SetBrush(res, "AccentCheckBrush", Color.FromRgb(0x89, 0xB4, 0xFF));
            res["MenuShadowOpacity"] = 0.44;

            SetBrush(res, "SurfaceWindowBrush", Color.FromRgb(0x16, 0x19, 0x20));
            SetBrush(res, "SurfaceCardBrush", Color.FromRgb(0x1E, 0x22, 0x2B));
            SetBrush(res, "SurfaceCardBorderBrush", Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfaceControlBrush", Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfaceControlBorderBrush", Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfaceControlHoverBrush", Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfacePillTrackBrush", Color.FromRgb(0x12, 0x15, 0x1B));
            SetBrush(res, "SurfacePillTrackBorderBrush", Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfacePillActiveBrush", Color.FromRgb(0x2B, 0x33, 0x44));
            SetBrush(res, "SurfacePillActiveBorderBrush", Color.FromArgb(0x42, 0xB6, 0xCE, 0xFF));
            SetBrush(res, "SurfacePillHoverBrush", Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));

            SetBrush(res, "TextPrimaryBrush", Color.FromRgb(0xF3, 0xF6, 0xFB));
            SetBrush(res, "TextSecondaryBrush", Color.FromRgb(0xC2, 0xCA, 0xD8));
            SetBrush(res, "TextMutedBrush", Color.FromRgb(0x8A, 0x94, 0xA6));
            SetBrush(res, "AccentPrimaryBrush", Color.FromRgb(0xE8, 0xEE, 0xF7));
            SetBrush(res, "AccentPrimaryHoverBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "TextOnAccentBrush", Color.FromRgb(0x12, 0x15, 0x1C));
            SetBrush(res, "AccentBlueBrush", Color.FromRgb(0x7C, 0xAA, 0xFF));
            SetBrush(res, "AccentLinkBrush", Color.FromRgb(0x8F, 0xAE, 0xE6));
            SetBrush(res, "WarningTextBrush", Color.FromRgb(0xF2, 0xB8, 0x80));
            SetBrush(res, "DangerTextBrush", Color.FromRgb(0xF0, 0x8A, 0x8A));
            SetBrush(res, "SliderTrackBrush", Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SwitchOffBrush", Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SwitchOnBrush", Color.FromRgb(0x5B, 0x92, 0xF7));
            SetBrush(res, "SwitchThumbBrush", Color.FromRgb(0xFA, 0xFC, 0xFF));

            SetBrush(res, "SearchCapsuleBgBrush", Color.FromArgb(0xE2, 0x1A, 0x1C, 0x22));
            SetBrush(res, "SearchCapsuleBorderBrush", Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "SearchCapsuleTextBrush", Color.FromRgb(0xF3, 0xF5, 0xF8));
            SetBrush(res, "SearchCapsuleIconBrush", Color.FromRgb(0x94, 0xA0, 0xB2));

            SetBrush(res, "TopEdgeHintBgBrush", Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "TopEdgeHintBorderBrush", Color.FromArgb(0x44, 0x00, 0x00, 0x00));
        }
        else
        {
            SetBrush(res, "MenuBackgroundBrush", Color.FromArgb(0xFA, 0xF9, 0xFA, 0xFC));
            SetBrush(res, "MenuBorderBrush", Color.FromArgb(0x1C, 0x0F, 0x17, 0x2A));
            SetBrush(res, "MenuTextBrush", Color.FromRgb(0x18, 0x1D, 0x27));
            SetBrush(res, "MenuMutedTextBrush", Color.FromRgb(0x6B, 0x76, 0x88));
            SetBrush(res, "MenuHoverBrush", Color.FromArgb(0x0E, 0x0F, 0x17, 0x2A));
            SetBrush(res, "MenuHoverTextBrush", Color.FromRgb(0x0B, 0x10, 0x1A));
            SetBrush(res, "MenuSeparatorBrush", Color.FromArgb(0x14, 0x0F, 0x17, 0x2A));
            SetBrush(res, "MenuDisabledBrush", Color.FromRgb(0xA0, 0xAA, 0xB8));
            SetBrush(res, "AccentCheckBrush", Color.FromRgb(0x25, 0x63, 0xEB));
            res["MenuShadowOpacity"] = 0.18;

            SetBrush(res, "SurfaceWindowBrush", Color.FromRgb(0xF5, 0xF7, 0xFA));
            SetBrush(res, "SurfaceCardBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfaceCardBorderBrush", Color.FromArgb(0x16, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SurfaceControlBrush", Color.FromRgb(0xF3, 0xF5, 0xF9));
            SetBrush(res, "SurfaceControlBorderBrush", Color.FromArgb(0x1F, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SurfaceControlHoverBrush", Color.FromRgb(0xEA, 0xEE, 0xF5));
            SetBrush(res, "SurfacePillTrackBrush", Color.FromRgb(0xEC, 0xF0, 0xF6));
            SetBrush(res, "SurfacePillTrackBorderBrush", Color.FromArgb(0x14, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SurfacePillActiveBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "SurfacePillActiveBorderBrush", Color.FromArgb(0x24, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SurfacePillHoverBrush", Color.FromArgb(0x0B, 0x0F, 0x17, 0x2A));

            SetBrush(res, "TextPrimaryBrush", Color.FromRgb(0x14, 0x18, 0x22));
            SetBrush(res, "TextSecondaryBrush", Color.FromRgb(0x47, 0x52, 0x64));
            SetBrush(res, "TextMutedBrush", Color.FromRgb(0x6E, 0x78, 0x8A));
            SetBrush(res, "AccentPrimaryBrush", Color.FromRgb(0x18, 0x1D, 0x27));
            SetBrush(res, "AccentPrimaryHoverBrush", Color.FromRgb(0x2A, 0x32, 0x42));
            SetBrush(res, "TextOnAccentBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
            SetBrush(res, "AccentBlueBrush", Color.FromRgb(0x25, 0x63, 0xEB));
            SetBrush(res, "AccentLinkBrush", Color.FromRgb(0x25, 0x63, 0xEB));
            SetBrush(res, "WarningTextBrush", Color.FromRgb(0xB4, 0x53, 0x09));
            SetBrush(res, "DangerTextBrush", Color.FromRgb(0xC6, 0x28, 0x28));
            SetBrush(res, "SliderTrackBrush", Color.FromArgb(0x22, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SwitchOffBrush", Color.FromArgb(0x24, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SwitchOnBrush", Color.FromRgb(0x25, 0x63, 0xEB));
            SetBrush(res, "SwitchThumbBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));

            SetBrush(res, "SearchCapsuleBgBrush", Color.FromArgb(0xEC, 0xFA, 0xFC, 0xFF));
            SetBrush(res, "SearchCapsuleBorderBrush", Color.FromArgb(0x24, 0x0F, 0x17, 0x2A));
            SetBrush(res, "SearchCapsuleTextBrush", Color.FromRgb(0x14, 0x18, 0x22));
            SetBrush(res, "SearchCapsuleIconBrush", Color.FromRgb(0x64, 0x70, 0x82));

            SetBrush(res, "TopEdgeHintBgBrush", Color.FromArgb(0x6E, 0x14, 0x18, 0x22));
            SetBrush(res, "TopEdgeHintBorderBrush", Color.FromArgb(0x56, 0xFF, 0xFF, 0xFF));
        }

        ThemeApplied?.Invoke(null, isDark);
    }

    private static void SetBrush(ResourceDictionary res, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        res[key] = brush;
    }
}
