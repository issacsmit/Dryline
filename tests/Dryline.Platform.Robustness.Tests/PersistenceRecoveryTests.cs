using System;
using System.IO;
using System.Linq;
using Dryline.Core.Models;
using Dryline.Platform.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Dryline.Platform.Robustness.Tests;

/// <summary>
/// 数据完整性：索引丢失后的恢复能力、配置降级、未知字段保留。
/// </summary>
public sealed class PersistenceRecoveryTests
{
    private readonly ITestOutputHelper _output;

    public PersistenceRecoveryTests(ITestOutputHelper output) => _output = output;

    // ---------- 索引丢失 / 损坏后的恢复 ----------

    [Fact]
    public void Manifest_RecoversOrphanPngsAfterIndexLoss()
    {
        using var dir = new TempDir();
        var itemsDir = Path.Combine(dir.Path, "items");
        Directory.CreateDirectory(itemsDir);

        var orphans = new[]
        {
            Path.Combine(itemsDir, "Dryline_20260101_101010_a.png"),
            Path.Combine(itemsDir, "Dryline_20260101_101011_b.png"),
            Path.Combine(itemsDir, "Dryline_20260101_101012_c.png")
        };
        for (var i = 0; i < orphans.Length; i++)
        {
            var width = 80 + i;
            var png = StaRunner.Run(() => TestImages.CreatePng(width, 64));
            File.WriteAllBytes(orphans[i], png);
        }

        // 模拟索引被删除 / 损坏（异常关机、外部编辑、磁盘错误）。
        dir.Write("index.json", "[{\"Id\": \"a\", \"FilePath\":");

        var store = new JsonManifestStore(dir.Path);
        var loaded = store.LoadItems();
        Assert.Equal(new[] { "a", "b", "c" }, loaded.Select(item => item.Id));

        var fresh = dir.WriteBytes(Path.Combine("items", "Dryline_20261211_120000_new.png"), [9]);
        store.SaveItems(loaded.Append(ManifestJson.Model("new", fresh)).ToArray());

        var indexText = File.ReadAllText(dir.File("index.json"));
        _output.WriteLine($"重建后的索引：{indexText.Replace(Environment.NewLine, " ")}");

        Assert.Contains("20260101_101010_a", indexText, StringComparison.Ordinal);
        Assert.All(orphans, path => Assert.True(File.Exists(path)));

        var reloaded = store.LoadItems();
        Assert.Equal(new[] { "a", "b", "c", "new" }, reloaded.Select(item => item.Id));
    }

    [Fact]
    public void Manifest_CorruptFile_IsArchivedAndLastGoodHistoryIsLoaded()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var store = new JsonManifestStore(dir.Path);
        store.SaveItems(new[] { ManifestJson.Model("a", png) });

        var original = File.ReadAllText(dir.File("index.json"));
        File.WriteAllText(dir.File("index.json"), original[..(original.Length / 2)]);

        Assert.Equal("a", Assert.Single(store.LoadItems()).Id);

        store.SaveItems(new[] { ManifestJson.Model("b", png) });

        var files = Directory.GetFiles(dir.Path).Select(Path.GetFileName).ToArray();
        _output.WriteLine($"目录内容：{string.Join(", ", files)}");

        Assert.Contains("index.json.bak", files, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(original[..(original.Length / 2)],
            File.ReadAllText(Assert.Single(Directory.GetFiles(dir.Path, "index.json.corrupt-*"))));
        Assert.Equal("b", Assert.Single(store.LoadItems()).Id);
    }

    [Fact]
    public void Manifest_UpdatePreservesUnknownFields()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var json = ManifestJson.Item("a", png).Replace("\"Id\": \"a\",", "\"Id\": \"a\", \"FutureField\": \"keep-me\",");
        dir.Write("index.json", $"[{json}]");

        var store = new JsonManifestStore(dir.Path);
        var loaded = store.LoadItems();
        Assert.Single(loaded);

        store.SaveItems([loaded.Single() with { IsPinned = true }]);

