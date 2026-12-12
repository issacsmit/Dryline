using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.ViewModel;
using Xunit;

namespace Dryline.ViewModel.Tests;

public sealed class ClotheslineViewModelTests
{
    [Fact]
    public async Task IngestCapturedImage_SavesFileRunsOcrAndSupportsPinRemoveUndo()
    {
        var storage = new FakeStorage();
        var clipboard = new FakeClipboard();
        var capture = new FakeCapture();
        var monitors = new FakeMonitorService();
        var ocr = new FakeOcrService("Dryline OCR sample");
        var logger = new NullLogger();

        var vm = new ClotheslineViewModel(storage, clipboard, capture, monitors, ocr, logger);
        Assert.False(vm.ShouldRevealOnTopEdge);

        var item = vm.IngestCapturedImage(new CapturedImage([1, 2, 3], 640, 480, "H1"), CaptureSource.Clipboard);

        Assert.NotNull(item);
        Assert.True(vm.HasItems);
        Assert.True(vm.ShouldRevealOnTopEdge);
        Assert.Single(vm.Items);
        Assert.Single(storage.SavedPaths);

        await Task.Delay(50);
        Assert.Equal("Dryline OCR sample", vm.Items[0].OcrText);

        Assert.True(vm.TogglePin(item.Id));
        Assert.True(vm.Items[0].IsPinned);

        Assert.True(vm.RemoveItem(item.Id));
        Assert.False(vm.HasItems);
        Assert.True(vm.CanUndo);
        Assert.Single(storage.RecycledPaths);
        Assert.False(storage.Exists(item.FilePath));

        Assert.True(vm.UndoRemove());
        Assert.True(vm.HasItems);
        Assert.True(storage.Exists(item.FilePath));
    }

    [Fact]
    public void SetTriggerMode_PersistsSettingsAndRaisesConfigChangedEvent()
    {
        var settingsStore = new FakeSettingsStore(new AppSettings(TriggerMode: TopEdgeTriggerMode.ShortDwell));
        var vm = new ClotheslineViewModel(
            new FakeStorage(),
            new FakeClipboard(),
            new FakeCapture(),
            new FakeMonitorService(),
            new FakeOcrService("ok"),
            new NullLogger(),
            settingsStore: settingsStore);

        TopEdgeTriggerConfig? raised = null;
        vm.TriggerConfigChanged += (_, cfg) => raised = cfg;

        vm.SetTriggerMode(TopEdgeTriggerMode.EdgePush);

        Assert.True(vm.IsEdgePushMode);
        Assert.Equal(TopEdgeTriggerMode.EdgePush, raised?.Mode);
        Assert.Equal(TopEdgeTriggerMode.EdgePush, settingsStore.Current.TriggerMode);
    }

    [Fact]
    public void RegionCapture_AutoCopiesToClipboardAndPersistsManifest()
    {
        var clipboard = new FakeClipboard();
        var manifest = new FakeManifestStore();
        var folderWatcher = new FakeFolderWatcher();

        var vm = new ClotheslineViewModel(
            new FakeStorage(),
            clipboard,
            new FakeCapture(),
            new FakeMonitorService(),
            new FakeOcrService("Hello Dryline"),
            new NullLogger(),
            manifestStore: manifest,
            folderWatcher: folderWatcher);

        vm.ApplySettings(vm.Settings with { SourcesConfigured = true, WatchScreenshotsFolder = true,
            ScreenshotsFolder = Path.GetTempPath() });
        vm.IngestCapturedImage(new CapturedImage([7, 8], 500, 300, "CAP_HASH"), CaptureSource.RegionCapture);

        Assert.Equal(1, clipboard.CopyCallCount);
        Assert.Single(manifest.Saved);

        // Folder watcher discovering an image with same hash deduplicates cleanly
        folderWatcher.Emit(new CapturedImage([7, 8], 500, 300, "CAP_HASH"));
        Assert.Single(vm.Items);
    }

