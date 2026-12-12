using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;
using Dryline.Platform.Capture;
using Dryline.Platform.Logging;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class ScreenshotFolderTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("dryline-watcher-");
    private readonly WindowsScreenshotFolderWatcher _watcher;
    private readonly ConcurrentQueue<CapturedImage> _images = new();
    private readonly FileAppLogger _logger;

    public ScreenshotFolderTests()
    {
        _logger = new FileAppLogger(Path.Combine(_data.FullName, "logs"));
        _watcher = new WindowsScreenshotFolderWatcher(_logger, _data.FullName);
        _watcher.ImageDiscovered += (_, image) => _images.Enqueue(image);
    }

    internal static CapturedImage Image(byte color, int width = 64, int height = 48)
    {
        var pixels = new byte[width * height];
        Array.Fill(pixels, color);
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
        return GdiScreenCaptureService.EncodeBitmapSource(source);
    }

    [Fact]
    public async Task SwitchingDirectoriesDropsPendingImagesAndDoesNotReadOldFiles()
    {
        var other = _data.CreateSubdirectory("other").FullName;
        var items = _data.CreateSubdirectory("items").FullName;
        Assert.False(WindowsScreenshotFolderWatcher.IsAllowedFolder(items, items));
        Assert.False(WindowsScreenshotFolderWatcher.IsAllowedFolder(Directory.CreateDirectory(Path.Combine(items, ".undo")).FullName, items));
        Assert.True(WindowsScreenshotFolderWatcher.IsAllowedFolder(other, items));
        var old = Path.Combine(other, "old.png");
        File.WriteAllBytes(old, Image(1).PngBytes);
        _watcher.Start();
        File.WriteAllBytes(Path.Combine(_data.FullName, "pending.png"), Image(2).PngBytes);
        _watcher.WatchOnly(other);
        File.WriteAllBytes(old, Image(3).PngBytes);
        File.WriteAllBytes(Path.Combine(_data.FullName, "detached.png"), Image(4).PngBytes);
        File.WriteAllBytes(Path.Combine(other, "new.png"), Image(5).PngBytes);
        await WaitUntilAsync(() => !_images.IsEmpty);
        await Task.Delay(200);
        Assert.Equal(Image(5).ContentHash, Assert.Single(_images).ContentHash);
        _watcher.WatchOnly(null);
        Assert.False(_watcher.IsWatching);
    }

    [Fact]
    public async Task TruncatedPngWaitsForCompletionAndChangedOverwritesAreNotLost()
    {
        var path = Path.Combine(_data.FullName, "in-progress.PNG");
        var first = Image(17);
        var second = Image(83);
        _watcher.Start();
        _watcher.Start();
        File.WriteAllBytes(path, first.PngBytes[..^12]);
        await Task.Delay(350);
        Assert.Empty(_images);
        File.WriteAllBytes(path, first.PngBytes);
        await WaitUntilAsync(() => _images.Count > 0);
        Assert.Equal(first.ContentHash, Assert.Single(_images).ContentHash);
        File.WriteAllBytes(path, second.PngBytes);
        await WaitUntilAsync(() => _images.Count >= 2);
        Assert.Equal(new[] { first.ContentHash, second.ContentHash }, _images.Select(x => x.ContentHash));
    }

    [Fact]
    public async Task LockedRenameThenUnblockReadsOnceAndConvertsJpegToPng()
    {
        var file = Path.Combine(_data.FullName, "pending.tmp");
        var jpeg = new JpegBitmapEncoder();
        jpeg.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Gray8, null, new byte[] { 21, 22 }, 2)));
        using (var output = File.Create(file)) jpeg.Save(output);
        _watcher.Start();
        var final = Path.Combine(_data.FullName, "renamed.png");
        File.Move(file, final);
        using (File.Open(final, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Task.Delay(350);
            Assert.Empty(_images);
        }
        await WaitUntilAsync(() => !_images.IsEmpty);
        Assert.True(Assert.Single(_images).PngBytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }));
    }

    [Fact]
    public async Task StoppingCancelsPendingWorkAndRestartAcceptsOnlyNewEvents()
    {
        _watcher.Start();
        File.WriteAllBytes(Path.Combine(_data.FullName, "cancelled.png"), Image(7).PngBytes);
        _watcher.Stop();
        File.WriteAllBytes(Path.Combine(_data.FullName, "stopped.png"), Image(8).PngBytes);
        _watcher.Start();
        File.WriteAllBytes(Path.Combine(_data.FullName, "other.txt"), Image(9).PngBytes);
        var accepted = Image(10);
        File.WriteAllBytes(Path.Combine(_data.FullName, "accepted.png"), accepted.PngBytes);
        await WaitUntilAsync(() => !_images.IsEmpty);
        Assert.Equal(accepted.ContentHash, Assert.Single(_images).ContentHash);
    }

    [Fact]
    public async Task SimulatedWatcherFailureRecoversMissedFilesWithoutReplayingOlderOnes()
    {
        var old = Path.Combine(_data.FullName, "old.png");
        File.WriteAllBytes(old, Image(1).PngBytes);
        File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        _watcher.Start();
        File.WriteAllBytes(Path.Combine(_data.FullName, "already-delivered.png"), Image(2).PngBytes);
        await WaitUntilAsync(() => _images.Count == 1);
        _watcher.RestartAfterError(_data.FullName);
        File.WriteAllBytes(Path.Combine(_data.FullName, "missed.png"), Image(3).PngBytes);
        await WaitUntilAsync(() => _images.Any(x => x.ContentHash == Image(3).ContentHash));
        File.WriteAllBytes(Path.Combine(_data.FullName, "later.png"), Image(4).PngBytes);
        await WaitUntilAsync(() => _images.Any(x => x.ContentHash == Image(4).ContentHash));
        Assert.Equal(new[] { Image(2).ContentHash, Image(3).ContentHash, Image(4).ContentHash },
            _images.Select(x => x.ContentHash));
    }

    [Fact]
    public async Task CorruptImageIsSkippedAndWatcherStillAcceptsNewContentsAtTheSamePath()
    {
        _watcher.Start();
        var path = Path.Combine(_data.FullName, "corrupt.png");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
        await WaitUntilAsync(() => File.ReadAllText(_logger.LogFilePath).Contains("corrupt.png", StringComparison.Ordinal));
        Assert.Empty(_images);
        var replacement = Image(25);
        File.WriteAllBytes(path, replacement.PngBytes);
        await WaitUntilAsync(() => !_images.IsEmpty);
        Assert.Equal(replacement.ContentHash, Assert.Single(_images).ContentHash);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (condition()) return;
            await Task.Delay(30);
        }
        Assert.True(condition(), "The expected file event did not arrive.");
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _data.Delete(recursive: true);
    }
}
