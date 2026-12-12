using System.IO;
using Dryline.Platform.Storage;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class LocalItemStorageTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("dryline-storage-");
    private string Items => Path.Combine(_data.FullName, "items");

    [Fact]
    public void ExportedCopySurvivesRecyclingAndCannotOverwriteManagedImages()
    {
        using var storage = new LocalItemStorage(Items, null, _ => { });
        var image = storage.SavePng("image", [1, 2, 3]);
        var other = storage.SavePng("other", [9]);
        var copy = Path.Combine(_data.FullName, "copy.png");
        File.WriteAllBytes(copy, [0]);
        Assert.Throws<ArgumentException>(() => storage.ExportPng(image, other));
        Assert.Throws<ArgumentException>(() => storage.ExportPng(image, copy + ".txt"));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(other));
        using (File.Open(image, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => storage.ExportPng(image, copy));
        Assert.Equal(new byte[] { 0 }, File.ReadAllBytes(copy));
        storage.ExportPng(image, copy);
        Assert.True(storage.MoveToRecycleBin([image]));
        Assert.False(File.Exists(image));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(copy));
        Assert.Empty(Directory.EnumerateFiles(_data.FullName, "*.tmp"));
    }

    [Fact]
    public void SameIdAcrossInstances_PreservesEveryCompletedWrite()
    {
        using var first = new LocalItemStorage(Items);
        using var second = new LocalItemStorage(Items);
        var paths = new string[200];
        Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, index =>
        {
            var storage = index % 2 == 0 ? first : second;
            paths[index] = storage.SavePng("same", BitConverter.GetBytes(index));
        });

        Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        for (var index = 0; index < paths.Length; index++)
        {
            Assert.Equal(BitConverter.GetBytes(index), File.ReadAllBytes(paths[index]));
        }
        Assert.Empty(Directory.EnumerateFiles(Items, "*.tmp"));
    }

    [Fact]
    public void InvalidInput_IsRejectedBeforeAnyWrite()
    {
        using var storage = new LocalItemStorage(Items);
        foreach (var value in new[] { @"sub\other", "../escape", "bad:name", new string('x', 400) })
        {
            Assert.Throws<ArgumentException>("id", () => storage.SavePng(value, [1]));
        }
        Assert.Throws<ArgumentException>("pngBytes", () => storage.SavePng("empty", []));
        Assert.Throws<ArgumentNullException>("pngBytes", () => storage.SavePng("null", null!));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Items));
    }

    [Fact]
    public void StorageDoesNotReadRestoreOrRemoveImagesOutsideItsDirectory()
    {
        var calls = 0;
        using var storage = new LocalItemStorage(Items, null, _ => calls++);
        var external = Path.Combine(_data.FullName, "external.png");
        File.WriteAllBytes(external, [1, 2, 3]);
        var traversal = Path.Combine(Items, "..", "external.png");

        storage.RestorePng(traversal, [9]);
        Assert.Null(storage.CreateUndoSnapshot(traversal));
        Assert.Null(storage.TryReadBytes(external));
        Assert.False(storage.MoveToRecycleBin([traversal]));
        storage.DeleteIfExists(external);

        Assert.Equal(0, calls);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(external));
    }

    [Fact]
    public void BlockedStaging_DoesNotSubmitOriginalPathsToTheShell()
    {
        var calls = 0;
        using var storage = new LocalItemStorage(Items, null, _ => calls++);
        var item = storage.SavePng("original", [1]);
        File.WriteAllText(Path.Combine(Items, ".recycling"), "blocked");

        Assert.False(storage.MoveToRecycleBin([item]));
        Assert.False(storage.MoveToRecycleBin([item], requireStaging: true));
        Assert.True(File.Exists(item));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void FailedRecycling_IsRetriedOnlyForStagedScreenshotsAndDoesNotDeleteAnUndo()
    {
        var staged = Path.Combine(Items, ".recycling");
        string original;
        var attempts = 0;
        using (var storage = new LocalItemStorage(Items, null, paths =>
               {
                   attempts++;
                   throw new IOException("recycle unavailable");
               }))
        {
            original = storage.SavePng("retry", [1, 2]);
            using var undo = storage.CreateUndoSnapshot(original);
            Assert.NotNull(undo);
            Assert.True(storage.MoveToRecycleBin([original], requireStaging: true));
            Assert.False(File.Exists(original));
            Assert.True(undo.TryRestore());
        }

        Assert.Equal(1, attempts);
        var pending = Assert.Single(Directory.GetFiles(staged));
        var unrelated = Path.Combine(staged, "unrelated.png");
        File.WriteAllBytes(unrelated, [25]);
        string[]? retried = null;
        ApartmentState? apartment = null;
        using (var storage = new LocalItemStorage(Items, null, paths =>
               {
                   apartment = Thread.CurrentThread.GetApartmentState();
                   retried = paths.ToArray();
                   foreach (var path in paths)
                   {
                       File.Delete(path);
                   }
               }))
        {
            // Disposal drains the retry started by the constructor.
        }

        Assert.Equal(ApartmentState.STA, apartment);
        Assert.Equal(new[] { pending }, retried);
        Assert.Equal(new[] { unrelated }, Directory.GetFiles(staged));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(original));
    }

    [Fact]
    public void RecycleWorkerExitsWhenIdleAndRestartsOnlyOnDemand()
    {
        using var signal = new AutoResetEvent(false);
        Thread? worker = null;
        using var storage = new LocalItemStorage(Items, null, paths =>
        {
            worker = Thread.CurrentThread;
            File.Delete(paths.Single());
            signal.Set();
        });
        Assert.Null(worker);
        for (var i = 0; i < 3; i++)
        {
            var path = storage.SavePng($"image{i}", [1]);
            Assert.True(storage.MoveToRecycleBin([path]));
            Assert.True(signal.WaitOne(TimeSpan.FromSeconds(5)));
            Assert.NotNull(worker);
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            Assert.False(worker.IsAlive);
        }
    }

    [Fact]
    public void RestoreFailureKeepsPreviousBytesAndCleansUpItsOwnTemporaryFile()
    {
        using var storage = new LocalItemStorage(Items);
        var image = storage.SavePng("locked", [5]);
        using (File.Open(image, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            storage.RestorePng(image, [6]);
        }
        Assert.Equal(new byte[] { 5 }, File.ReadAllBytes(image));
        Assert.Empty(Directory.EnumerateFiles(Items, "*.tmp"));
    }

    [Fact]
    public void ClearManagedFiles_And_TryDeleteAppDataRoot_CleanOnlyManagedDirectory()
    {
        var external = Path.Combine(_data.FullName, "keep.png");
        File.WriteAllBytes(external, [42]);
        var appRoot = Path.Combine(_data.FullName, "app");
        var itemsDir = Path.Combine(appRoot, "items");
        using (var storage = new LocalItemStorage(itemsDir, null, _ => { }))
        {
            storage.SavePng("one", [1, 2]);
            storage.SavePng("two", [3, 4]);
            File.WriteAllBytes(Path.Combine(itemsDir, "orphan.tmp"), [9]);

            Assert.Equal(0, storage.ClearManagedFiles());
            Assert.Empty(Directory.GetFiles(itemsDir));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(external));
        }

        File.WriteAllText(Path.Combine(appRoot, "settings.json"), "{}");
        Directory.CreateDirectory(Path.Combine(appRoot, "logs"));
        File.WriteAllText(Path.Combine(appRoot, "logs", "dryline.log"), "ok");

        Assert.True(LocalItemStorage.TryDeleteAppDataRoot(appRoot));
        Assert.False(Directory.Exists(appRoot));
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(external));
    }

    public void Dispose() => _data.Delete(recursive: true);
}
