using Dryline.Core.Models;

namespace Dryline.Core.Abstractions;

public sealed record CapturedImage(
    byte[] PngBytes,
    int PixelWidth,
    int PixelHeight,
    string ContentHash);

public sealed record OcrResult(
    bool Succeeded,
    string Text,
    string LanguageTag,
    long ElapsedMs,
    string? ErrorMessage = null);

public interface IMonitorService
{
    IReadOnlyList<MonitorInfo> GetMonitors();
    MonitorInfo? GetMonitorContaining(PixelPoint point);
    MonitorInfo? GetPrimaryMonitor();
    PixelPoint GetCursorPosition();
}

public interface IFullscreenDetector
{
    bool IsFullscreenActive(MonitorInfo? monitor = null);
}

public interface IScreenCaptureService
{
    CapturedImage CaptureRect(PixelRect rect);
    CapturedImage CaptureMonitor(MonitorInfo monitor);
}

public interface IOcrService
{
    IReadOnlyList<string> GetAvailableLanguages();
    Task<OcrResult> RecognizePngAsync(byte[] pngBytes, CancellationToken cancellationToken = default);
}

public interface IClipboardImageService : IDisposable
{
    event EventHandler<CapturedImage>? ImageCaptured;
    void Start();
    void Stop();
    bool TryCopyImage(string filePath, string contentHash);
    bool TryCopyPngBytes(byte[] pngBytes) => false;
    bool TryCopyText(string text);
}

public interface IStartupService
{
    bool IsEnabled();
    bool SetEnabled(bool enabled);
}

public interface IItemStorage
{
    string RootDirectory { get; }
    string SavePng(string id, byte[] pngBytes);
    void DeleteIfExists(string filePath);
    bool MoveToRecycleBin(IReadOnlyList<string> filePaths);
    bool MoveToRecycleBin(IReadOnlyList<string> filePaths, bool requireStaging) => MoveToRecycleBin(filePaths);
    byte[]? TryReadBytes(string filePath);
    void RestorePng(string filePath, byte[] pngBytes);
    bool Exists(string filePath);
    int ClearManagedFiles() => 0;

    IUndoFileSnapshot? CreateUndoSnapshot(string filePath)
    {
        var bytes = TryReadBytes(filePath);
        return bytes is { Length: > 0 } ? new MemoryUndoSnapshot(this, filePath, bytes) : null;
    }

    private sealed class MemoryUndoSnapshot(IItemStorage storage, string path, byte[] bytes) : IUndoFileSnapshot
    {
        public bool TryRestore()
        {
            storage.RestorePng(path, bytes);
            return storage.Exists(path);
        }

        public void Dispose() { }
    }
}

public interface IUndoFileSnapshot : IDisposable
{
    bool TryRestore();
}

public interface ISettingsStore
{
    bool HasReliableCapacity => true;
    AppSettings Load();
    void Save(AppSettings settings);
    bool TrySave(AppSettings settings)
    {
        Save(settings);
        return true;
    }
}

public interface IManifestStore
{
    bool CanTrimOnLoad => true;
    IReadOnlyList<DrylineItem> LoadItems();
    void SaveItems(IReadOnlyList<DrylineItem> items);
    bool TrySaveItems(IReadOnlyList<DrylineItem> items)
    {
        SaveItems(items);
        return true;
    }
    bool TryClearAll() => TrySaveItems([]);
}

public interface IWindowSnapProvider
{
    IReadOnlyList<WindowSnapTarget> GetVisibleWindows();
}

public interface IScreenshotFolderWatcher : IDisposable
{
    event EventHandler<CapturedImage>? ImageDiscovered;
    void Start();
    void Stop();
}

public interface IAppLogger
{
    string LogFilePath { get; }
    void Info(string category, string message);
    void Warn(string category, string message);
    void Error(string category, string message, Exception? exception = null);
}
