using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;

namespace Dryline.Platform.Capture;

public sealed class WindowsScreenshotFolderWatcher : IScreenshotFolderWatcher
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp"
    };

    private readonly IAppLogger _logger;
    private string? _directory;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly Dictionary<string, CancellationTokenSource> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _delivered = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private readonly SemaphoreSlim _decoders = new(2);
    private CancellationTokenSource? _session;
    private DateTime _startedUtc;
    private bool _disposed;

    public WindowsScreenshotFolderWatcher(IAppLogger logger, string? directory = null)
    {
        _logger = logger;
        _directory = directory;
    }

    public event EventHandler<CapturedImage>? ImageDiscovered;

    public bool IsWatching { get { lock (_sync) return _watchers.Count > 0; } }

    public void WatchOnly(string? directory)
    {
        lock (_sync)
        {
            if (!string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase))
            {
                Stop();
                _directory = directory;
            }
            if (directory is not null) Start();
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is not null || string.IsNullOrWhiteSpace(_directory))
            {
                return;
            }
            _session = new CancellationTokenSource();
            _startedUtc = DateTime.UtcNow;
            TryWatch(_directory);
            if (_watchers.Count == 0)
            {
                _session.Dispose();
                _session = null;
            }
        }
    }

    private bool TryWatch(string dir)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            watcher.Created += OnFileChanged;
            watcher.Changed += OnFileChanged;
            watcher.Renamed += OnFileChanged;
            watcher.Deleted += OnFileChanged;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
            _logger.Info("FolderWatcher", $"Watching screenshots folder: {dir}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            _logger.Warn("FolderWatcher", $"Could not watch {dir}: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _session?.Cancel();
            _session?.Dispose();
            _session = null;
            _pending.Clear();
            _delivered.Clear();
            foreach (var watcher in _watchers)
            {
                watcher.Dispose();
            }
            _watchers.Clear();
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var watcher = (FileSystemWatcher)sender;
        _logger.Warn("FolderWatcher", $"Restarting screenshot watcher: {e.GetException().Message}");
        RestartAfterError(watcher.Path, watcher);
    }

    internal void RestartAfterError(string directory, FileSystemWatcher? failedWatcher = null)
    {
        lock (_sync)
        {
            var watcher = failedWatcher ?? _watchers.Find(w => w.Path == directory);
            if (_session is null || watcher is null || !_watchers.Remove(watcher))
            {
                return;
            }
            watcher.Dispose();
            _ = RecoverAsync(directory, _startedUtc, _session.Token);
        }
    }

    private async Task RecoverAsync(string directory, DateTime since, CancellationToken token)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(5, attempt)) * 0.5), token)
                    .ConfigureAwait(false);
                lock (_sync)
                {
                    if (token.IsCancellationRequested) return;
                    if (TryWatch(directory)) break;
                }
            }
            // Overflow can lose events. Never backfill files from before monitoring started.
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                var modified = File.GetLastWriteTimeUtc(path);
                if (File.GetCreationTimeUtc(path) >= since)
                {
                    lock (_sync)
                    {
                        if (!_delivered.TryGetValue(path, out var last) || last != modified)
                        {
                            ScheduleIngest(path, token);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn("FolderWatcher", $"Could not rescan screenshot folder: {ex.Message}");
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        lock (_sync)
        {
            if (_session is not null && _watchers.Contains((FileSystemWatcher)sender))
            {
                var removed = e is RenamedEventArgs renamed ? renamed.OldFullPath :
                    e.ChangeType == WatcherChangeTypes.Deleted ? e.FullPath : null;
                if (removed is not null)
                {
                    _delivered.Remove(removed);
                    if (_pending.Remove(removed, out var previous)) previous.Cancel();
                    if (e.ChangeType == WatcherChangeTypes.Deleted) return;
                }
                // A write finishing a new file is useful. Editing an unrelated pre-existing
                // picture must not silently bring it into the current session.
                if (e.ChangeType == WatcherChangeTypes.Changed && !_pending.ContainsKey(e.FullPath)
                    && !_delivered.ContainsKey(e.FullPath)) return;
                if (e.ChangeType is WatcherChangeTypes.Created or WatcherChangeTypes.Renamed &&
                    SupportedExtensions.Contains(Path.GetExtension(e.FullPath)))
                    _delivered[e.FullPath] = DateTime.MinValue;
                ScheduleIngest(e.FullPath, _session.Token);
            }
        }
    }

    private void ScheduleIngest(string path, CancellationToken session)
    {
        if (!SupportedExtensions.Contains(Path.GetExtension(path))) return;
        lock (_sync)
        {
            if (session.IsCancellationRequested) return;
            if (_pending.TryGetValue(path, out var previous)) previous.Cancel();
            var pending = CancellationTokenSource.CreateLinkedTokenSource(session);
            _pending[path] = pending;
            _ = IngestAsync(path, pending);
        }
    }

    private async Task IngestAsync(string path, CancellationTokenSource pending)
    {
        var token = pending.Token;
        try
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(attempt == 0 ? 120 : 160, token).ConfigureAwait(false);
                await _decoders.WaitAsync(token).ConfigureAwait(false);
                CapturedImage captured;
                DateTime modified;
                try
                {
                    modified = File.GetLastWriteTimeUtc(path);
                    captured = ReadImage(path);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException
                    or FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
                {
                    // A writer may have created the header but not finished the pixel data yet.
                    if (attempt == 9 && !token.IsCancellationRequested)
                        _logger.Warn("FolderWatcher", $"Skipped unreadable {Path.GetFileName(path)}: {ex.Message}");
                    continue;
                }
                finally
                {
                    _decoders.Release();
                }
                EventHandler<CapturedImage>? deliver;
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    _delivered[path] = modified;
                    deliver = ImageDiscovered;
                }
                deliver?.Invoke(this, captured);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.Error("FolderWatcher", $"Could not import {Path.GetFileName(path)}.", ex);
        }
        finally
        {
            lock (_sync)
            {
                if (_pending.TryGetValue(path, out var current) && current == pending) _pending.Remove(path);
                pending.Dispose();
            }
        }
    }

    private static CapturedImage ReadImage(string path)
    {
        // FileShare.Read keeps us from decoding a file that is still open for writing.
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        if (decoder is not PngBitmapDecoder)
        {
            return GdiScreenCaptureService.EncodeBitmapSource(frame);
        }
        stream.Position = 0;
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (!bytes.AsSpan().EndsWith(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }))
        {
            throw new InvalidDataException("Incomplete PNG end chunk.");
        }
        return new CapturedImage(bytes, frame.PixelWidth, frame.PixelHeight, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    public static string? SuggestedFolder()
    {
        // FOLDERID_Screenshots follows a user-moved Windows known folder.
        var id = new Guid("b7bede81-df94-4682-a7d8-57a52620b86f");
        if (SHGetKnownFolderPath(ref id, 0, 0, out var ptr) == 0)
        {
            try
            {
                var path = Marshal.PtrToStringUni(ptr);
                if (Directory.Exists(path)) return path;
            }
            finally { Marshal.FreeCoTaskMem(ptr); }
        }
        return DiscoverScreenshotDirectories().FirstOrDefault();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, nint token, out nint path);

    public static bool IsAllowedFolder(string? path, string imageRoot) =>
        Storage.LocalItemStorage.IsExternalDirectory(path, imageRoot);

    private static IEnumerable<string> DiscoverScreenshotDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrWhiteSpace(pictures))
        {
            var localScreenshots = Path.Combine(pictures, "Screenshots");
            if (Directory.Exists(localScreenshots) && seen.Add(localScreenshots))
            {
                yield return localScreenshots;
            }
        }

        var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrWhiteSpace(oneDrive))
        {
            var odScreenshots = Path.Combine(oneDrive, "Pictures", "Screenshots");
            if (Directory.Exists(odScreenshots) && seen.Add(odScreenshots))
            {
                yield return odScreenshots;
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            Stop();
        }
    }
}