    [Fact]
    public void SearchOverlay_FiltersByOcrAndClearsWhenClosed()
    {
        var manifest = new FakeManifestStore(
        [
            new DrylineItem("a", "C:\\a.png", "HA", 400, 300, DateTimeOffset.UtcNow, CaptureSource.Clipboard, false, "会议纪要 2026", true),
            new DrylineItem("b", "C:\\b.png", "HB", 400, 300, DateTimeOffset.UtcNow, CaptureSource.Clipboard, false, "Design spec", true)
        ]);

        var vm = new ClotheslineViewModel(
            new FakeStorage(),
            new FakeClipboard(),
            new FakeCapture(),
            new FakeMonitorService(),
            new FakeOcrService(string.Empty),
            new NullLogger(),
            manifestStore: manifest);

        vm.LoadPersistedItems();
        Assert.Equal(2, vm.Items.Count);

        vm.IsSearchOpen = true;
        vm.SearchQuery = "会议纪要";
        Assert.Single(vm.Items);
        Assert.Equal("a", vm.Items[0].Id);

        vm.IsSearchOpen = false;
        Assert.Equal(string.Empty, vm.SearchQuery);
        Assert.Equal(2, vm.Items.Count);
    }

    [Fact]
    public void MultiSelect_SupportsCtrlToggleShiftRangeBatchRemoveAndSingleUndo()
    {
        var manifest = new FakeManifestStore(
        [
            new DrylineItem("a", "C:\\a.png", "HA", 400, 300, DateTimeOffset.UtcNow, CaptureSource.Clipboard),
            new DrylineItem("b", "C:\\b.png", "HB", 400, 300, DateTimeOffset.UtcNow, CaptureSource.Clipboard),
            new DrylineItem("c", "C:\\c.png", "HC", 400, 300, DateTimeOffset.UtcNow, CaptureSource.Clipboard)
        ]);

        var storage = new FakeStorage();
        var vm = new ClotheslineViewModel(
            storage,
            new FakeClipboard(),
            new FakeCapture(),
            new FakeMonitorService(),
            new FakeOcrService(string.Empty),
            new NullLogger(),
            manifestStore: manifest);

        vm.LoadPersistedItems();
        storage.SeedExisting("C:\\a.png", [1, 2]);
        storage.SeedExisting("C:\\b.png", [3, 4]);
        storage.SeedExisting("C:\\c.png", [5, 6]);

        vm.ToggleSelection("a", ctrlPressed: true, shiftPressed: false);
        vm.ToggleSelection("c", ctrlPressed: false, shiftPressed: true);
        Assert.Equal(3, vm.SelectedCount);
        Assert.Equal(new[] { "a", "b", "c" }, vm.GetDragIdsFor("b"));

        // Ctrl-click deselects middle item
        vm.ToggleSelection("b", ctrlPressed: true, shiftPressed: false);
        Assert.Equal(2, vm.SelectedCount);

        var removedCount = vm.RemoveItems(vm.GetDragIdsFor("a"));
        Assert.Equal(2, removedCount);
        Assert.Equal(2, storage.RecycledPaths.Count);
        Assert.Single(vm.Items);
        Assert.Equal("b", vm.Items[0].Id);

        Assert.True(vm.UndoRemove());
        Assert.Equal(3, vm.Items.Count);
        Assert.True(storage.Exists("C:\\a.png"));
        Assert.True(storage.Exists("C:\\c.png"));
    }

    [Fact]
    public void BatchUndo_RestoresMoreThan24ImagesAndCanBeRetriedAfterAWriteFailure()
    {
        var storage = new FakeStorage();
        var manifest = new FakeManifestStore();
        var vm = new ClotheslineViewModel(
            storage, new FakeClipboard(), new FakeCapture(), new FakeMonitorService(),
            new FakeOcrService(string.Empty), new NullLogger(), maxUnpinnedItems: 60, manifestStore: manifest);
        var images = Enumerable.Range(1, 25)
            .Select(number => Assert.IsType<DrylineItem>(vm.IngestCapturedImage(
                new CapturedImage([(byte)number], 640, 480, $"hash-{number}"), CaptureSource.Clipboard)))
            .ToArray();

        Assert.Equal(25, vm.RemoveItems(images.Select(image => image.Id)));
        Assert.All(images, image => Assert.False(storage.Exists(image.FilePath)));

        storage.BlockedRestorePath = images[12].FilePath;
        Assert.False(vm.UndoRemove());
        Assert.True(vm.CanUndo);
        Assert.Empty(vm.Items);
        Assert.Empty(manifest.Saved);

        storage.BlockedRestorePath = null;
        Assert.True(vm.UndoRemove());
        Assert.False(vm.CanUndo);
        Assert.Equal(images.Select(image => image.Id), vm.Items.Select(item => item.Id));
        Assert.Equal(images.Select(image => image.Id), manifest.Saved.Select(item => item.Id));
        for (var index = 0; index < images.Length; index++)
        {
            Assert.Equal(new[] { (byte)(index + 1) }, storage.TryReadBytes(images[index].FilePath));
        }
    }

