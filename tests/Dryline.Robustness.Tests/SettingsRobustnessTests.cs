using System.Globalization;
using Dryline.Core.Models;
using Xunit;

namespace Dryline.Robustness.Tests;

public sealed class SettingsRobustnessTests
{
    [Fact]
    public void Sanitize_ResetsInvalidTriggerMode()
    {
        var settings = new AppSettings(TriggerMode: (TopEdgeTriggerMode)99);
        Assert.Equal(TopEdgeTriggerMode.ShortDwell, settings.Sanitize().TriggerMode);
        Assert.Equal(TopEdgeTriggerMode.ShortDwell, settings.ToTriggerConfig().Mode);
    }

    [Fact]
    public void Sanitize_ReservesUnlimitedForZero()
    {
        Assert.Equal(24, new AppSettings(MaxUnpinnedItems: -10).Sanitize().MaxUnpinnedItems);
        Assert.Equal(0, new AppSettings(MaxUnpinnedItems: 0).Sanitize().MaxUnpinnedItems);
    }

    [Fact]
    public void Sanitize_ClampsNumericRanges()
    {
        var sanitized = new AppSettings(
            DwellDelayMs: int.MaxValue,
            EdgePushThresholdUnits: int.MinValue,
            MaxUnpinnedItems: 9999).Sanitize();

        Assert.Equal(450, sanitized.DwellDelayMs);
        Assert.Equal(12, sanitized.EdgePushThresholdUnits);
        Assert.Equal(60, sanitized.MaxUnpinnedItems);
        Assert.Equal(AppSettings.CurrentSettingsVersion, sanitized.SettingsVersion);
    }

