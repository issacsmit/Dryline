using System.Globalization;

namespace Dryline.Core.Models;

public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum AppLanguageMode
{
    System = 0,
    Chinese = 1,
    English = 2
}

public sealed record AppSettings(
    TopEdgeTriggerMode TriggerMode = TopEdgeTriggerMode.ShortDwell,
    int DwellDelayMs = 200,
    int EdgePushThresholdUnits = 28,
    int MaxUnpinnedItems = 24,
    bool AutoCopyAfterCapture = true,
    bool WatchScreenshotsFolder = false,
    bool LaunchAtStartup = false,
    HotKeyBinding? CaptureHotKey = null,
    HotKeyBinding? ToggleLineHotKey = null,
    HotKeyBinding? SearchHotKey = null,
    int SettingsVersion = 0,
    AppThemeMode ThemeMode = AppThemeMode.System,
    AppLanguageMode LanguageMode = AppLanguageMode.System,
    bool SourcesConfigured = false,
    bool WatchClipboard = false,
    string? ScreenshotsFolder = null,
    bool IntakePaused = false,
    bool RevealOnCapture = true)
{
    public const int CurrentSettingsVersion = 3;
    public const int UnlimitedUnpinnedItems = 0;

    public HotKeyBinding EffectiveCaptureHotKey => CaptureHotKey ?? HotKeyBinding.DefaultCapture;
    public HotKeyBinding EffectiveToggleLineHotKey => ToggleLineHotKey ?? HotKeyBinding.DefaultToggleLine;
    public HotKeyBinding EffectiveSearchHotKey => SearchHotKey ?? HotKeyBinding.DefaultSearch;

    public static bool ResolveUseChinese(AppLanguageMode mode, CultureInfo? uiCulture = null) => mode switch
    {
        AppLanguageMode.Chinese => true,
        AppLanguageMode.English => false,
        _ => (uiCulture ?? CultureInfo.CurrentUICulture)
            .TwoLetterISOLanguageName
            .Equals("zh", StringComparison.OrdinalIgnoreCase)
    };

    public AppSettings Sanitize()
    {
        var searchKey = SanitizeHotKey(SearchHotKey, HotKeyBinding.DefaultSearch);
        if (SettingsVersion < 2 && searchKey == HotKeyBinding.LegacyDefaultSearch)
        {
            // Migrate legacy default Ctrl+Alt+F (conflicts with QQ screen translation) to Ctrl+Alt+K.
            searchKey = HotKeyBinding.DefaultSearch;
        }

        var safeTheme = Enum.IsDefined(ThemeMode) ? ThemeMode : AppThemeMode.System;
        var safeLanguage = Enum.IsDefined(LanguageMode) ? LanguageMode : AppLanguageMode.System;
        var safeMaxUnpinned = MaxUnpinnedItems switch
        {
            < 0 => new AppSettings().MaxUnpinnedItems,
            UnlimitedUnpinnedItems => UnlimitedUnpinnedItems,
            _ => Math.Clamp(MaxUnpinnedItems, 6, 60)
        };

        return this with
        {
            // Pre-v3 "watch" was a default, not an explicit choice of a directory.
            WatchScreenshotsFolder = SourcesConfigured && WatchScreenshotsFolder &&
                !string.IsNullOrWhiteSpace(ScreenshotsFolder) && Path.IsPathFullyQualified(ScreenshotsFolder),
            WatchClipboard = SourcesConfigured && WatchClipboard,
            TriggerMode = Enum.IsDefined(TriggerMode) ? TriggerMode : TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs = Math.Clamp(DwellDelayMs, 100, 450),
            EdgePushThresholdUnits = Math.Clamp(EdgePushThresholdUnits, 12, 80),
            MaxUnpinnedItems = safeMaxUnpinned,
            CaptureHotKey = SanitizeHotKey(CaptureHotKey, HotKeyBinding.DefaultCapture),
            ToggleLineHotKey = SanitizeHotKey(ToggleLineHotKey, HotKeyBinding.DefaultToggleLine),
            SearchHotKey = searchKey,
            SettingsVersion = Math.Max(SettingsVersion, CurrentSettingsVersion),
            ThemeMode = safeTheme,
            LanguageMode = safeLanguage
        };
    }

    private static HotKeyBinding SanitizeHotKey(HotKeyBinding? configured, HotKeyBinding fallback) =>
        configured is not null && (configured.IsUnset || configured.IsValid) ? configured : fallback;

    public TopEdgeTriggerConfig ToTriggerConfig() => new(
        Mode: Enum.IsDefined(TriggerMode) ? TriggerMode : TopEdgeTriggerMode.ShortDwell,
        DwellDelayMs: Math.Clamp(DwellDelayMs, 100, 450),
        EdgePushThresholdUnits: Math.Clamp(EdgePushThresholdUnits, 12, 80));
}

public sealed record WindowSnapTarget(
    nint Handle,
    string Title,
    PixelRect Bounds);