    [Fact]
    public void ApplySettings_UpdatesStartupServiceTriggerConfigAndCapacity()
    {
        var startup = new FakeStartupService();
        var settingsStore = new FakeSettingsStore(new AppSettings());
        var vm = new ClotheslineViewModel(
            new FakeStorage(),
            new FakeClipboard(),
            new FakeCapture(),
            new FakeMonitorService(),
            new FakeOcrService(string.Empty),
            new NullLogger(),
            settingsStore: settingsStore,
            startupService: startup);

        vm.ApplySettings(new AppSettings(
            TriggerMode: TopEdgeTriggerMode.ShortDwell,
            DwellDelayMs: 140,
            LaunchAtStartup: true,
            CaptureHotKey: new HotKeyBinding(HotKeyModifiers.None, 0x70)));

        Assert.True(startup.Enabled);
        Assert.Equal(140, vm.TriggerConfig.DwellDelayMs);
        Assert.Equal("F1", vm.Settings.EffectiveCaptureHotKey.ToDisplayString());
    }

    [Fact]
    public void DrylineItemViewModel_SizesPhotosProportionallyWithoutLetterboxOrPillarbox()
    {
        var wide = new DrylineItemViewModel(new DrylineItem("w", "C:\\w.png", "HW", 2560, 1600, DateTimeOffset.UtcNow, CaptureSource.RegionCapture));
        Assert.Equal(186, wide.PreferredPhotoWidth);
        Assert.Equal(116, wide.PreferredPhotoHeight);

        var portrait = new DrylineItemViewModel(new DrylineItem("p", "C:\\p.png", "HP", 226, 410, DateTimeOffset.UtcNow, CaptureSource.RegionCapture));
        Assert.Equal(64, portrait.PreferredPhotoWidth);
        Assert.Equal(116, portrait.PreferredPhotoHeight);

        var strip = new DrylineItemViewModel(new DrylineItem("s", "C:\\s.png", "HS", 1000, 200, DateTimeOffset.UtcNow, CaptureSource.RegionCapture));
        Assert.Equal(204, strip.PreferredPhotoWidth);
        Assert.Equal(41, strip.PreferredPhotoHeight);
    }

    [Fact]
    public void ClearLocalHistory_ClearsPinnedItemsManifestFilesAndRaisesEvent()
    {
        var storage = new FakeStorage();
        var manifest = new FakeManifestStore();
        var vm = new ClotheslineViewModel(
            storage, new FakeClipboard(), new FakeCapture(), new FakeMonitorService(),
            new FakeOcrService("secret text"), new NullLogger(), manifestStore: manifest);
        var clearedEventCount = 0;
        vm.LocalHistoryCleared += (_, _) => clearedEventCount++;

        var first = vm.IngestCapturedImage(new CapturedImage([1, 2], 100, 100, "H1"), CaptureSource.RegionCapture)!;
        vm.TogglePin(first.Id);
        vm.IngestCapturedImage(new CapturedImage([3, 4], 100, 100, "H2"), CaptureSource.RegionCapture);

        Assert.True(vm.ClearLocalHistory(out var remaining));
        Assert.Equal(0, remaining);
        Assert.Equal(1, clearedEventCount);
        Assert.Empty(vm.Items);
        Assert.Empty(manifest.Saved);
        Assert.False(vm.HasItems);
        Assert.False(vm.CanUndo);
        Assert.False(storage.Exists(first.FilePath));
    }

    [Fact]
    public void AutoCopyFailure_RaisesAutoCopyFailedEvent()
    {
        var clipboard = new FakeClipboard { CopyResult = false };
        var vm = new ClotheslineViewModel(
            new FakeStorage(), clipboard, new FakeCapture(), new FakeMonitorService(),
            new FakeOcrService(string.Empty), new NullLogger());
        var failedCount = 0;
        vm.AutoCopyFailed += (_, _) => failedCount++;

        var item = vm.IngestCapturedImage(new CapturedImage([1, 2, 3], 64, 64, "H_FAIL"), CaptureSource.RegionCapture);

        Assert.NotNull(item);
        Assert.Single(vm.Items);
        Assert.Equal(1, failedCount);
    }