    [Fact]
    public void Sanitize_IsIdempotent()
    {
        var once = new AppSettings(DwellDelayMs: 5, MaxUnpinnedItems: 1).Sanitize();
        var twice = once.Sanitize();
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Sanitize_ReplacesInvalidHotKeysWithDefaults()
    {
        var sanitized = new AppSettings(
            CaptureHotKey: new HotKeyBinding(HotKeyModifiers.None, 0x41), // 无修饰键的字母键：非法
            ToggleLineHotKey: new HotKeyBinding(HotKeyModifiers.Control, 0), // 无主键
            SearchHotKey: null).Sanitize();

        Assert.Equal(HotKeyBinding.DefaultCapture, sanitized.CaptureHotKey);
        Assert.Equal(HotKeyBinding.DefaultToggleLine, sanitized.ToggleLineHotKey);
        Assert.Equal(HotKeyBinding.DefaultSearch, sanitized.SearchHotKey);
    }

    [Fact]
    public void Sanitize_PreservesExplicitlyUnsetHotKeys()
    {
        var sanitized = new AppSettings(
            CaptureHotKey: HotKeyBinding.Unset,
            ToggleLineHotKey: HotKeyBinding.DefaultToggleLine,
            SearchHotKey: HotKeyBinding.Unset).Sanitize();

        Assert.True(sanitized.EffectiveCaptureHotKey.IsUnset);
        Assert.Equal(HotKeyBinding.DefaultToggleLine, sanitized.EffectiveToggleLineHotKey);
        Assert.True(sanitized.EffectiveSearchHotKey.IsUnset);
    }

    [Fact]
    public void Sanitize_MigratesLegacySearchHotKey()
    {
        var legacy = new AppSettings(
            SettingsVersion: 1,
            SearchHotKey: HotKeyBinding.LegacyDefaultSearch);

        var sanitized = legacy.Sanitize();

        Assert.Equal(HotKeyBinding.DefaultSearch, sanitized.SearchHotKey);
    }

    [Fact]
    public void Sanitize_KeepsUserCustomizedLegacyLookingHotKeyOnCurrentVersion()
    {
        // 当前版本的用户如果显式设置了 Ctrl+Alt+F，不应被迁移覆盖。
        var current = new AppSettings(
            SettingsVersion: AppSettings.CurrentSettingsVersion,
            SearchHotKey: HotKeyBinding.LegacyDefaultSearch);

        var sanitized = current.Sanitize();

        Assert.Equal(HotKeyBinding.LegacyDefaultSearch, sanitized.SearchHotKey);
    }

    [Fact]
    public void Sanitize_FallsBackForOutOfRangeEnums()
    {
        var sanitized = new AppSettings(
            ThemeMode: (AppThemeMode)42,
            LanguageMode: (AppLanguageMode)42).Sanitize();

        Assert.Equal(AppThemeMode.System, sanitized.ThemeMode);
        Assert.Equal(AppLanguageMode.System, sanitized.LanguageMode);
    }

    [Fact]
    public void ToTriggerConfig_ClampsIndependentlyOfSanitize()
    {
        var config = new AppSettings(DwellDelayMs: 1, EdgePushThresholdUnits: 9999).ToTriggerConfig();
        Assert.Equal(100, config.DwellDelayMs);
        Assert.Equal(80, config.EdgePushThresholdUnits);
    }

    [Theory]
    [InlineData(AppLanguageMode.Chinese, "en-US", true)]
    [InlineData(AppLanguageMode.English, "zh-CN", false)]
    [InlineData(AppLanguageMode.System, "zh-CN", true)]
    [InlineData(AppLanguageMode.System, "zh-TW", true)]
    [InlineData(AppLanguageMode.System, "en-US", false)]
    public void ResolveUseChinese_FollowsModeAndCulture(AppLanguageMode mode, string culture, bool expected)
    {
        Assert.Equal(expected, AppSettings.ResolveUseChinese(mode, new CultureInfo(culture)));
    }

    [Fact]
    public void ResolveUseChinese_UsesEnglishForJapaneseAndKorean()
    {
        Assert.False(AppSettings.ResolveUseChinese(AppLanguageMode.System, new CultureInfo("ja-JP")));
        Assert.False(AppSettings.ResolveUseChinese(AppLanguageMode.System, new CultureInfo("ko-KR")));
    }

    // ---------- 热键 ----------

    [Theory]
    [InlineData(HotKeyModifiers.None, 0x41, false)]  // 无修饰键的字母键
    [InlineData(HotKeyModifiers.None, 0x70, true)]   // F1
    [InlineData(HotKeyModifiers.None, 0x2C, true)]   // PrintScreen
    [InlineData(HotKeyModifiers.Alt, 0x41, true)]
    [InlineData(HotKeyModifiers.Alt, 0, false)]      // 无主键
    [InlineData(HotKeyModifiers.Alt, 0xFFFF, false)]
    [InlineData(HotKeyModifiers.Control, 0xA1, false)]
    [InlineData(HotKeyModifiers.Alt, 0x5B, false)]
    public void HotKeyBinding_IsValid(HotKeyModifiers modifiers, uint vk, bool expected)
    {
        Assert.Equal(expected, new HotKeyBinding(modifiers, vk).IsValid);
    }

    [Fact]
    public void HotKeyBinding_ToDisplayString_HandlesUnknownVirtualKey()
    {
        var text = new HotKeyBinding(HotKeyModifiers.Control | HotKeyModifiers.Alt, 0xFFFF).ToDisplayString();
        Assert.Equal("Ctrl+Alt+0xFFFF", text);
    }

    [Fact]
    public void HotKeyBinding_ToDisplayString_UnsetLabel()
    {
        Assert.Equal("未设置", new HotKeyBinding(HotKeyModifiers.None, 0).ToDisplayString());
        Assert.Equal("NONE", new HotKeyBinding(HotKeyModifiers.None, 0).ToDisplayString("NONE"));
    }

    [Fact]
    public void HotKeyBinding_RejectsUndefinedModifierBits()
    {
        Assert.False(new HotKeyBinding((HotKeyModifiers)0x10, 0x41).IsValid);
    }

    // ---------- 几何 ----------

    [Fact]
    public void PixelRect_ExtremeCoordinatesDoNotWrap()
    {
        var rect = new PixelRect(int.MaxValue - 10, int.MaxValue - 10, 100, 100);
        Assert.Equal(int.MaxValue, rect.Right);
        Assert.Equal(int.MaxValue, rect.Bottom);
        Assert.True(rect.Contains(new PixelPoint(int.MaxValue, int.MaxValue)));
    }

    [Fact]
    public void MonitorInfo_InvalidScaleFallsBackToPixels()
    {
        var bounds = new PixelRect(-1920, -100, 1920, 1080);
        var monitor = new MonitorInfo("D", bounds, bounds, 0, double.NaN, true);
        Assert.Equal(-1920, monitor.DipLeft);
        Assert.Equal(-100, monitor.DipTop);
        Assert.Equal(1920, monitor.DipWidth);
        Assert.Equal(1080, monitor.DipHeight);
    }
}