        var after = File.ReadAllText(dir.File("index.json"));
        Assert.Contains("keep-me", after, StringComparison.Ordinal);
        Assert.True(Assert.Single(store.LoadItems()).IsPinned);
    }

    [Fact]
    public void Manifest_Save_EmptyList_WritesEmptyArray()
    {
        using var dir = new TempDir();
        var store = new JsonManifestStore(dir.Path);

        store.SaveItems(Array.Empty<DrylineItem>());

        Assert.Equal("[]", File.ReadAllText(dir.File("index.json")).Trim());
        Assert.Empty(store.LoadItems());
    }

    // ---------- 设置损坏与降级 ----------

    [Fact]
    public void Settings_SingleBadField_UsesDefaultForOnlyThatField()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", """
        {
          "DwellDelayMs": 321,
          "MaxUnpinnedItems": 42,
          "EdgePushThresholdUnits": "not-a-number"
        }
        """);

        var store = new JsonSettingsStore(dir.Path);
        var settings = store.Load();

        _output.WriteLine($"加载结果：Dwell={settings.DwellDelayMs}, Max={settings.MaxUnpinnedItems}, EdgePush={settings.EdgePushThresholdUnits}");

        Assert.Equal(321, settings.DwellDelayMs);
        Assert.Equal(42, settings.MaxUnpinnedItems);
        Assert.Equal(28, settings.EdgePushThresholdUnits);
    }

    [Fact]
    public void Settings_CorruptFile_IsArchivedOnNextSaveAfterRecovery()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(dir.Path);
        store.Save(new AppSettings(DwellDelayMs: 333, MaxUnpinnedItems: 50, LaunchAtStartup: true));

        const string corrupt = "{\"DwellDelayMs\": 33";
        File.WriteAllText(dir.File("settings.json"), corrupt);

        var loaded = store.Load();
        Assert.Equal(333, loaded.DwellDelayMs);

        store.Save(loaded.Sanitize());

        Assert.Equal(corrupt, File.ReadAllText(Assert.Single(Directory.GetFiles(dir.Path, "settings.json.corrupt-*"))));
        Assert.Equal(333, store.Load().DwellDelayMs);
    }

    [Fact]
    public void Settings_NewerVersionAndUnknownFieldsSurviveSaving()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", """
        {
          "SettingsVersion": 99,
          "DwellDelayMs": 300,
          "FutureFeature": true
        }
        """);

        var store = new JsonSettingsStore(dir.Path);
        var loaded = store.Load();

        Assert.Equal(99, loaded.SettingsVersion);
        Assert.Equal(300, loaded.DwellDelayMs);

        var sanitized = loaded.Sanitize();

        store.Save(sanitized);

        var after = File.ReadAllText(dir.File("settings.json"));
        Assert.Contains("FutureFeature", after, StringComparison.Ordinal);
        Assert.Contains("\"SettingsVersion\": 99", after, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_StoreInstancesUseUniqueTemporaryPaths()
    {
        using var dir = new TempDir();
        var storeA = new JsonSettingsStore(dir.Path);
        var storeB = new JsonSettingsStore(dir.Path);
        storeA.Save(new AppSettings(DwellDelayMs: 111));

        using (File.Open(dir.File("settings.json.tmp"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var exA = Record.Exception(() => storeA.Save(new AppSettings(DwellDelayMs: 222)));
            var exB = Record.Exception(() => storeB.Save(new AppSettings(DwellDelayMs: 333)));

            Assert.Null(exA);
            Assert.Null(exB);
        }

        Assert.Equal(333, storeA.Load().DwellDelayMs);
        Assert.Equal(333, storeB.Load().DwellDelayMs);
    }

    [Fact]
    public void Settings_Load_LockedPrimaryUsesLastGoodBackup()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(dir.Path);
        store.Save(new AppSettings(DwellDelayMs: 321));

        using (File.Open(dir.File("settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var loaded = store.Load();
            Assert.Equal(321, loaded.DwellDelayMs);
        }
    }

    [Fact]
    public void Settings_Load_NegativeCapacityUsesDefault()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", """{"MaxUnpinnedItems": -1}""");

        var store = new JsonSettingsStore(dir.Path);
        var sanitized = store.Load().Sanitize();

        // 期望：负数容量应回退到安全默认值（例如 24），而不是"不限"。
        Assert.Equal(24, sanitized.MaxUnpinnedItems);
    }
}
