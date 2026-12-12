using System.Globalization;
using Dryline.Core.Collections;
using Dryline.Core.Models;
using Dryline.Core.Text;
using Xunit;

namespace Dryline.Core.Tests;

public sealed class TrackAFeaturesTests
{
    [Fact]
    public void HotKeyBinding_FormatsAndValidatesBindings()
    {
        Assert.Equal("Alt+A", HotKeyBinding.DefaultCapture.ToDisplayString());
        Assert.Equal("Ctrl+Alt+T", HotKeyBinding.DefaultToggleLine.ToDisplayString());
        Assert.Equal("Ctrl+Alt+K", HotKeyBinding.DefaultSearch.ToDisplayString());
        Assert.True(new HotKeyBinding(HotKeyModifiers.None, 0x70).IsValid); // F1 allowed standalone
        Assert.Equal("F1", new HotKeyBinding(HotKeyModifiers.None, 0x70).ToDisplayString());
        Assert.True(new HotKeyBinding(HotKeyModifiers.None, 0x2C).IsValid); // PrintScreen allowed standalone
        Assert.Equal("PrtScr", new HotKeyBinding(HotKeyModifiers.None, 0x2C).ToDisplayString());
        Assert.False(new HotKeyBinding(HotKeyModifiers.None, 0x41).IsValid); // Bare 'A' rejected
    }

    [Fact]
    public void AppSettings_SanitizeMigratesLegacySearchHotKeyFromQqConflict()
    {
        var legacy = new AppSettings(SearchHotKey: HotKeyBinding.LegacyDefaultSearch, SettingsVersion: 0);
        var migrated = legacy.Sanitize();
        Assert.Equal(HotKeyBinding.DefaultSearch, migrated.EffectiveSearchHotKey);
        Assert.Equal(AppSettings.CurrentSettingsVersion, migrated.SettingsVersion);

        // Explicit user choice on current schema is preserved.
        var explicitUser = new AppSettings(
            SearchHotKey: HotKeyBinding.LegacyDefaultSearch,
            SettingsVersion: AppSettings.CurrentSettingsVersion);
        Assert.Equal(HotKeyBinding.LegacyDefaultSearch, explicitUser.Sanitize().EffectiveSearchHotKey);
    }

    [Fact]
    public void AppSettings_SanitizeClampsOutOfRangeValues()
    {
        var dirty = new AppSettings(
            DwellDelayMs: 10,
            EdgePushThresholdUnits: 999,
            MaxUnpinnedItems: 1,
            CaptureHotKey: new HotKeyBinding(HotKeyModifiers.None, 0x41));

        var clean = dirty.Sanitize();
        Assert.Equal(100, clean.DwellDelayMs);
        Assert.Equal(80, clean.EdgePushThresholdUnits);
        Assert.Equal(6, clean.MaxUnpinnedItems);
        Assert.Equal(HotKeyBinding.DefaultCapture, clean.EffectiveCaptureHotKey);
    }

    [Fact]
    public void PixelColorFormatter_FormatsUppercaseHex()
    {
        Assert.Equal("#1A2B3C", PixelColorFormatter.ToHex(0x1A, 0x2B, 0x3C));
        Assert.Equal("#00FF08", PixelColorFormatter.ToHex(0, 255, 8));
    }

    [Fact]
    public void ClotheslineStore_RemoveManyAndUndoBatchRestoresAllAtOnce()
    {
        var store = new ClotheslineStore();
        store.Add(MakeItem("a", "HA"));
        store.Add(MakeItem("b", "HB"));
        store.Add(MakeItem("c", "HC"));

        var removed = store.RemoveMany(["a", "c"]);
        Assert.Equal(2, removed.Count);
        Assert.Single(store.Items);
        Assert.Equal("b", store.Items[0].Id);

        Assert.True(store.TryUndoBatch(out var restored));
        Assert.Equal(2, restored.Count);
        Assert.Equal(3, store.Items.Count);
    }

    [Fact]
    public void ClotheslineStore_UnlimitedCapacityDoesNotEvictAndLowerCapEvictsOldestUnpinnedOnly()
    {
        var unlimited = new AppSettings(MaxUnpinnedItems: AppSettings.UnlimitedUnpinnedItems, ThemeMode: AppThemeMode.Light).Sanitize();
        Assert.Equal(AppSettings.UnlimitedUnpinnedItems, unlimited.MaxUnpinnedItems);
        Assert.Equal(AppThemeMode.Light, unlimited.ThemeMode);

        var store = new ClotheslineStore(AppSettings.UnlimitedUnpinnedItems);
        Assert.True(store.IsUnlimitedCapacity);

        store.Add(MakeItem("p1", "HP1") with { IsPinned = true });
        for (var i = 0; i < 65; i++)
        {
            var res = store.Add(MakeItem($"u{i}", $"HU{i}"));
            Assert.Empty(res.EvictedItems);
        }
        Assert.Equal(66, store.Items.Count);

        var evicted = store.SetMaxUnpinnedItems(12);
        Assert.Equal(53, evicted.Count);
        Assert.Equal("u0", evicted[0].Id);
        Assert.Equal("u52", evicted[^1].Id);
        Assert.Equal(1, store.PinnedCount);
        Assert.Equal(12, store.UnpinnedCount);
    }

    [Fact]
    public void AppSettings_LanguageModeResolvesSystemAndSanitizesInvalidEnum()
    {
        Assert.True(AppSettings.ResolveUseChinese(AppLanguageMode.System, CultureInfo.GetCultureInfo("zh-CN")));
        Assert.True(AppSettings.ResolveUseChinese(AppLanguageMode.System, CultureInfo.GetCultureInfo("zh-SG")));
        Assert.False(AppSettings.ResolveUseChinese(AppLanguageMode.System, CultureInfo.GetCultureInfo("en-US")));
        Assert.False(AppSettings.ResolveUseChinese(AppLanguageMode.System, CultureInfo.GetCultureInfo("ja-JP")));
        Assert.True(AppSettings.ResolveUseChinese(AppLanguageMode.Chinese, CultureInfo.GetCultureInfo("en-US")));
        Assert.False(AppSettings.ResolveUseChinese(AppLanguageMode.English, CultureInfo.GetCultureInfo("zh-CN")));

        var invalid = new AppSettings(LanguageMode: (AppLanguageMode)999).Sanitize();
        Assert.Equal(AppLanguageMode.System, invalid.LanguageMode);

        var explicitEn = new AppSettings(LanguageMode: AppLanguageMode.English).Sanitize();
        Assert.Equal(AppLanguageMode.English, explicitEn.LanguageMode);
    }

    private static DrylineItem MakeItem(string id, string hash) =>
        new(id, $"C:\\items\\{id}.png", hash, 800, 600, DateTimeOffset.UtcNow, CaptureSource.RegionCapture);
}
