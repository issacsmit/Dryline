using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dryline.Core.Models;
using Dryline.Platform.Storage;
using Xunit;

namespace Dryline.Platform.Robustness.Tests;

/// <summary>
/// 持久化层故障注入：损坏的 JSON、锁定的文件、并发写入、非法字段。
/// </summary>
public sealed class PersistenceFaultInjectionTests
{
    // ---------- 清单读取 ----------

    [Fact]
    public void Manifest_WithSingleNullEntry_PreservesOtherEntries()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var json = $"[{ManifestJson.Item("a", png)}, null]";
        dir.Write("index.json", json);

        var store = new JsonManifestStore(dir.Path);
        var items = store.LoadItems();

        Assert.Equal("a", Assert.Single(items).Id);
    }

    [Fact]
    public void Manifest_Truncated_RestoresValidBackup()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var full = $"[{ManifestJson.Item("a", png)}]";
        dir.Write("index.json.bak", full);
        dir.Write("index.json", full[..(full.Length / 2)]);
        var store = new JsonManifestStore(dir.Path);
        Assert.Equal("a", Assert.Single(store.LoadItems()).Id);
        Assert.Single(Directory.GetFiles(dir.Path, "index.json.corrupt-*"));
    }

    [Fact]
    public void Manifest_ValidEntries_AreLoaded()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        dir.Write("index.json", $"[{ManifestJson.Item("a", png)}]");

        var store = new JsonManifestStore(dir.Path);
        var items = store.LoadItems();

        Assert.Single(items);
        Assert.Equal("a", items[0].Id);
    }

    [Fact]
    public void Manifest_EntriesWithMissingFiles_AreFiltered()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var ghost = dir.File("ghost.png");
        dir.Write("index.json", $"[{ManifestJson.Item("a", png)}, {ManifestJson.Item("b", ghost)}]");

        var store = new JsonManifestStore(dir.Path);

        Assert.Single(store.LoadItems());
    }

    [Fact]
    public void Manifest_MissingFile_ReturnsEmpty()
    {
        using var dir = new TempDir();
        var store = new JsonManifestStore(dir.Path);
        Assert.Empty(store.LoadItems());
    }

    [Fact]
    public void Manifest_EntryWithNullFilePath_IsFilteredWithoutAffectingOthers()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var bad = ManifestJson.Item("b", png).Replace($"\"FilePath\": \"{png.Replace("\\", "\\\\")}\"", "\"FilePath\": null");
        dir.Write("index.json", $"[{ManifestJson.Item("a", png)}, {bad}]");

        var store = new JsonManifestStore(dir.Path);
        var items = store.LoadItems();

        // 实际：IsNullOrWhiteSpace 短路，坏条目被过滤，其余条目保留（行为正确）。
        Assert.Single(items);
        Assert.Equal("a", items[0].Id);
    }

    [Fact]
    public void Manifest_EmptyObjectEntry_IsFilteredWithoutAffectingOthers()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        dir.Write("index.json", $"[{ManifestJson.Item("a", png)}, {{}}]");

        var store = new JsonManifestStore(dir.Path);
        var items = store.LoadItems();

        Assert.Single(items);
        Assert.Equal("a", items[0].Id);
    }

    // ---------- 清单写入 ----------

    [Fact]
    public void Manifest_SaveWithLockedFile_PreservesExistingHistoryAndLogsFailure()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var logger = new CollectingLogger();
        var store = new JsonManifestStore(dir.Path, logger);
        store.SaveItems(new[] { ManifestJson.Model("a", png) });

        // 目标文件被其他进程独占锁定。
        using (File.Open(dir.File("index.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ex = Record.Exception(() => store.SaveItems(new[] { ManifestJson.Model("b", png) }));

            Assert.Null(ex);
        }

        Assert.NotEmpty(logger.Warns);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
        Assert.Equal("a", Assert.Single(store.LoadItems()).Id);
    }

    [Fact]
    public void Manifest_Save_IsAtomic_ReadersNeverSeeTornJson()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var store = new JsonManifestStore(dir.Path);
        store.SaveItems(new[] { ManifestJson.Model("a", png) });

        var failures = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var reader = new Thread(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var text = File.ReadAllText(dir.File("index.json"));
                    using var _ = JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                    Interlocked.Increment(ref failures);
                }
                catch (IOException)
                {
                    // 读取期间文件被替换属于正常现象。
                }
            }
        });

        reader.Start();
        for (var i = 0; i < 400; i++)
        {
            store.SaveItems(new[] { ManifestJson.Model($"id{i}", png) });
        }

        cts.Cancel();
        reader.Join();

        Assert.Equal(0, failures);
    }

    [Fact]
    public void Manifest_StoreInstancesUseUniqueTemporaryPaths()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("a.png", [1, 2, 3]);
        var storeA = new JsonManifestStore(dir.Path);
        var storeB = new JsonManifestStore(dir.Path);
        storeA.SaveItems(new[] { ManifestJson.Model("original", png) });

        // A legacy temporary file can still be present and may be in use.
        using (File.Open(dir.File("index.json.tmp"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var exA = Record.Exception(() => storeA.SaveItems(new[] { ManifestJson.Model("fromA", png) }));
            var exB = Record.Exception(() => storeB.SaveItems(new[] { ManifestJson.Model("fromB", png) }));

            Assert.Null(exA);
            Assert.Null(exB);
        }

        Assert.Equal("fromB", Assert.Single(storeA.LoadItems()).Id);
        Assert.Contains("fromA", File.ReadAllText(dir.File("index.json.bak")));
    }

    // ---------- 设置 ----------

    [Fact]
    public void Settings_Load_CorruptJson_ReturnsDefaults()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", "{ this is not json ");
        var store = new JsonSettingsStore(dir.Path);

        var settings = store.Load();

        Assert.Equal(200, settings.DwellDelayMs);
        Assert.Equal(24, settings.MaxUnpinnedItems);
    }

    [Fact]
    public void Settings_Load_EmptyFile_ReturnsDefaults()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", string.Empty);
        var store = new JsonSettingsStore(dir.Path);

        Assert.Equal(200, store.Load().DwellDelayMs);
    }

    [Fact]
    public void Settings_Load_JsonArrayInsteadOfObject_ReturnsDefaults()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", "[1,2,3]");
        var store = new JsonSettingsStore(dir.Path);

        Assert.Equal(200, store.Load().DwellDelayMs);
    }

    [Fact]
    public void Settings_InvalidModeFallsBackToDwell()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", """{"TriggerMode": 99, "DwellDelayMs": 321}""");
        var settings = new JsonSettingsStore(dir.Path).Load().Sanitize();
        Assert.Equal(TopEdgeTriggerMode.ShortDwell, settings.TriggerMode);
        Assert.Equal(321, settings.DwellDelayMs);
    }

    [Fact]
    public void Settings_Load_MissingAndExtraFields_UseDefaults()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", """{"DwellDelayMs": 150, "UnknownField": "x"}""");
        var store = new JsonSettingsStore(dir.Path);

        var settings = store.Load();

        Assert.Equal(150, settings.DwellDelayMs);
        Assert.Equal(24, settings.MaxUnpinnedItems);
        Assert.Equal(TopEdgeTriggerMode.ShortDwell, settings.TriggerMode);
    }

    [Fact]
    public void Settings_Load_NullHotKeys_FallBackToDefaults()
    {
        using var dir = new TempDir();
        dir.Write("settings.json", """{"CaptureHotKey": null, "ToggleLineHotKey": null, "SearchHotKey": null}""");
        var store = new JsonSettingsStore(dir.Path);

        var settings = store.Load();

        Assert.Equal(HotKeyBinding.DefaultCapture, settings.EffectiveCaptureHotKey);
        Assert.Equal(HotKeyBinding.DefaultToggleLine, settings.EffectiveToggleLineHotKey);
        Assert.Equal(HotKeyBinding.DefaultSearch, settings.EffectiveSearchHotKey);
    }

    [Fact]
    public void Settings_RoundTrip_PreservesValues()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(dir.Path);
        var original = new AppSettings(
            TriggerMode: TopEdgeTriggerMode.EdgePush,
            DwellDelayMs: 321,
            MaxUnpinnedItems: 42,
            CaptureHotKey: new HotKeyBinding(HotKeyModifiers.Control | HotKeyModifiers.Shift, 0x42));

        store.Save(original);
        var loaded = store.Load();

        Assert.Equal(original.TriggerMode, loaded.TriggerMode);
        Assert.Equal(original.DwellDelayMs, loaded.DwellDelayMs);
        Assert.Equal(original.MaxUnpinnedItems, loaded.MaxUnpinnedItems);
        Assert.Equal(original.CaptureHotKey, loaded.CaptureHotKey);
    }

    [Fact]
    public void Settings_LockedFileLogsFailureAndPreservesSettings()
    {
        using var dir = new TempDir();
        var logger = new CollectingLogger();
        var store = new JsonSettingsStore(dir.Path, logger);
        store.Save(new AppSettings(DwellDelayMs: 111));
        using (File.Open(dir.File("settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(store.TrySave(new AppSettings(DwellDelayMs: 222)));
        }
        Assert.NotEmpty(logger.Warns);
        Assert.Equal(111, store.Load().DwellDelayMs);
    }

    [Fact]
    public void Settings_Save_DoesNotLeaveTempFileOnSuccess()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(dir.Path);
        store.Save(new AppSettings());

        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
        Assert.True(File.Exists(dir.File("settings.json")));
    }

    [Fact]
    public void Settings_Load_UsesBackupAfterCorruption()
    {
        using var dir = new TempDir();
        var store = new JsonSettingsStore(dir.Path);
        store.Save(new AppSettings(DwellDelayMs: 333, MaxUnpinnedItems: 50));

        // 模拟文件被外部截断 / 损坏
        File.WriteAllText(dir.File("settings.json"), "{\"DwellDelayMs\": 33");

        var loaded = store.Load();

        Assert.Equal(333, loaded.DwellDelayMs);
        Assert.Equal(50, loaded.MaxUnpinnedItems);
        Assert.True(File.Exists(dir.File("settings.json.bak")));
    }
}