    private sealed class FakeStartupService : IStartupService
    {
        public bool Enabled { get; private set; }
        public bool IsEnabled() => Enabled;
        public bool SetEnabled(bool enabled)
        {
            Enabled = enabled;
            return true;
        }
    }

    private sealed class FakeStorage : IItemStorage
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public List<string> SavedPaths { get; } = new();
        public List<string> RecycledPaths { get; } = new();
        public string? BlockedRestorePath { get; set; }
        public string RootDirectory => "mem://items";

        public void SeedExisting(string path, byte[] bytes) => _files[path] = bytes;

        public string SavePng(string id, byte[] pngBytes)
        {
            var p = $"mem://items/{id}.png";
            _files[p] = pngBytes;
            SavedPaths.Add(p);
            return p;
        }

        public void DeleteIfExists(string filePath)
        {
            _files.Remove(filePath);
            SavedPaths.Remove(filePath);
        }

        public bool MoveToRecycleBin(IReadOnlyList<string> filePaths)
        {
            foreach (var path in filePaths)
            {
                if (_files.Remove(path))
                {
                    RecycledPaths.Add(path);
                }
            }
            return true;
        }

        public byte[]? TryReadBytes(string filePath) =>
            _files.TryGetValue(filePath, out var bytes) ? bytes : null;

        public void RestorePng(string filePath, byte[] pngBytes)
        {
            if (filePath != BlockedRestorePath)
            {
                _files[filePath] = pngBytes;
            }
        }

        public bool Exists(string filePath) =>
            !string.IsNullOrWhiteSpace(filePath) && _files.ContainsKey(filePath);

        public int ClearManagedFiles()
        {
            _files.Clear();
            return 0;
        }
    }

    private sealed class FakeClipboard : IClipboardImageService
    {
        public bool CopyResult { get; set; } = true;
        public int CopyCallCount { get; private set; }
        public event EventHandler<CapturedImage>? ImageCaptured;
        public void Start() { }
        public void Stop() { }
        public bool TryCopyImage(string filePath, string contentHash)
        {
            CopyCallCount++;
            return CopyResult;
        }
        public bool TryCopyText(string text) => true;
        public void Dispose() { }
        public void Emit(CapturedImage img) => ImageCaptured?.Invoke(this, img);
    }

    private sealed class FakeCapture : IScreenCaptureService
    {
        public CapturedImage CaptureRect(PixelRect rect) => new([9, 9], rect.Width, rect.Height, "CAP");
        public CapturedImage CaptureMonitor(MonitorInfo monitor) => CaptureRect(monitor.Bounds);
    }

    private sealed class FakeMonitorService : IMonitorService
    {
        private readonly MonitorInfo _m = new("D1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1, 1, true);
        public IReadOnlyList<MonitorInfo> GetMonitors() => [_m];
        public MonitorInfo? GetMonitorContaining(PixelPoint point) => _m;
        public MonitorInfo? GetPrimaryMonitor() => _m;
        public PixelPoint GetCursorPosition() => new(100, 100);
    }

    private sealed class FakeOcrService(string text) : IOcrService
    {
        public IReadOnlyList<string> GetAvailableLanguages() => ["en-US"];
        public Task<OcrResult> RecognizePngAsync(byte[] pngBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OcrResult(true, text, "en-US", 12));
    }

    private sealed class FakeSettingsStore(AppSettings initial) : ISettingsStore
    {
        public AppSettings Current { get; private set; } = initial;
        public AppSettings Load() => Current;
        public void Save(AppSettings settings) => Current = settings;
    }

    private sealed class FakeManifestStore(IReadOnlyList<DrylineItem>? initial = null) : IManifestStore
    {
        public IReadOnlyList<DrylineItem> Saved { get; private set; } = initial ?? Array.Empty<DrylineItem>();
        public IReadOnlyList<DrylineItem> LoadItems() => Saved;
        public void SaveItems(IReadOnlyList<DrylineItem> items) => Saved = items.ToArray();
    }

    private sealed class FakeFolderWatcher : IScreenshotFolderWatcher
    {
        public event EventHandler<CapturedImage>? ImageDiscovered;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void Emit(CapturedImage img) => ImageDiscovered?.Invoke(this, img);
    }

    private sealed class NullLogger : IAppLogger
    {
        public string LogFilePath => "mem://log";
        public void Info(string category, string message) { }
        public void Warn(string category, string message) { }
        public void Error(string category, string message, Exception? exception = null) { }
    }
}
