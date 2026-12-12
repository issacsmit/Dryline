using Dryline.Core.Abstractions;
using Dryline.Core.Models;

namespace Dryline.Robustness.Tests;

/// <summary>
/// Shared test doubles for robustness tests. They intentionally allow injecting failures
/// (throwing storage, slow OCR, counting calls) that the production fakes in
/// Dryline.ViewModel.Tests do not model.
/// </summary>
internal sealed class FaultyStorage : IItemStorage
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

    public List<string> SavedPaths { get; } = new();
    public List<string> RecycledPaths { get; } = new();
    public List<string> RestoredPaths { get; } = new();

    public Func<string, byte[], string>? SavePngHook { get; set; }
    public Func<IReadOnlyList<string>, bool>? RecycleHook { get; set; }
    public Func<string, byte[]?>? ReadHook { get; set; }
    public Func<string, bool>? ExistsHook { get; set; }

    public string RootDirectory => "mem://items";

    public void SeedExisting(string path, byte[] bytes) => _files[path] = bytes;

    public string SavePng(string id, byte[] pngBytes)
    {
        if (SavePngHook is not null)
        {
            return SavePngHook(id, pngBytes);
        }

        var p = $"mem://items/{id}.png";
        _files[p] = pngBytes;
        SavedPaths.Add(p);
        return p;
    }

    public void DeleteIfExists(string filePath) => _files.Remove(filePath);

    public bool MoveToRecycleBin(IReadOnlyList<string> filePaths)
    {
        if (RecycleHook is not null)
        {
            return RecycleHook(filePaths);
        }

        foreach (var path in filePaths)
        {
            if (_files.Remove(path))
            {
                RecycledPaths.Add(path);
            }
        }
        return true;
    }

    public byte[]? TryReadBytes(string filePath)
    {
        if (ReadHook is not null)
        {
            return ReadHook(filePath);
        }

        return _files.TryGetValue(filePath, out var bytes) ? bytes : null;
    }

    public void RestorePng(string filePath, byte[] pngBytes)
    {
        _files[filePath] = pngBytes;
        RestoredPaths.Add(filePath);
    }

    public bool Exists(string filePath)
    {
        if (ExistsHook is not null)
        {
            return ExistsHook(filePath);
        }

        return !string.IsNullOrWhiteSpace(filePath) && _files.ContainsKey(filePath);
    }
}

internal sealed class RecordingClipboard : IClipboardImageService
{
    public int CopyImageCalls { get; private set; }
    public int CopyTextCalls { get; private set; }
    public bool CopyResult { get; set; } = true;

    public event EventHandler<CapturedImage>? ImageCaptured;

    public void Start() { }
    public void Stop() { }

    public bool TryCopyImage(string filePath, string contentHash)
    {
        CopyImageCalls++;
        return CopyResult;
    }

    public bool TryCopyText(string text)
    {
        CopyTextCalls++;
        return CopyResult;
    }

    public void Dispose() { }

    public void Emit(CapturedImage image) => ImageCaptured?.Invoke(this, image);
}

internal sealed class StubCapture : IScreenCaptureService
{
    public CapturedImage CaptureRect(PixelRect rect) => new([1, 2, 3], rect.Width, rect.Height, "STUB");
    public CapturedImage CaptureMonitor(MonitorInfo monitor) => CaptureRect(monitor.Bounds);
}

internal sealed class StubMonitorService : IMonitorService
{
    private readonly MonitorInfo _monitor = new("D1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1, 1, true);

    public IReadOnlyList<MonitorInfo> GetMonitors() => [_monitor];
    public MonitorInfo? GetMonitorContaining(PixelPoint point) => _monitor;
    public MonitorInfo? GetPrimaryMonitor() => _monitor;
    public PixelPoint GetCursorPosition() => new(100, 100);
}

internal sealed class ControllableOcr : IOcrService
{
    private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Calls { get; private set; }
    public int ConcurrentPeak { get; private set; }
    public bool Block { get; set; }
    public bool Fail { get; set; }
    public string Text { get; set; } = "ocr";
    public Exception? Throw { get; set; }

