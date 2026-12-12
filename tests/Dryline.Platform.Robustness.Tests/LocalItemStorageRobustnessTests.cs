using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dryline.Platform.Storage;
using Xunit;
using Xunit.Abstractions;

namespace Dryline.Platform.Robustness.Tests;

/// <summary>
/// LocalItemStorage 的健壮性测试：非法 id、空/空字节输入、并发写入、恢复失败、资源生命周期。
/// </summary>
public sealed class LocalItemStorageRobustnessTests
{
    private readonly ITestOutputHelper _output;

    public LocalItemStorageRobustnessTests(ITestOutputHelper output) => _output = output;

    private static LocalItemStorage Create(TempDir dir, CollectingLogger? logger = null) =>
        new(dir.Path, logger);

    // ---------- 正常路径 ----------

    [Fact]
    public void SavePng_WritesFileUnderRootDirectory()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        var path = storage.SavePng("abc123", [1, 2, 3, 4]);

        Assert.True(File.Exists(path));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
        Assert.StartsWith(dir.Path, path, StringComparison.OrdinalIgnoreCase);
        Assert.True(storage.Exists(path));
    }

    [Fact]
    public void SavePng_BlankId_FallsBackToGeneratedId()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        var path = storage.SavePng("   ", [9]);

        Assert.True(File.Exists(path));
        Assert.Contains("Dryline_", Path.GetFileName(path), StringComparison.Ordinal);
    }

    [Fact]
    public void SavePng_DoesNotLeaveTempFileOnSuccess()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        var path = storage.SavePng("ok", [1]);

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.EnumerateFiles(dir.Path, "*.tmp"));
    }

    // ---------- 非法输入 ----------

    [Fact]
    public void SavePng_NullBytes_IdentifiesTheInvalidParameter()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        Assert.Throws<ArgumentNullException>("pngBytes", () => storage.SavePng("id", null!));
        Assert.Empty(Directory.EnumerateFiles(dir.Path));
    }

    [Fact]
    public void SavePng_EmptyBytes_RejectsZeroByteFile()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        Assert.Throws<ArgumentException>("pngBytes", () => storage.SavePng("empty", []));
        Assert.Empty(Directory.EnumerateFiles(dir.Path));
    }

    [Theory]
    [InlineData(@"sub\evil")]
    [InlineData("bad:name*here")]
    public void SavePng_InvalidId_IsRejectedBeforeWriting(string id)
    {
        using var dir = new TempDir();
        using var storage = Create(dir);
        Assert.Throws<ArgumentException>("id", () => storage.SavePng(id, [1]));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }

    [Fact]
    public void SavePng_OverlongId_IsRejectedBeforeWriting()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);
        Assert.Throws<ArgumentException>("id", () => storage.SavePng(new string('x', 400), [1]));
        Assert.Empty(Directory.EnumerateFiles(dir.Path));
    }

    [Fact]
    public void SavePng_ConcurrentSameId_KeepsAllImagesIntact()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);
        var paths = new string[200];
        Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            paths[i] = storage.SavePng("same-id", [(byte)i, 2, 3, 4]);
        });

        _output.WriteLine($"并发同 id 保存完成 {paths.Distinct().Count()} 次");
        Assert.Equal(200, paths.Distinct().Count());
        for (var i = 0; i < paths.Length; i++)
        {
            Assert.Equal(new byte[] { (byte)i, 2, 3, 4 }, File.ReadAllBytes(paths[i]));
        }
        Assert.Empty(Directory.EnumerateFiles(dir.Path, "*.tmp"));
    }

    // ---------- 恢复 ----------

    [Fact]
    public void RestorePng_RewritesFileContent()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);
        var target = dir.File("restored.png");

        storage.RestorePng(target, [7, 8, 9]);

        Assert.True(File.Exists(target));
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(target));
    }

    [Fact]
    public void RestorePng_DoesNotCompeteForLegacyTemporaryPath()
    {
        using var dir = new TempDir();
        var logger = new CollectingLogger();
        using var storage = Create(dir, logger);
        var target = dir.File("restored.png");

        using (File.Open(target + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            storage.RestorePng(target, [1, 2, 3]);
        }

        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));
        Assert.True(File.Exists(target + ".tmp"));
        Assert.Empty(logger.Warns);
    }

    [Fact]
    public void RestorePng_EmptyBytes_WarnsWithoutCreatingFile()
    {
        using var dir = new TempDir();
        var logger = new CollectingLogger();
        using var storage = Create(dir, logger);
        var target = dir.File("restored.png");

        storage.RestorePng(target, []);

        Assert.False(File.Exists(target));
        Assert.NotEmpty(logger.Warns);
    }

    [Fact]
    public void RestorePng_BlankPath_WarnsWithoutCreatingFile()
    {
        using var dir = new TempDir();
        var logger = new CollectingLogger();
        using var storage = Create(dir, logger);
        storage.RestorePng("   ", [1, 2, 3]);

        Assert.NotEmpty(logger.Warns);
        Assert.Empty(Directory.EnumerateFiles(dir.Path));
    }

    [Fact]
    public void TryReadBytes_MissingFile_ReturnsNull()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        Assert.Null(storage.TryReadBytes(dir.File("nope.png")));
        Assert.Null(storage.TryReadBytes("   "));
    }

    [Fact]
    public void TryReadBytes_LockedFile_ReturnsNullWithoutThrowing()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);
        var path = dir.WriteBytes("locked.png", [1, 2, 3]);

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(storage.TryReadBytes(path));
        }
    }

    [Fact]
    public void DeleteIfExists_LockedFile_SilentlyIgnores()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);
        var path = dir.WriteBytes("locked.png", [1, 2, 3]);

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ex = Record.Exception(() => storage.DeleteIfExists(path));
            Assert.Null(ex);
        }

        Assert.True(File.Exists(path));
    }

    // ---------- 资源生命周期 ----------

    [Fact]
    public void LocalItemStorage_IdleInstancesHaveNoRecycleWorker()
    {
        using var dir = new TempDir();
        var worker = typeof(LocalItemStorage)
            .GetField("_recycleWorker", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(worker);
        for (var i = 0; i < 5; i++)
        {
            using var storage = Create(dir);
            Assert.Null(worker.GetValue(storage));
        }
    }

    [Fact]
    public void LocalItemStorage_DisposalClosesTheRecycleQueue()
    {
        using var dir = new TempDir();
        var storage = Create(dir);
        storage.Dispose();
        storage.Dispose();
        Assert.Throws<ObjectDisposedException>(() => storage.MoveToRecycleBin([]));
    }

    [Fact]
    public void RecyclingStagingDirectory_LeavesUnrecognizedFilesAlone()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File(".recycling"));
        var unrelated = dir.WriteBytes(Path.Combine(".recycling", "other.png"), [1, 2]);
        using (var storage = Create(dir))
        {
            Assert.True(File.Exists(unrelated));
        }
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(unrelated));
    }

    // ---------- 回收（不实际触发 Shell，避免污染用户回收站） ----------

    [Fact]
    public void MoveToRecycleBin_WithNoExistingFiles_ReturnsTrueWithoutSideEffects()
    {
        using var dir = new TempDir();
        using var storage = Create(dir);

        Assert.True(storage.MoveToRecycleBin(Array.Empty<string>()));
        Assert.True(storage.MoveToRecycleBin(new[] { dir.File("missing.png"), "   " }));
        Assert.False(Directory.Exists(Path.Combine(dir.Path, ".recycling")));
    }
}
