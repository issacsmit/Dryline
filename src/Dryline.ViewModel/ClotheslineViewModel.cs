using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Security.Cryptography;
using Dryline.Core.Abstractions;
using Dryline.Core.Collections;
using Dryline.Core.Models;

namespace Dryline.ViewModel;

public sealed class DrylineItemViewModel : ObservableObject
{
    private bool _isPinned;
    private bool _isSelected;
    private string? _ocrText;
    private bool _ocrCompleted;
    private bool _justCopied;

    public DrylineItemViewModel(DrylineItem model)
    {
        Id = model.Id;
        FilePath = model.FilePath;
        ContentHash = model.ContentHash;
        PixelWidth = model.PixelWidth;
        PixelHeight = model.PixelHeight;
        CreatedAtUtc = model.CreatedAtUtc;
        Source = model.Source;
        _isPinned = model.IsPinned;
        _ocrText = model.OcrText;
        _ocrCompleted = model.OcrCompleted;
    }

    public string Id { get; }
    public string FilePath { get; }
    public string ContentHash { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public CaptureSource Source { get; }

    public double AspectRatio => PixelHeight > 0 ? (double)PixelWidth / PixelHeight : 1.5;

    /// <summary>
    /// Fits the photo proportionally inside the hanging box (matching Tendedero PeggedView.photoSize)
    /// so the glass frame tightly hugs wide and tall screenshots alike without black letterbox/pillarbox bars.
    /// </summary>
    public (double Width, double Height) PreferredPhotoSize
    {
        get
        {
            const double maxW = 204.0;
            const double maxH = 116.0;
            const double minW = 38.0;
            const double minH = 32.0;

            if (PixelWidth <= 0 || PixelHeight <= 0)
            {
                return (160.0, maxH);
            }

            var scale = Math.Min(maxW / PixelWidth, maxH / PixelHeight);
            var w = Math.Round(PixelWidth * scale);
            var h = Math.Round(PixelHeight * scale);
            return (Math.Clamp(w, minW, maxW), Math.Clamp(h, minH, maxH));
        }
    }

    public double PreferredPhotoWidth => PreferredPhotoSize.Width;
    public double PreferredPhotoHeight => PreferredPhotoSize.Height;
    public double PreferredCardWidth => PreferredPhotoWidth + 10.0;
    public double PreferredCardHeight => PreferredPhotoHeight + 10.0;

    public bool IsPinned
    {
        get => _isPinned;
        set => SetProperty(ref _isPinned, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string? OcrText
    {
        get => _ocrText;
        set => SetProperty(ref _ocrText, value);
    }

    public bool OcrCompleted
    {
        get => _ocrCompleted;
        set => SetProperty(ref _ocrCompleted, value);
    }

    public bool JustCopied
    {
        get => _justCopied;
        set => SetProperty(ref _justCopied, value);
    }
}

public sealed class ClotheslineViewModel : ObservableObject
{
    private readonly ClotheslineStore _store;
    private readonly IItemStorage _storage;
    private readonly IClipboardImageService _clipboard;
    private readonly IScreenCaptureService _captureService;
    private readonly IMonitorService _monitorService;
    private readonly IOcrService _ocrService;
    private readonly IAppLogger _logger;
    private readonly ISettingsStore? _settingsStore;
    private readonly IManifestStore? _manifestStore;
    private readonly IScreenshotFolderWatcher? _folderWatcher;
    private readonly IStartupService? _startupService;
    private readonly SynchronizationContext? _uiContext;
    private readonly HashSet<string> _selectedIds = new(StringComparer.Ordinal);
    private readonly Dictionary<DrylineItem, IUndoFileSnapshot> _undoSnapshots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, CancellationTokenSource> _pendingOcr = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _ocrQueue = new(1, 1);
    private readonly VisibleItemCollection _visibleItems = new();
    private bool _isRebuilding;
    private bool _rebuildRequested;
    private bool _manifestReadFailed;

    private AppSettings _settings;
    private TopEdgeTriggerConfig _triggerConfig;
    private string? _selectionAnchorId;
    private bool _isExpanded;
    private bool _isSearchOpen;
    private string _searchQuery = string.Empty;

    public ClotheslineViewModel(
        IItemStorage storage,
        IClipboardImageService clipboard,
        IScreenCaptureService captureService,
        IMonitorService monitorService,
        IOcrService ocrService,
        IAppLogger logger,
        TopEdgeTriggerConfig? triggerConfig = null,
        int maxUnpinnedItems = 24,
        ISettingsStore? settingsStore = null,
        IManifestStore? manifestStore = null,
        IScreenshotFolderWatcher? folderWatcher = null,
        IStartupService? startupService = null)
    {
        _storage = storage;
        _clipboard = clipboard;
        _captureService = captureService;
        _monitorService = monitorService;
        _ocrService = ocrService;
        _logger = logger;
        _settingsStore = settingsStore;
        _manifestStore = manifestStore;
        _folderWatcher = folderWatcher;
        _startupService = startupService;
        _uiContext = SynchronizationContext.Current;

        var loadedSettings = _settingsStore?.Load() ?? new AppSettings(
            TriggerMode: triggerConfig?.Mode ?? TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: triggerConfig?.DwellDelayMs ?? 200,
            EdgePushThresholdUnits: triggerConfig?.EdgePushThresholdUnits ?? 28,
            MaxUnpinnedItems: maxUnpinnedItems);

        _settings = loadedSettings.Sanitize();
        if (loadedSettings.SettingsVersion < AppSettings.CurrentSettingsVersion && _settingsStore is not null)
        {
            TrySaveSettings(_settings);
        }
        if (_startupService is not null)
        {
            _settings = _settings with { LaunchAtStartup = _startupService.IsEnabled() };
        }

        _store = new ClotheslineStore(_settings.MaxUnpinnedItems);
        _store.RemovalUndoDiscarded += ReleaseUndoBatch;
        _triggerConfig = triggerConfig ?? _settings.ToTriggerConfig();

        BindSources();
    }

    public event EventHandler<TopEdgeTriggerConfig>? TriggerConfigChanged;
    public event EventHandler<AppSettings>? SettingsApplied;
    public event EventHandler<DrylineItem>? ItemAdded;
    public event EventHandler? ItemsLayoutChanged;
    public event EventHandler? SelectionChanged;
    public event EventHandler? StorageFailed;
    public event EventHandler? AutoCopyFailed;
    public event EventHandler? LocalHistoryCleared;

    public ObservableCollection<DrylineItemViewModel> Items => _visibleItems;

    public AppSettings Settings => _settings;

    public TopEdgeTriggerConfig TriggerConfig
    {
        get => _triggerConfig;
        private set
        {
            if (SetProperty(ref _triggerConfig, value))
            {
                OnPropertyChanged(nameof(TriggerMode));
                OnPropertyChanged(nameof(IsShortDwellMode));
                OnPropertyChanged(nameof(IsEdgePushMode));
            }
        }
    }

    public TopEdgeTriggerMode TriggerMode => _triggerConfig.Mode;
    public bool IsShortDwellMode => _triggerConfig.Mode == TopEdgeTriggerMode.ShortDwell;
    public bool IsEdgePushMode => _triggerConfig.Mode == TopEdgeTriggerMode.EdgePush;
    public bool AutoCopyAfterCapture => _settings.AutoCopyAfterCapture;
    public bool HasItems => _store.Items.Count > 0;
    public bool ShouldRevealOnTopEdge => HasItems;
    public int PinnedCount => _store.PinnedCount;
    public int UnpinnedCount => _store.UnpinnedCount;
    public bool CanUndo => _store.CanUndo;
    public int SelectedCount => _selectedIds.Count;
    public bool HasSelection => _selectedIds.Count > 0;
    public bool IsOcrIndexing => _pendingOcr.Count > 0;
    public bool HasOcrLanguages => _ocrService.GetAvailableLanguages().Count > 0;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public bool IsSearchOpen
    {
        get => _isSearchOpen;
        set
        {
            if (SetProperty(ref _isSearchOpen, value) && !value && !string.IsNullOrEmpty(_searchQuery))
            {
                SearchQuery = string.Empty;
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                RebuildVisibleItems();
            }
        }
    }

    public void LoadPersistedItems()
    {
        if (_manifestStore is null)
        {
            return;
        }

        IReadOnlyList<DrylineItem> loaded;
        try
        {
            loaded = _manifestStore.LoadItems();
            _manifestReadFailed = false;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _manifestReadFailed = true;
            _logger.Error("Storage", "Could not load screenshot history.", ex);
            return;
        }
        if (loaded.Count == 0)
        {
            return;
        }

        foreach (var pending in _pendingOcr.Values.ToArray())
        {
            pending.Cancel();
        }
        _pendingOcr.Clear();
        OnPropertyChanged(nameof(IsOcrIndexing));
        _store.SetMaxUnpinnedItems(_settings.MaxUnpinnedItems);
        var evicted = _store.Hydrate(loaded);
        if (evicted.Count > 0)
        {
            // An incomplete index or a fallback setting cannot authorize deleting history.
            // Persist the smaller index before moving any of its old files.
            var safe = _manifestStore.CanTrimOnLoad && _settingsStore?.HasReliableCapacity != false &&
                loaded.Count == _store.Items.Count + evicted.Count &&
                loaded.Select(i => i.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == loaded.Count;
            if (safe && PersistManifest())
            {
                RecycleEvictions(evicted);
            }
            else
            {
                _store.SetMaxUnpinnedItems(AppSettings.UnlimitedUnpinnedItems);
                _store.Hydrate(loaded);
                _logger.Warn("Storage", "Kept all images because startup capacity could not be applied safely.");
            }
        }
        RebuildVisibleItems();
        NotifyItemCountProperties();

        foreach (var item in _store.Items.Where(i => !i.OcrCompleted && _storage.Exists(i.FilePath)).ToArray())
        {
            QueueOcr(item);
        }
    }

    private bool TrySaveSettings(AppSettings settings)
    {
        try
        {
            return _settingsStore?.TrySave(settings) ?? true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Could not save preferences.", ex);
            return false;
        }
    }

    private bool TrySetStartup(bool enabled)
    {
        try
        {
            return _startupService?.SetEnabled(enabled) ?? true;
        }
        catch (Exception ex) when (IsStorageError(ex) || ex is System.Security.SecurityException)
        {
            _logger.Error("Startup", "Could not change launch at startup.", ex);
            return false;
        }
    }

    public bool ApplySettings(AppSettings nextSettings)
    {
        var sanitized = nextSettings.Sanitize();
        var prev = _settings;
        if (prev.LaunchAtStartup != sanitized.LaunchAtStartup && !TrySetStartup(sanitized.LaunchAtStartup))
        {
            sanitized = sanitized with { LaunchAtStartup = prev.LaunchAtStartup };
        }

        // Never evict screenshots for a preference that did not reach disk.
        if (!TrySaveSettings(sanitized))
        {
            if (prev.LaunchAtStartup != sanitized.LaunchAtStartup && !TrySetStartup(prev.LaunchAtStartup))
            {
                _logger.Warn("Startup", "Could not roll back launch at startup after a settings write failure.");
            }
            return false;
        }

        _settings = sanitized;
        if (prev.WatchClipboard != sanitized.WatchClipboard || prev.IntakePaused != sanitized.IntakePaused ||
            prev.WatchScreenshotsFolder != sanitized.WatchScreenshotsFolder || prev.ScreenshotsFolder != sanitized.ScreenshotsFolder)
            BindSources();
        var evicted = prev.MaxUnpinnedItems != sanitized.MaxUnpinnedItems
            ? _store.SetMaxUnpinnedItems(sanitized.MaxUnpinnedItems)
            : Array.Empty<DrylineItem>();
        if (evicted.Count > 0)
        {
            PersistAndRecycleEvictions(evicted);
            RebuildVisibleItems();
            NotifyItemCountProperties();
        }

        var nextTrigger = _settings.ToTriggerConfig();
        if (nextTrigger != _triggerConfig)
        {
            TriggerConfig = nextTrigger;
            TriggerConfigChanged?.Invoke(this, _triggerConfig);
        }

        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(AutoCopyAfterCapture));
        SettingsApplied?.Invoke(this, _settings);
        return true;
    }

    public void SetTriggerMode(TopEdgeTriggerMode mode)
    {
        if (_triggerConfig.Mode == mode)
        {
            return;
        }

        ApplySettings(_settings with { TriggerMode = mode });
    }

    public void ToggleAutoCopyAfterCapture()
    {
        ApplySettings(_settings with { AutoCopyAfterCapture = !_settings.AutoCopyAfterCapture });
    }

    public void ToggleSelection(string id, bool ctrlPressed, bool shiftPressed)
    {
        if (FindVisibleIndex(id) < 0)
        {
            return;
        }
        if (shiftPressed && _selectionAnchorId is not null)
        {
            var anchorIdx = FindVisibleIndex(_selectionAnchorId);
            var targetIdx = FindVisibleIndex(id);
            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                if (!ctrlPressed)
                {
                    _selectedIds.Clear();
                }

                var start = Math.Min(anchorIdx, targetIdx);
                var end = Math.Max(anchorIdx, targetIdx);
                for (var i = start; i <= end; i++)
                {
                    _selectedIds.Add(Items[i].Id);
                }

                SyncSelectionToViewModels();
                return;
            }
        }

        if (ctrlPressed)
        {
            if (!_selectedIds.Add(id))
            {
                _selectedIds.Remove(id);
            }
            _selectionAnchorId = id;
            SyncSelectionToViewModels();
            return;
        }

        _selectedIds.Clear();
        _selectedIds.Add(id);
        _selectionAnchorId = id;
        SyncSelectionToViewModels();
    }

    public void ClearSelection()
    {
        _selectionAnchorId = null;
        if (_selectedIds.Count == 0)
        {
            return;
        }

        _selectedIds.Clear();
        SyncSelectionToViewModels();
    }

    public IReadOnlyList<string> GetDragIdsFor(string initiatedItemId)
    {
        if (_selectedIds.Contains(initiatedItemId) && _selectedIds.Count > 1)
        {
            return Items.Where(i => _selectedIds.Contains(i.Id)).Select(i => i.Id).ToArray();
        }

        return new[] { initiatedItemId };
    }

    public IReadOnlyList<string> GetFilePathsForIds(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        return Items.Where(i => set.Contains(i.Id)).Select(i => i.FilePath).ToArray();
    }

    public DrylineItem? CaptureActiveMonitor()
    {
        var cursor = _monitorService.GetCursorPosition();
        var monitor = _monitorService.GetMonitorContaining(cursor) ?? _monitorService.GetPrimaryMonitor();
        if (monitor is null)
        {
            return null;
        }

        var captured = _captureService.CaptureMonitor(monitor);
        return IngestCapturedImage(captured, CaptureSource.RegionCapture);
    }

    public DrylineItem? RehangFromFile(string filePath, int pixelWidth, int pixelHeight)
    {
        if (!File.Exists(filePath))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(filePath);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Could not read the dropped image.", ex);
            return null;
        }
        var captured = new CapturedImage(
            bytes,
            pixelWidth,
            pixelHeight,
            Convert.ToHexString(SHA256.HashData(bytes)));

        return IngestCapturedImage(captured, CaptureSource.FileDrop);
    }

    public DrylineItem? IngestCapturedImage(CapturedImage captured, CaptureSource source)
    {
        if (captured.PngBytes is not { Length: > 0 } || captured.PixelWidth <= 0 || captured.PixelHeight <= 0)
        {
            _logger.Warn("Storage", "Ignored an empty image or invalid dimensions.");
            return null;
        }

        var id = Guid.NewGuid().ToString("N")[..12];
        var existingMatch = _store.FindDuplicate(source, captured.ContentHash);
        string filePath;
        try
        {
            filePath = existingMatch?.FilePath ?? _storage.SavePng(id, captured.PngBytes);
            if (existingMatch is not null && !_storage.Exists(filePath))
            {
                _storage.RestorePng(filePath, captured.PngBytes);
            }
            if (string.IsNullOrWhiteSpace(filePath) || !_storage.Exists(filePath))
            {
                _logger.Warn("Storage", "Image storage did not produce a file.");
                StorageFailed?.Invoke(this, EventArgs.Empty);
                return null;
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Could not save the captured image.", ex);
            StorageFailed?.Invoke(this, EventArgs.Empty);
            return null;
        }

        var model = new DrylineItem(
            id,
            filePath,
            captured.ContentHash,
            captured.PixelWidth,
            captured.PixelHeight,
            DateTimeOffset.UtcNow,
            source);

        var result = _store.Add(model);
        PersistAndRecycleEvictions(result.EvictedItems);
        RebuildVisibleItems();
        NotifyItemCountProperties();

        if (source == CaptureSource.RegionCapture && _settings.AutoCopyAfterCapture)
        {
            if (!_clipboard.TryCopyImage(result.Item.FilePath, result.Item.ContentHash))
            {
                AutoCopyFailed?.Invoke(this, EventArgs.Empty);
            }
        }

        if (!result.Item.OcrCompleted)
        {
            QueueOcr(result.Item, captured.PngBytes);
        }
        ItemAdded?.Invoke(this, result.Item);

        return result.Item;
    }

    public DrylineItemViewModel? FindItem(string id) =>
        Items.FirstOrDefault(i => i.Id == id);

    public bool CopyItem(string id)
    {
        var item = _store.Items.FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return false;
        }

        var ok = _clipboard.TryCopyImage(item.FilePath, item.ContentHash);
        if (ok)
        {
            var vm = Items.FirstOrDefault(i => i.Id == id);
            if (vm is not null)
            {
                vm.JustCopied = true;
            }
        }
        return ok;
    }

    public bool CopyText(string text) => _clipboard.TryCopyText(text);

    public bool TogglePin(string id)
    {
        var repairIndex = false;
        if (!_store.TogglePin(id, out _, out var evicted, items => TryCommitRemoval(items, out repairIndex)))
        {
            if (repairIndex) PersistManifest();
            return false;
        }

        CancelOcr(evicted);
        RebuildVisibleItems();
        NotifyItemCountProperties();
        OnPropertyChanged(nameof(CanUndo));
        return true;
    }

    public bool RemoveItem(string id, bool sendToRecycleBin = true) =>
        RemoveItems(new[] { id }, sendToRecycleBin) > 0;

    public int RemoveItems(IEnumerable<string> ids, bool sendToRecycleBin = true)
    {
        var repairIndex = false;
        var removed = _store.RemoveMany(ids, recordUndo: sendToRecycleBin,
            tryCommit: sendToRecycleBin ? items => TryCommitRemoval(items, out repairIndex) : null);
        if (removed.Count == 0)
        {
            if (repairIndex) PersistManifest();
            return 0;
        }

        CancelOcr(removed);
        // For an OLE Move the target already owns the file, so rollback is impossible.
        if (!sendToRecycleBin) PersistManifest();

        RebuildVisibleItems();
        NotifyItemCountProperties();
        OnPropertyChanged(nameof(CanUndo));
        return removed.Count;
    }

    public bool UndoRemove()
    {
        if (!_store.TryUndoBatch(out var restored, prepareRestore: PrepareUndoRemoval, tryCommit: PersistManifest))
        {
            OnPropertyChanged(nameof(CanUndo));
            return false;
        }

        RebuildVisibleItems();
        NotifyItemCountProperties();
        OnPropertyChanged(nameof(CanUndo));
        foreach (var item in restored.Where(i => !i.OcrCompleted))
        {
            QueueOcr(item);
        }
        return true;
    }

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private void PersistAndRecycleEvictions(IReadOnlyList<DrylineItem> evicted)
    {
        if (!PersistManifest())
        {
            _store.ReturnEvictions(evicted);
            return;
        }
        RecycleEvictions(evicted);
    }

    private void RecycleEvictions(IReadOnlyList<DrylineItem> evicted)
    {
        if (evicted.Count == 0) return;
        if (Recycle(evicted.Select(i => i.FilePath).ToArray()))
        {
            CancelOcr(evicted);
            return;
        }
        // A locked image can temporarily put the line over capacity. Keep it
        // reachable and retry at the next trim instead of orphaning its PNG.
        var kept = evicted.Where(i => _storage.Exists(i.FilePath)).ToArray();
        _store.ReturnEvictions(kept);
        CancelOcr(evicted.Except(kept).ToArray());
        PersistManifest();
    }

    private bool Recycle(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return true;
        try
        {
            if (_storage.MoveToRecycleBin(paths, requireStaging: true)) return true;
            _logger.Warn("Storage", "Some image files could not be staged for recycling.");
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Could not recycle image files.", ex);
        }
        StorageFailed?.Invoke(this, EventArgs.Empty);
        return false;
    }

    private bool TryCommitRemoval(IReadOnlyList<DrylineItem> items, out bool repairIndex)
    {
        repairIndex = false;
        var paths = new List<string>(items.Count);
        try
        {
            foreach (var item in items)
            {
                if (!_storage.Exists(item.FilePath)) continue;
                var snapshot = _storage.CreateUndoSnapshot(item.FilePath)
                    ?? throw new IOException("Could not prepare an undo copy.");
                _undoSnapshots.Add(item, snapshot);
                paths.Add(item.FilePath);
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Could not keep an undo copy. Left the original files in place.", ex);
            ReleaseUndoBatch(items);
            StorageFailed?.Invoke(this, EventArgs.Empty);
            return false;
        }
        if (PersistManifest())
        {
            if (Recycle(paths)) return true;
            // Some files may have reached staging. If restoration is blocked,
            // retain the undo action and its snapshots so the user can retry.
            if (!PrepareUndoRemoval(items)) return true;
            repairIndex = true;
        }
        ReleaseUndoBatch(items);
        return false;
    }

    private bool PrepareUndoRemoval(IReadOnlyList<DrylineItem> items)
    {
        try
        {
            foreach (var item in items)
            {
                if (!_storage.Exists(item.FilePath) &&
                    (!_undoSnapshots.TryGetValue(item, out var snapshot) || !snapshot.TryRestore() ||
                     !_storage.Exists(item.FilePath)))
                {
                    _logger.Warn("Storage", $"Undo is still pending because {item.FilePath} could not be restored.");
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Undo is still pending because a file could not be restored.", ex);
            return false;
        }
    }

    public void ReleaseUndoSnapshots() => _store.ClearUndo();

    public bool ClearLocalHistory(out int remainingLockedFiles)
    {
        foreach (var pending in _pendingOcr.Values.ToArray())
        {
            pending.Cancel();
        }
        _pendingOcr.Clear();
        OnPropertyChanged(nameof(IsOcrIndexing));

        _store.ClearAll();
        var manifestCleared = true;
        try
        {
            manifestCleared = _manifestStore?.TryClearAll() ?? true;
            if (manifestCleared)
            {
                _manifestReadFailed = false;
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            manifestCleared = false;
            _logger.Error("Storage", "Could not clear the screenshot index.", ex);
        }

        remainingLockedFiles = 0;
        try
        {
            remainingLockedFiles = _storage.ClearManagedFiles();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            remainingLockedFiles = 1;
            _logger.Error("Storage", "Could not clear stored screenshots.", ex);
        }

        ClearSelection();
        RebuildVisibleItems();
        NotifyItemCountProperties();
        OnPropertyChanged(nameof(CanUndo));
        LocalHistoryCleared?.Invoke(this, EventArgs.Empty);
        return manifestCleared && remainingLockedFiles == 0;
    }

    private void ReleaseUndoBatch(IReadOnlyList<DrylineItem> items)
    {
        foreach (var item in items)
        {
            if (_undoSnapshots.Remove(item, out var snapshot))
            {
                snapshot.Dispose();
            }
        }
    }

    private EventHandler<CapturedImage>? _clipboardHandler;
    private EventHandler<CapturedImage>? _folderHandler;
    private int _sourceSession;

    // Even an event already queued on the UI thread must respect a later pause or folder change.
    private void BindSources()
    {
        var session = ++_sourceSession;
        _clipboard.ImageCaptured -= _clipboardHandler;
        if (_folderWatcher is not null) _folderWatcher.ImageDiscovered -= _folderHandler;
        if (_settings.IntakePaused) return;

        void Receive(CapturedImage image, CaptureSource source) => PostToUi(() =>
        {
            if (session == _sourceSession) IngestCapturedImage(image, source);
        });
        if (_settings.WatchClipboard)
        {
            _clipboardHandler = (_, image) => Receive(image, CaptureSource.Clipboard);
            _clipboard.ImageCaptured += _clipboardHandler;
        }
        if (_settings.WatchScreenshotsFolder && _folderWatcher is not null)
        {
            _folderHandler = (_, image) => Receive(image, CaptureSource.ScreenshotFolder);
            _folderWatcher.ImageDiscovered += _folderHandler;
        }
    }

    private void CancelOcr(IReadOnlyList<DrylineItem> items)
    {
        var removedAny = false;
        foreach (var item in items)
        {
            if (_pendingOcr.Remove(item.Id, out var pending))
            {
                pending.Cancel();
                removedAny = true;
            }
        }
        if (removedAny && _pendingOcr.Count == 0)
        {
            OnPropertyChanged(nameof(IsOcrIndexing));
        }
    }

    private void QueueOcr(DrylineItem item, byte[]? available = null)
    {
        if (_pendingOcr.ContainsKey(item.Id))
        {
            return;
        }
        var wasIdle = _pendingOcr.Count == 0;
        var cancellation = new CancellationTokenSource();
        _pendingOcr.Add(item.Id, cancellation);
        if (wasIdle)
        {
            OnPropertyChanged(nameof(IsOcrIndexing));
        }
        // Keep only the active job's payload. Queued jobs read their own file when ready.
        var entered = _ocrQueue.Wait(0);
        _ = RunOcrAsync(item.Id, item.FilePath, cancellation, entered, entered ? available : null);
    }

    private async Task RunOcrAsync(
        string itemId, string path, CancellationTokenSource cancellation, bool entered, byte[]? bytes)
    {
        var token = cancellation.Token;
        try
        {
            if (!entered)
            {
                await _ocrQueue.WaitAsync(token).ConfigureAwait(false);
                entered = true;
            }

            bytes ??= await Task.Run(() => _storage.TryReadBytes(path), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (bytes is not { Length: > 0 })
            {
                return;
            }

            var result = await _ocrService.RecognizePngAsync(bytes, token).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                _logger.Warn("OCR", $"OCR skipped/failed for {itemId}: {result.ErrorMessage}");
                return;
            }

            PostToUi(() =>
            {
                if (!token.IsCancellationRequested && _store.UpdateOcrText(itemId, result.Text, out var updated) &&
                    updated is not null)
                {
                    if (!string.IsNullOrWhiteSpace(_searchQuery))
                    {
                        RebuildVisibleItems();
                    }
                    else if (FindItem(itemId) is { } vm)
                    {
                        vm.OcrText = updated.OcrText;
                        vm.OcrCompleted = true;
                    }
                    PersistManifest();
                    _logger.Info("OCR", $"Indexed {itemId} ({result.LanguageTag}, {result.ElapsedMs}ms, {result.Text.Length} chars)");
                }
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The screenshot left the line before recognition completed.
        }
        catch (Exception ex)
        {
            _logger.Error("OCR", $"Unexpected OCR failure for {itemId}", ex);
        }
        finally
        {
            if (entered)
            {
                _ocrQueue.Release();
            }
            PostToUi(() =>
            {
                if (_pendingOcr.GetValueOrDefault(itemId) == cancellation)
                {
                    _pendingOcr.Remove(itemId);
                    if (_pendingOcr.Count == 0)
                    {
                        OnPropertyChanged(nameof(IsOcrIndexing));
                    }
                }
                cancellation.Dispose();
            });
        }
    }

    private int FindVisibleIndex(string id)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id)
            {
                return i;
            }
        }
        return -1;
    }

    private void SyncSelectionToViewModels()
    {
        foreach (var vm in Items)
        {
            vm.IsSelected = _selectedIds.Contains(vm.Id);
        }
        SyncSelectionState();
    }

    private void SyncSelectionState()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyItemCountProperties()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShouldRevealOnTopEdge));
        OnPropertyChanged(nameof(PinnedCount));
        OnPropertyChanged(nameof(UnpinnedCount));
    }

    private bool PersistManifest()
    {
        try
        {
            if (!_manifestReadFailed && (_manifestStore?.TrySaveItems(_store.Items) ?? true)) return true;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            _logger.Error("Storage", "Could not save the screenshot index.", ex);
        }
        StorageFailed?.Invoke(this, EventArgs.Empty);
        return false;
    }

    private void RebuildVisibleItems()
    {
        if (_isRebuilding)
        {
            _rebuildRequested = true;
            return;
        }
        _isRebuilding = true;
        try
        {
            do
            {
                _rebuildRequested = false;
                var visible = _store.Search(_searchQuery);
                var previous = Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
                var visibleIds = visible.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                var selectionChanged = _selectedIds.RemoveWhere(id => !visibleIds.Contains(id)) > 0;
                if (_selectionAnchorId is not null && !visibleIds.Contains(_selectionAnchorId))
                {
                    _selectionAnchorId = null;
                }

                var next = new List<DrylineItemViewModel>(visible.Count);
                foreach (var model in visible)
                {
                    if (!previous.TryGetValue(model.Id, out var vm) ||
                        vm.FilePath != model.FilePath || vm.ContentHash != model.ContentHash)
                    {
                        vm = new DrylineItemViewModel(model);
                    }
                    vm.IsPinned = model.IsPinned;
                    vm.IsSelected = _selectedIds.Contains(model.Id);
                    vm.OcrCompleted = model.OcrCompleted;
                    vm.OcrText = model.OcrText;
                    next.Add(vm);
                }
                _visibleItems.ReplaceAll(next);
                if (selectionChanged)
                {
                    SyncSelectionState();
                }
            }
            while (_rebuildRequested);
        }
        finally
        {
            _isRebuilding = false;
        }

        ItemsLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class VisibleItemCollection : ObservableCollection<DrylineItemViewModel>
    {
        public void ReplaceAll(List<DrylineItemViewModel> items)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var item in items)
            {
                Items.Add(item);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private void PostToUi(Action action)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }
}