    public IReadOnlyList<string> GetAvailableLanguages() => ["en-US"];

    public async Task<OcrResult> RecognizePngAsync(byte[] pngBytes, CancellationToken cancellationToken = default)
    {
        Calls++;
        if (Block)
        {
            await _gate.Task.ConfigureAwait(false);
        }

        if (Throw is not null)
        {
            throw Throw;
        }

        return Fail
            ? new OcrResult(false, string.Empty, "en-US", 1, "injected failure")
            : new OcrResult(true, Text, "en-US", 1);
    }

    public void Release() => _gate.TrySetResult(true);
}

internal sealed class ThrowingManifestStore : IManifestStore
{
    public bool ThrowOnLoad { get; set; }
    public bool ThrowOnSave { get; set; }
    public IReadOnlyList<DrylineItem> Saved { get; set; } = Array.Empty<DrylineItem>();
    public int SaveCalls { get; private set; }

    public IReadOnlyList<DrylineItem> LoadItems()
    {
        if (ThrowOnLoad)
        {
            throw new IOException("injected manifest load failure");
        }

        return Saved;
    }

    public void SaveItems(IReadOnlyList<DrylineItem> items)
    {
        SaveCalls++;
        if (ThrowOnSave)
        {
            throw new IOException("injected manifest save failure");
        }

        Saved = items.ToArray();
    }
}

internal sealed class ThrowingSettingsStore : ISettingsStore
{
    public AppSettings Current { get; private set; }
    public bool ThrowOnSave { get; set; }
    public int SaveCalls { get; private set; }

    public ThrowingSettingsStore(AppSettings? initial = null) => Current = initial ?? new AppSettings();

    public AppSettings Load() => Current;

    public void Save(AppSettings settings)
    {
        SaveCalls++;
        if (ThrowOnSave)
        {
            throw new IOException("injected settings save failure");
        }

        Current = settings;
    }
}

internal sealed class ThrowingStartupService : IStartupService
{
    public bool Enabled { get; set; }
    public bool ThrowOnSet { get; set; }

    public bool IsEnabled() => Enabled;

    public bool SetEnabled(bool enabled)
    {
        if (ThrowOnSet)
        {
            throw new UnauthorizedAccessException("injected registry failure");
        }

        Enabled = enabled;
        return true;
    }
}

internal sealed class CollectingLogger : IAppLogger
{
    public List<string> Infos { get; } = new();
    public List<string> Warns { get; } = new();
    public List<string> Errors { get; } = new();

    public string LogFilePath => "mem://log";

    public void Info(string category, string message) => Infos.Add($"{category}: {message}");
    public void Warn(string category, string message) => Warns.Add($"{category}: {message}");
    public void Error(string category, string message, Exception? exception = null) => Errors.Add($"{category}: {message}: {exception?.GetType().Name}");
}

internal sealed class ManualFolderWatcher : IScreenshotFolderWatcher
{
    public event EventHandler<CapturedImage>? ImageDiscovered;

    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
    public void Emit(CapturedImage image) => ImageDiscovered?.Invoke(this, image);
}

internal static class ItemFactory
{
    public static DrylineItem Item(string id, string? hash = null, bool pinned = false, string? filePath = null) =>
        new(
            id,
            filePath ?? $"mem://items/{id}.png",
            hash ?? $"H_{id}",
            640,
            480,
            DateTimeOffset.UtcNow,
            CaptureSource.Clipboard,
            pinned);

    /// <summary>构造一个 FilePath 为 null 的条目（模拟被损坏 / 手工编辑过的清单）。</summary>
    public static DrylineItem WithNullFilePath(string id) =>
        new(
            id,
            null!,
            $"H_{id}",
            640,
            480,
            DateTimeOffset.UtcNow,
            CaptureSource.Clipboard);
}
