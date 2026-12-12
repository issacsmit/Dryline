using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Models;
using Dryline.Platform.Storage;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class PersistenceRecoveryTests
{
    [Fact]
    public void RemovingACardDropsItsOcrFromBothCopiesOfTheIndex()
    {
        using var data = new TestDirectory();
        var store = new JsonManifestStore(data.Path);
        var removed = data.Image("removed.png", 1) with { Id = "one", OcrText = "confidential", OcrCompleted = true };
        var kept = data.Image("kept.png", 2) with { Id = "two", OcrText = "visible", OcrCompleted = true };
        Assert.True(store.TrySaveItems([removed, kept]));
        Assert.True(store.TrySaveItems([kept]));
        foreach (var name in new[] { "index.json", "index.json.bak" })
        {
            var contents = File.ReadAllText(data.PathFor(name));
            Assert.DoesNotContain("confidential", contents);
            Assert.Contains("visible", contents);
        }
    }

    [Fact]
    public void TryClearAll_RemovesIndexBackupAndCorruptFilesSoOldOcrNeverReturns()
    {
        using var data = new TestDirectory();
        var store = new JsonManifestStore(data.Path);
        var item = data.Image("Dryline_20261212_100000_secret.png", 1) with { Id = "secret", OcrText = "private-token", OcrCompleted = true };
        Assert.True(store.TrySaveItems([item]));
        File.WriteAllText(data.PathFor("index.json.corrupt-123"), """[{"OcrText":"private-token"}]""");

        Assert.True(store.TryClearAll());
        Assert.Empty(Directory.GetFiles(data.Path, "index.json.corrupt-*"));
        Assert.DoesNotContain("private-token", File.ReadAllText(data.PathFor("index.json")));
        Assert.DoesNotContain("private-token", File.ReadAllText(data.PathFor("index.json.bak")));

        // Even if the cleared index is later corrupted, the cleared backup cannot resurrect old OCR text.
        File.Delete(item.FilePath);
        File.WriteAllText(data.PathFor("index.json"), "[{");
        Assert.Empty(new JsonManifestStore(data.Path).LoadItems());
    }

    [Fact]
    public void ExternalSourcesRequireARealChoiceAndNeverResumeFromAnOlderBackup()
    {
        using var data = new TestDirectory();
        var store = new JsonSettingsStore(data.Path);
        var path = data.PathFor("settings.json");
        Assert.False(store.Load().SourcesConfigured);
        File.WriteAllText(path, """{"WatchScreenshotsFolder":true,"SettingsVersion":2}""");
        Assert.False(store.Load().Sanitize().WatchScreenshotsFolder);
        var choice = new AppSettings(SourcesConfigured: true, WatchClipboard: true,
            WatchScreenshotsFolder: true, ScreenshotsFolder: data.Path).Sanitize();
        Assert.True(store.TrySave(choice));
        Assert.Equal(choice, new JsonSettingsStore(data.Path).Load());
        Assert.True(store.TrySave(choice with { IntakePaused = true }));
        Assert.True(store.Load().IntakePaused);
        File.WriteAllText(path, "{");
        var recovered = new JsonSettingsStore(data.Path).Load().Sanitize();
        Assert.False(recovered.WatchClipboard);
        Assert.False(recovered.WatchScreenshotsFolder);
        Assert.False(recovered.SourcesConfigured);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[{\"Id\":")]
    public void MissingOrDamagedIndex_RecoversBackupMetadataAndUnindexedPng(string? damagedIndex)
    {
        using var data = new TestDirectory();
        var pinned = data.Image("Dryline_20261211_093000_pinned.png", value: 10) with
        {
            Id = "pinned", IsPinned = true, OcrText = "searchable", OcrCompleted = true
        };
        var later = data.Image("Dryline_20261211_095000_later.png", value: 20);
        var index = data.PathFor("index.json");
        File.WriteAllText(index + ".bak", JsonSerializer.Serialize(new[] { pinned }));
        if (damagedIndex is not null)
        {
            File.WriteAllText(index, damagedIndex);
        }
        File.WriteAllText(data.PathFor("items/Dryline_20261211_094000_broken.png"), "not a PNG");
        data.Image("unrelated.png", value: 30);

        var loaded = new JsonManifestStore(data.Path).LoadItems();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(pinned, loaded[0]);
        Assert.Equal("later", loaded[1].Id);
        Assert.Equal(later.ContentHash, loaded[1].ContentHash);
        Assert.False(loaded[1].OcrCompleted);
        Assert.Equal(2, loaded[1].PixelWidth);
        Assert.Equal(loaded, new JsonManifestStore(data.Path).LoadItems());
        Assert.Equal(later.ContentHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(later.FilePath))));

        var archived = Directory.GetFiles(data.Path, "index.json.corrupt-*");
        if (damagedIndex is not null)
        {
            Assert.Equal(damagedIndex, File.ReadAllText(Assert.Single(archived)));
        }
        else
        {
            Assert.Empty(archived);
        }
    }

    [Fact]
    public void IndexWithNullEntry_KeepsValidMetadataAndHealsOnDisk()
    {
        using var data = new TestDirectory();
        var item = data.Image("Dryline_20261211_100000_valid.png", value: 50) with
        {
            Id = "valid", OcrText = "survived", OcrCompleted = true
        };
        File.WriteAllText(data.PathFor("index.json"), $"[{JsonSerializer.Serialize(item)},null]");

        Assert.Equal(item, Assert.Single(new JsonManifestStore(data.Path).LoadItems()));
        Assert.Single(JsonSerializer.Deserialize<DrylineItem[]>(File.ReadAllText(data.PathFor("index.json")))!);
    }

    [Fact]
    public void LockedIndex_CannotBeOverwrittenUntilAReadSucceeds()
    {
        using var data = new TestDirectory();
        var original = data.Image("Dryline_20261211_093000_locked.png", value: 10) with { IsPinned = true };
        var path = data.PathFor("index.json");
        var contents = JsonSerializer.Serialize(new[] { original });
        File.WriteAllText(path, contents);
        var store = new JsonManifestStore(data.Path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(store.LoadItems());
            Assert.False(store.CanTrimOnLoad);
        }

        Assert.False(store.TrySaveItems([]));
        Assert.Equal(contents, File.ReadAllText(path));
        Assert.Equal(original, Assert.Single(store.LoadItems()));
        Assert.True(store.CanTrimOnLoad);
        Assert.True(store.TrySaveItems([original with { IsPinned = false }]));
        Assert.False(Assert.Single(store.LoadItems()).IsPinned);
    }

    [Fact]
    public void IndexRecoverySupportsTheSameIdentifiersAsImageStorage()
    {
        using var data = new TestDirectory();
        var source = data.Image("sample.png", value: 20);
        using var storage = new LocalItemStorage(data.PathFor("items"));
        var path = storage.SavePng("under_score-id", File.ReadAllBytes(source.FilePath));
        var recovered = Assert.Single(new JsonManifestStore(data.Path).LoadItems());
        Assert.Equal("under_score-id", recovered.Id);
        Assert.Equal(path, recovered.FilePath);
        Assert.Equal(source.ContentHash, recovered.ContentHash);
    }

    [Fact]
    public void HealthyEmptyIndex_DoesNotResurfaceOldFiles()
    {
        using var data = new TestDirectory();
        data.Image("Dryline_20261211_100000_removed.png", value: 50);
        var store = new JsonManifestStore(data.Path);
        store.SaveItems([]);

        Assert.Empty(store.LoadItems());
    }

    [Fact]
    public void Settings_PreserveValidFieldsAndUseTheBackupForADamagedField()
    {
        using var data = new TestDirectory();
        var settings = new JsonSettingsStore(data.Path);
        settings.Save(new AppSettings(DwellDelayMs: 300, EdgePushThresholdUnits: 40));
        settings.Save(new AppSettings(DwellDelayMs: 321, EdgePushThresholdUnits: 42));
        var path = data.PathFor("settings.json");
        const string damaged = """{"DwellDelayMs":321,"EdgePushThresholdUnits":"bad","MaxUnpinnedItems":42}""";
        File.WriteAllText(path, damaged);

        var loaded = settings.Load();
        Assert.Equal(321, loaded.DwellDelayMs);
        Assert.Equal(40, loaded.EdgePushThresholdUnits);
        Assert.Equal(42, loaded.MaxUnpinnedItems);

        settings.Save(loaded);
        Assert.Equal(loaded, new JsonSettingsStore(data.Path).Load());
        Assert.Equal(damaged, File.ReadAllText(Assert.Single(Directory.GetFiles(data.Path, "settings.json.corrupt-*"))));
    }

    [Fact]
    public void TruncatedSettings_LoadBackupEvenAfterOnlyOneSaveAndKeepTheDamagedFile()
    {
        using var data = new TestDirectory();
        var settings = new JsonSettingsStore(data.Path);
        var lastGood = new AppSettings(DwellDelayMs: 333, MaxUnpinnedItems: 50, LaunchAtStartup: true);
        settings.Save(lastGood);
        const string damaged = "{\"DwellDelayMs\":33";
        File.WriteAllText(data.PathFor("settings.json"), damaged);

        var loaded = settings.Load();
        Assert.Equal(lastGood, loaded);
        settings.Save(loaded);

        Assert.Equal(lastGood, settings.Load());
        Assert.Equal(damaged, File.ReadAllText(Assert.Single(Directory.GetFiles(data.Path, "settings.json.corrupt-*"))));
    }

    [Fact]
    public void Settings_LockDuringLoadDoesNotCauseAnOverwriteAfterUnlock()
    {
        using var data = new TestDirectory();
        var path = data.PathFor("settings.json");
        const string original = """{"DwellDelayMs":333,"MaxUnpinnedItems":42}""";
        File.WriteAllText(path, original);
        var settings = new JsonSettingsStore(data.Path);
        AppSettings loaded;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            loaded = settings.Load();
        }
        settings.Save(loaded.Sanitize());
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void SavingNewerSettings_KeepsVersionAndUnrecognizedFields()
    {
        using var data = new TestDirectory();
        var path = data.PathFor("settings.json");
        File.WriteAllText(path, """
            {"SettingsVersion":99,"FutureFeature":true,"CaptureHotKey":{"Modifiers":1,"VirtualKey":65,"Future":42}}
            """);
        var settings = new JsonSettingsStore(data.Path);
        settings.Save(settings.Load().Sanitize() with { DwellDelayMs = 301 });

        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(99, saved.RootElement.GetProperty("SettingsVersion").GetInt32());
        Assert.True(saved.RootElement.GetProperty("FutureFeature").GetBoolean());
        Assert.Equal(42, saved.RootElement.GetProperty("CaptureHotKey").GetProperty("Future").GetInt32());
        Assert.Equal(301, settings.Load().DwellDelayMs);
    }

    [Fact]
    public void DiskUndoSnapshot_CanRetryAWriteAndIsRemovedAfterUse()
    {
        using var data = new TestDirectory();
        using var storage = new LocalItemStorage(data.Path);
        var path = storage.SavePng("sample", [1, 2, 3]);
        var snapshot = storage.CreateUndoSnapshot(path);
        Assert.NotNull(snapshot);
        using (snapshot)
        {
            File.Delete(path);
            Directory.CreateDirectory(path);
            Assert.False(snapshot.TryRestore());
            Directory.Delete(path);
            Assert.True(snapshot.TryRestore());
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        }
        Assert.Empty(Directory.GetFiles(data.PathFor(".undo")));
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("dryline-persistence-");

        public string Path => _directory.FullName;
        public string PathFor(string name) => System.IO.Path.Combine(Path, name);

        public DrylineItem Image(string name, byte value)
        {
            var path = PathFor($"items/{name}");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var encoder = new PngBitmapEncoder();
            var pixels = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Gray8, null, new[] { value, value }, 2);
            encoder.Frames.Add(BitmapFrame.Create(pixels));
            using (var stream = File.Create(path))
            {
                encoder.Save(stream);
            }
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            return new DrylineItem(name, path, hash, 2, 1, DateTimeOffset.UtcNow, CaptureSource.Clipboard);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
