using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dryline.Core.Abstractions;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Storage;

public sealed class LocalItemStorage : IItemStorage, IDisposable
{
    private readonly IAppLogger? _logger;
    private readonly string _recyclingStagingDir;
    private readonly Action<IReadOnlyList<string>> _recycle;
    private readonly object _recycleLock = new();
    private readonly Queue<string[]> _recycleQueue = new();
    private Thread? _recycleWorker;
    private bool _disposed;

    public LocalItemStorage(string? rootDirectory = null, IAppLogger? logger = null)
        : this(rootDirectory, logger, null)
    {
    }

    internal LocalItemStorage(string? rootDirectory, IAppLogger? logger, Action<IReadOnlyList<string>>? recycle)
    {
        _logger = logger;
        _recycle = recycle ?? RecycleOnWorkerThread;
        RootDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dryline",
            "items")));
        Directory.CreateDirectory(RootDirectory);
        _recyclingStagingDir = Path.Combine(RootDirectory, ".recycling");

        RetryStagedImages();
    }

    public string RootDirectory { get; }
    public event EventHandler? RecyclingDeferred;

    internal static bool IsExternalDirectory(string? path, string imageRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        try
        {
            var folder = new DirectoryInfo(path);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(imageRoot));
            for (var dir = folder; dir is not null; dir = dir.Parent)
            {
                if (string.Equals(Path.TrimEndingDirectorySeparator(dir.FullName), root, StringComparison.OrdinalIgnoreCase)
                    || dir.LinkTarget is not null) return false;
            }
            return folder.Exists;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public void ExportPng(string source, string destination)
    {
        if (!IsManagedImage(source) || !Path.IsPathFullyQualified(destination) ||
            !string.Equals(Path.GetExtension(destination), ".png", StringComparison.OrdinalIgnoreCase) ||
            !IsExternalDirectory(Path.GetDirectoryName(destination), RootDirectory))
            throw new ArgumentException("Export requires a managed image and an external PNG destination.");

        // Finish the copy beside its destination before replacing an existing export.
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".dryline-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public string SavePng(string id, byte[] pngBytes)
    {
        var safeId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N")[..8] : id;
        if (safeId.Length > 64 || !safeId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new ArgumentException("Expected a short identifier containing letters, digits, '-' or '_'.", nameof(id));
        }
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0)
        {
            throw new ArgumentException("Image data cannot be empty.", nameof(pngBytes));
        }

        try
        {
            return WriteAtomic(PathForId(safeId), pngBytes, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Storage", $"Could not save screenshot: {ex.Message}");
            throw;
        }
    }

    private string PathForId(string id) => Path.Combine(RootDirectory, $"Dryline_{DateTime.Now:yyyyMMdd_HHmmss}_{id}.png");

    public void RestorePng(string filePath, byte[] pngBytes)
    {
        if (!IsManagedImage(filePath) || pngBytes is not { Length: > 0 })
        {
            _logger?.Warn("Storage", "Cannot restore an image with an invalid destination or empty data.");
            return;
        }

        try
        {
            WriteAtomic(filePath, pngBytes, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Storage", $"RestorePng failed for {filePath}: {ex.Message}");
        }
    }

    public byte[]? TryReadBytes(string filePath)
    {
        try
        {
            if (Exists(filePath))
            {
                return File.ReadAllBytes(filePath);
            }
        }
        catch
        {
            // Ignore transient IO read failures.
        }

        return null;
    }

    public IUndoFileSnapshot? CreateUndoSnapshot(string filePath)
    {
        if (!IsManagedImage(filePath))
        {
            return null;
        }
        FileStream? snapshot = null;
        try
        {
            using var original = File.OpenRead(filePath);
            var directory = Path.Combine(RootDirectory, ".undo");
            EnsureLocalDirectory(directory);
            var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.png");
            snapshot = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 81920, FileOptions.DeleteOnClose);
            original.CopyTo(snapshot);
            return new DiskUndoSnapshot(filePath, snapshot, _logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            snapshot?.Dispose();
            _logger?.Warn("Storage", $"Could not keep an undo copy of {filePath}: {ex.Message}");
            return null;
        }
    }

    public bool MoveToRecycleBin(IReadOnlyList<string> filePaths) =>
        MoveToRecycleBin(filePaths, requireStaging: false);

    public bool MoveToRecycleBin(IReadOnlyList<string> filePaths, bool requireStaging)
    {
        // Never queue original paths. A delayed Shell call could otherwise remove a restored image.
        lock (_recycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var staged = new List<string>(filePaths.Count);
            var accepted = true;
            foreach (var src in filePaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(src))
                {
                    continue;
                }
                if (!IsManagedImage(src))
                {
                    accepted = false;
                    _logger?.Warn("Storage", "Refused to recycle a file outside managed item storage.");
                    continue;
                }
                if (!File.Exists(src))
                {
                    continue;
                }

                try
                {
                    if (staged.Count == 0)
                    {
                        EnsureLocalDirectory(_recyclingStagingDir);
                    }
                    var destination = Path.Combine(_recyclingStagingDir, Path.GetFileName(src));
                    if (File.Exists(destination))
                    {
                        destination = Path.Combine(_recyclingStagingDir, $"{Guid.NewGuid():N}_{Path.GetFileName(src)}");
                    }
                    File.Move(src, destination);
                    staged.Add(destination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    accepted = false;
                    _logger?.Warn("Storage", $"Could not stage {src} for recycling: {ex.Message}");
                }
            }
            QueueForRecycling(staged.ToArray());
            return accepted;
        }
    }

    private void RetryStagedImages()
    {
        try
        {
            if (!Directory.Exists(_recyclingStagingDir))
            {
                return;
            }
            EnsureLocalDirectory(_recyclingStagingDir);
            var pending = Directory.EnumerateFiles(_recyclingStagingDir, "*.png")
                .Where(path => Regex.IsMatch(Path.GetFileName(path),
                    @"\A(?:[0-9a-f]{32}_)?Dryline_[0-9]{8}_[0-9]{6}_[a-zA-Z0-9_-]{1,64}\.png\z"))
                .Where(path => !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                .ToArray();
            lock (_recycleLock)
            {
                QueueForRecycling(pending);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Storage", $"Could not retry staged screenshots: {ex.Message}");
        }
    }

    private void QueueForRecycling(string[] paths)
    {
        if (paths.Length == 0)
        {
            return;
        }
        _recycleQueue.Enqueue(paths);
        if (_recycleWorker is null)
        {
            _recycleWorker = new Thread(ProcessRecycleQueue) { IsBackground = true, Name = "DrylineRecycleWorker" };
            _recycleWorker.SetApartmentState(ApartmentState.STA);
            _recycleWorker.Start();
        }
    }

    private void ProcessRecycleQueue()
    {
        while (true)
        {
            string[] batch;
            lock (_recycleLock)
            {
                if (_recycleQueue.Count == 0)
                {
                    _recycleWorker = null;
                    return;
                }
                batch = _recycleQueue.Dequeue();
            }

            try
            {
                _recycle(batch);
            }
            catch (Exception ex)
            {
                _logger?.Error("Storage", "Recycling failed. Staged files will be retried on startup.", ex);
            }
            if (batch.Any(File.Exists)) RecyclingDeferred?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_recycleLock)
        {
            _disposed = true;
            worker = _recycleWorker;
        }
        // Avoid keeping the application alive indefinitely when Explorer is unresponsive.
        if (worker is not null && worker != Thread.CurrentThread && !worker.Join(TimeSpan.FromSeconds(2)))
        {
            _logger?.Warn("Storage", "Recycle queue still busy. Remaining files will be retried on startup.");
        }
    }

    private void RecycleOnWorkerThread(IReadOnlyList<string> paths)
    {
        var existing = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (existing.Length == 0)
        {
            return;
        }

        // SHFileOperationW expects a single NUL between entries and a double-NUL terminator.
        var multiNull = string.Join('\0', existing) + "\0\0";
        var pFrom = Marshal.StringToHGlobalUni(multiNull);
        try
        {
            var op = new NativeMethods.SHFILEOPSTRUCT
            {
                hwnd = nint.Zero,
                wFunc = NativeMethods.FO_DELETE,
                pFrom = pFrom,
                pTo = nint.Zero,
                fFlags = NativeMethods.FOF_ALLOWUNDO
                         | NativeMethods.FOF_NOCONFIRMATION
                         | NativeMethods.FOF_SILENT
                         | NativeMethods.FOF_NOERRORUI
            };

            var result = NativeMethods.SHFileOperationW(ref op);
            if (result == 0 && op.fAnyOperationsAborted == 0)
            {
                _logger?.Info("Storage", $"Moved {existing.Length} item(s) to Recycle Bin.");
                return;
            }

            _logger?.Warn("Storage", $"SHFileOperationW recycle returned code=0x{result:X}, aborted={op.fAnyOperationsAborted}");
        }
        catch (Exception ex)
        {
            _logger?.Error("Storage", "Failed to move item(s) to Recycle Bin.", ex);
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    public void DeleteIfExists(string filePath)
    {
        try
        {
            if (Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Ignore transient file locks during cleanup.
        }
    }

    public bool Exists(string filePath) => IsManagedImage(filePath) && File.Exists(filePath);

    public int ClearManagedFiles()
    {
        var failed = 0;
        lock (_recycleLock)
        {
            _recycleQueue.Clear();

            if (Directory.Exists(RootDirectory) &&
                !new DirectoryInfo(RootDirectory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var path in Directory.EnumerateFiles(RootDirectory))
                {
                    var name = Path.GetFileName(path);
                    var isManaged = IsManagedImage(path) ||
                        (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                         !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
                    if (!isManaged)
                    {
                        continue;
                    }

                    if (!TryDeleteFile(path))
                    {
                        failed++;
                    }
                }
            }

            var undoDir = Path.Combine(RootDirectory, ".undo");
            if (Directory.Exists(undoDir) && !new DirectoryInfo(undoDir).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var path in Directory.EnumerateFiles(undoDir))
                {
                    if (!TryDeleteFile(path))
                    {
                        failed++;
                    }
                }
            }

            if (Directory.Exists(_recyclingStagingDir) &&
                !new DirectoryInfo(_recyclingStagingDir).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var path in Directory.EnumerateFiles(_recyclingStagingDir, "*.png"))
                {
                    if (!Regex.IsMatch(Path.GetFileName(path),
                        @"\A(?:[0-9a-f]{32}_)?Dryline_[0-9]{8}_[0-9]{6}_[a-zA-Z0-9_-]{1,64}\.png\z"))
                    {
                        continue;
                    }

                    if (!TryDeleteFile(path))
                    {
                        failed++;
                    }
                }
            }
        }

        return failed;
    }

    public static bool TryDeleteAppDataRoot(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Path.IsPathFullyQualified(rootDirectory))
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(rootDirectory))
            {
                return true;
            }

            var info = new DirectoryInfo(rootDirectory);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            return DeleteDirectoryContentsSafely(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool DeleteDirectoryContentsSafely(DirectoryInfo directory)
    {
        var allDeleted = true;
        foreach (var file in directory.EnumerateFiles())
        {
            try
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    allDeleted = false;
                    continue;
                }
                if (file.IsReadOnly)
                {
                    file.IsReadOnly = false;
                }
                file.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                allDeleted = false;
            }
        }

        foreach (var sub in directory.EnumerateDirectories())
        {
            if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                allDeleted = false;
                continue;
            }
            if (!DeleteDirectoryContentsSafely(sub))
            {
                allDeleted = false;
            }
        }

        try
        {
            directory.Delete(recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            allDeleted = false;
        }

        return allDeleted;
    }

    private bool TryDeleteFile(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }
            File.Delete(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Storage", $"Could not delete {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
    }

    private bool IsManagedImage(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), RootDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (FileNotFoundException)
        {
            return true; // Restoring an undo snapshot requires a missing destination.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static void EnsureLocalDirectory(string path)
    {
        if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"Refusing to stage files in a linked directory: {path}");
        }
    }

    private string WriteAtomic(string target, byte[] bytes, bool overwrite)
    {
        var temp = Path.Combine(RootDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temp, target, overwrite);
            }
            catch (IOException) when (!overwrite && File.Exists(target))
            {
                // The same timestamp and ID can be offered by two producers. Keep both images.
                target = PathForId(Guid.NewGuid().ToString("N"));
                File.Move(temp, target);
            }
            return target;
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Warn("Storage", $"Could not remove an image temporary file: {ex.Message}");
            }
        }
    }

    private sealed class DiskUndoSnapshot(string path, FileStream snapshot, IAppLogger? logger) : IUndoFileSnapshot
    {
        public bool TryRestore()
        {
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                snapshot.Position = 0;
                using (var output = File.Create(temp))
                {
                    snapshot.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temp, path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.Warn("Storage", $"Could not restore {path} for undo: {ex.Message}");
                return false;
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger?.Warn("Storage", $"Could not remove an undo temporary file: {ex.Message}");
                }
            }
        }

        public void Dispose() => snapshot.Dispose();
    }
}
