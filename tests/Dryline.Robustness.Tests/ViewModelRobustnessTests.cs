using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.ViewModel;
using Xunit;

namespace Dryline.Robustness.Tests;

/// <summary>
/// ClotheslineViewModel 的健壮性测试：故障注入、状态一致性、撤销数据完整性、并发。
/// </summary>
public sealed class ViewModelRobustnessTests
{
    private static ClotheslineViewModel CreateVm(
        FaultyStorage? storage = null,
        RecordingClipboard? clipboard = null,
        ControllableOcr? ocr = null,
        IManifestStore? manifest = null,
        ISettingsStore? settings = null,
        IStartupService? startup = null,
        IScreenshotFolderWatcher? watcher = null,
        IAppLogger? logger = null,
        int maxUnpinned = 24) =>
        new(
            storage ?? new FaultyStorage(),
            clipboard ?? new RecordingClipboard(),
            new StubCapture(),
            new StubMonitorService(),
            ocr ?? new ControllableOcr(),
            logger ?? new CollectingLogger(),
            maxUnpinnedItems: maxUnpinned,
            settingsStore: settings,
            manifestStore: manifest,
            folderWatcher: watcher,
            startupService: startup);

    private static CapturedImage Image(string hash, int size = 8) =>
        new(new byte[size], 640, 480, hash);

    // ---------- 故障注入：存储 / 清单 ----------

    [Fact]
    public void Ingest_StorageSaveFailure_IsLoggedWithoutPublishingACard()
    {
        var storage = new FaultyStorage
        {
            SavePngHook = (_, _) => throw new IOException("磁盘已满")
        };
        var logger = new CollectingLogger();
        var vm = CreateVm(storage, logger: logger);
        Assert.Null(vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard));
        Assert.Empty(vm.Items);
        Assert.Contains(logger.Errors, e => e.Contains("IOException"));
    }

    [Fact]
    public void RemoveItem_ManifestSaveFailure_KeepsUiInSyncAndPreservesOriginal()
    {
        var storage = new FaultyStorage();
        var manifest = new ThrowingManifestStore();
        var vm = CreateVm(storage, manifest: manifest);

        vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);
        var id = vm.Items[0].Id;
        manifest.ThrowOnSave = true;

        Assert.False(vm.RemoveItem(id));
        Assert.Equal(id, Assert.Single(vm.Items).Id);
        Assert.Equal(1, vm.UnpinnedCount);
        Assert.True(storage.Exists(Assert.Single(manifest.Saved).FilePath));
        Assert.False(vm.CanUndo);
        Assert.False(vm.TogglePin(id));
        Assert.False(vm.Items[0].IsPinned);
        manifest.ThrowOnSave = false;
        Assert.True(vm.RemoveItem(id));
        manifest.ThrowOnSave = true;
        Assert.False(vm.UndoRemove());
        Assert.True(vm.CanUndo);
        Assert.Empty(vm.Items);
        manifest.ThrowOnSave = false;
        Assert.True(vm.UndoRemove());
        Assert.Equal(id, Assert.Single(manifest.Saved).Id);
    }

    [Fact]
    public void PullToBreak_StagingAndSnapshotFailureKeepTheWholeSelection()
    {
        var storage = new FaultyStorage();
        var manifest = new ThrowingManifestStore();
        var vm = CreateVm(storage, manifest: manifest);
        var warnings = 0;
        vm.StorageFailed += (_, _) => warnings++;
        for (var i = 0; i < 3; i++) vm.IngestCapturedImage(Image($"h{i}"), CaptureSource.RegionCapture);
        var ids = vm.Items.Select(i => i.Id).ToArray();
        storage.ReadHook = p => p == storage.SavedPaths[1] ? null : [1];
        Assert.Equal(0, vm.RemoveItems(ids));
        Assert.Empty(storage.RecycledPaths);
        storage.ReadHook = null;
        storage.RecycleHook = paths =>
        {
            storage.DeleteIfExists(paths[0]); // second file was locked after the first was staged
            return false;
        };
        Assert.Equal(0, vm.RemoveItems(ids));
        Assert.Equal(ids, vm.Items.Select(i => i.Id));
        Assert.Equal(ids, manifest.Saved.Select(i => i.Id));
        Assert.All(vm.Items, i => Assert.True(storage.Exists(i.FilePath)));
        Assert.False(vm.CanUndo);
        Assert.Equal(2, warnings);
        storage.RecycleHook = null;
        Assert.Equal(3, vm.RemoveItems(ids));
        Assert.True(vm.UndoRemove());
    }

    [Fact]
    public void UndoUnpinAtCapacity_RestoresBothThePinAndTheDisplacedImage()
    {
        var storage = new FaultyStorage();
        var manifest = new ThrowingManifestStore();
        var vm = CreateVm(storage, manifest: manifest, maxUnpinned: 6);
        var first = vm.IngestCapturedImage(Image("pinned"), CaptureSource.RegionCapture)!;
        Assert.True(vm.TogglePin(first.Id));
        for (var i = 0; i < 6; i++) vm.IngestCapturedImage(Image($"loose{i}"), CaptureSource.RegionCapture);
        var before = vm.Items.Select(i => i.Id).ToArray();
        var oldest = vm.Items[1];
        Assert.True(vm.TogglePin(first.Id));
        Assert.False(storage.Exists(oldest.FilePath));
        manifest.ThrowOnSave = true;
        Assert.False(vm.UndoRemove());
        Assert.Equal(6, vm.Items.Count);
        Assert.Equal(0, vm.PinnedCount);
        manifest.ThrowOnSave = false;
        Assert.True(vm.UndoRemove());
        Assert.Equal(before, vm.Items.Select(i => i.Id));
        Assert.True(vm.Items.First().IsPinned);
        Assert.True(storage.Exists(oldest.FilePath));
        Assert.Equal(before, manifest.Saved.Select(i => i.Id));
    }

    [Fact]
    public void Ingest_EvictionRecycleFailure_DoesNotInterruptRefresh()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage, maxUnpinned: 6); // Sanitize 会把容量夹到 6..60

        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            vm.IngestCapturedImage(Image($"H{i}"), CaptureSource.Clipboard);
            ids.Add(vm.Items[^1].Id);
        }

        storage.RecycleHook = _ => throw new IOException("回收站不可用");

        // 期望：新条目应正常上绳，淘汰失败应被记录而不是中断整条流程。
        Assert.NotNull(vm.IngestCapturedImage(Image("H_NEW"), CaptureSource.Clipboard));
        Assert.Equal(7, vm.UnpinnedCount);
        Assert.Equal(7, storage.SavedPaths.Count);
        Assert.Equal(ids[0], vm.Items[0].Id);
        Assert.Equal("H_NEW", vm.Items[^1].ContentHash);
        storage.RecycleHook = null;
        vm.IngestCapturedImage(Image("next"), CaptureSource.Clipboard);
        Assert.Equal(6, vm.UnpinnedCount);
        Assert.Equal(2, storage.RecycledPaths.Count);
    }

    [Fact]
    public void FailedSettingsWriteCannotApplyADestructiveCapacityChange()
    {
        var storage = new FaultyStorage();
        var settings = new ThrowingSettingsStore(new AppSettings(MaxUnpinnedItems: 24));
        var startup = new ThrowingStartupService();
        var vm = CreateVm(storage, settings: settings, startup: startup);
        for (var i = 0; i < 10; i++) vm.IngestCapturedImage(Image($"h{i}"), CaptureSource.Clipboard);
        settings.ThrowOnSave = true;
        Assert.False(vm.ApplySettings(vm.Settings with { MaxUnpinnedItems = 6, LaunchAtStartup = true }));

        Assert.Equal(24, vm.Settings.MaxUnpinnedItems);
        Assert.Equal(10, vm.UnpinnedCount);
        Assert.Empty(storage.RecycledPaths);
        Assert.False(startup.Enabled);
        settings.ThrowOnSave = false;
        Assert.True(vm.ApplySettings(vm.Settings with { MaxUnpinnedItems = 6 }));
        Assert.Equal(6, vm.UnpinnedCount);
        Assert.Equal(4, storage.RecycledPaths.Count);
    }

    [Fact]
    public void ApplySettings_StartupFailure_PreservesActualLaunchStateAndSavesOtherChanges()
    {
        var startup = new ThrowingStartupService { ThrowOnSet = true };
        var settingsStore = new ThrowingSettingsStore(new AppSettings());
        var vm = CreateVm(settings: settingsStore, startup: startup);
        var savesBefore = settingsStore.SaveCalls;

        vm.ApplySettings(new AppSettings(LaunchAtStartup: true, DwellDelayMs: 333));
        Assert.False(vm.Settings.LaunchAtStartup);
        Assert.False(settingsStore.Current.LaunchAtStartup);
        Assert.Equal(333, settingsStore.Current.DwellDelayMs);
        Assert.Equal(savesBefore + 1, settingsStore.SaveCalls);
    }

    [Fact]
    public void ApplySettings_RecycleFailure_DoesNotInterruptSaving()
    {
        var storage = new FaultyStorage();
        var settingsStore = new ThrowingSettingsStore(new AppSettings(MaxUnpinnedItems: 60));
        var vm = CreateVm(storage, settings: settingsStore);

        for (var i = 0; i < 10; i++)
        {
            vm.IngestCapturedImage(Image($"H{i}"), CaptureSource.Clipboard);
        }

        storage.RecycleHook = _ => throw new IOException("回收站不可用");
        var savesBefore = settingsStore.SaveCalls;

        vm.ApplySettings(new AppSettings(MaxUnpinnedItems: 6));
        Assert.Equal(savesBefore + 1, settingsStore.SaveCalls);
        Assert.Equal(6, settingsStore.Current.MaxUnpinnedItems);
        Assert.Equal(6, vm.Settings.MaxUnpinnedItems);
    }

    // ---------- 撤销与数据完整性 ----------

    [Fact]
    public void UndoHistory_KeepsTheMostRecent24RemovalActions()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage, maxUnpinned: 0); // 0 = 无限容量，避免淘汰干扰

        var ids = new List<string>();
        for (var i = 0; i < 25; i++)
        {
            vm.IngestCapturedImage(Image($"H{i}"), CaptureSource.Clipboard);
            ids.Add(vm.Items[^1].Id);
        }

        foreach (var id in ids)
        {
            Assert.True(vm.RemoveItem(id));
        }

        Assert.Empty(vm.Items);

        // 单次删除各占一个撤销动作。
        for (var i = 0; i < 24; i++)
        {
            Assert.True(vm.UndoRemove());
        }

        Assert.Equal(24, vm.Items.Count);

        Assert.False(vm.UndoRemove());
        Assert.Equal(24, vm.Items.Count);
    }

    [Fact]
    public void UndoSnapshot_RemainsAvailableAfterRepeatedRemovalAndUndo()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage);

        vm.IngestCapturedImage(Image("HA"), CaptureSource.Clipboard);
        vm.IngestCapturedImage(Image("HB"), CaptureSource.Clipboard);
        var aId = vm.Items[0].Id;
        var aPath = vm.Items[0].FilePath;

        for (var i = 0; i < 30; i++)
        {
            Assert.True(vm.RemoveItem(aId));
            Assert.True(vm.UndoRemove());
            Assert.True(storage.Exists(aPath));
        }
    }

    [Fact]
    public void UndoRemove_RestoresFileFromSnapshot()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage);

        vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);
        var id = vm.Items[0].Id;
        var path = vm.Items[0].FilePath;

        Assert.True(vm.RemoveItem(id));
        Assert.False(storage.Exists(path));
        Assert.True(vm.UndoRemove());
        Assert.True(storage.Exists(path));
    }

    [Fact]
    public void UndoRemove_ReturnsFalseWhenNothingToUndo()
    {
        var vm = CreateVm();
        Assert.False(vm.UndoRemove());
        Assert.False(vm.CanUndo);
    }

    [Fact]
    public void Ingest_DuplicateHash_RestoresMissingFile()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage);

        vm.IngestCapturedImage(Image("SAME"), CaptureSource.Clipboard);
        var firstPath = vm.Items[0].FilePath;
        storage.DeleteIfExists(firstPath); // 模拟文件被外部删除 / 回收站清理

        var item = vm.IngestCapturedImage(Image("SAME"), CaptureSource.Clipboard);
        Assert.NotNull(item);

        // 期望：去重命中但文件已不存在时，应重新落盘。
        Assert.Equal(firstPath, item.FilePath);
        Assert.True(storage.Exists(item.FilePath));
        Assert.Equal(firstPath, Assert.Single(storage.RestoredPaths));
        Assert.Single(storage.SavedPaths);
    }

    // ---------- 选择与搜索 ----------

    [Fact]
    public void ClearSelection_ResetsAnchorAfterLastCtrlToggle()
    {
        var manifest = new ThrowingManifestStore
        {
            Saved =
            [
                ItemFactory.Item("a"),
                ItemFactory.Item("b"),
                ItemFactory.Item("c")
            ]
        };
        var vm = CreateVm(manifest: manifest);
        vm.LoadPersistedItems();

        // Ctrl+点击两次：选中 a 再取消选中 a。此时 _selectedIds 为空但 _selectionAnchorId 仍是 a。
        vm.ToggleSelection("a", ctrlPressed: true, shiftPressed: false);
        vm.ToggleSelection("a", ctrlPressed: true, shiftPressed: false);
        Assert.Equal(0, vm.SelectedCount);

        vm.ClearSelection();

        // 期望：清空选择后 Shift+点击应只选中单个条目。
        vm.ToggleSelection("c", ctrlPressed: false, shiftPressed: true);

        Assert.Equal(1, vm.SelectedCount);
        Assert.True(vm.Items[^1].IsSelected);
    }

    [Fact]
    public void SelectedCount_ExcludesItemsHiddenBySearch()
    {
        var manifest = new ThrowingManifestStore
        {
            Saved =
            [
                ItemFactory.Item("a", filePath: "mem://items/alpha.png"),
                ItemFactory.Item("b", filePath: "mem://items/beta.png")
            ]
        };
        var vm = CreateVm(manifest: manifest);
        vm.LoadPersistedItems();

        vm.ToggleSelection("a", ctrlPressed: false, shiftPressed: false);
        vm.IsSearchOpen = true;
        vm.SearchQuery = "beta";

        Assert.Single(vm.Items);
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public void Search_NullFilePath_IsIgnored()
    {
        var manifest = new ThrowingManifestStore
        {
            Saved = [ItemFactory.WithNullFilePath("a")]
        };
        var vm = CreateVm(manifest: manifest);
        vm.LoadPersistedItems();

        // 期望：搜索应跳过无效路径。
        vm.SearchQuery = "x";
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void RebuildVisibleItems_PreservesTransientUiState()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage);

        vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);
        vm.IngestCapturedImage(Image("H2"), CaptureSource.Clipboard);

        Assert.True(vm.CopyItem(vm.Items[0].Id));
        Assert.True(vm.Items[0].JustCopied);

        // 任意一次重建（例如固定另一个条目）都会整体替换 Items 集合。
        vm.TogglePin(vm.Items[1].Id);

        Assert.Equal("H1", Assert.Single(vm.Items, i => i.JustCopied).ContentHash);
    }

    [Fact]
    public void ToggleSelection_CtrlTogglesAndShiftSelectsRange()
    {
        var manifest = new ThrowingManifestStore
        {
            Saved = [ItemFactory.Item("a"), ItemFactory.Item("b"), ItemFactory.Item("c")]
        };
        var vm = CreateVm(manifest: manifest);
        vm.LoadPersistedItems();

        vm.ToggleSelection("a", ctrlPressed: true, shiftPressed: false);
        vm.ToggleSelection("c", ctrlPressed: false, shiftPressed: true);
        Assert.Equal(3, vm.SelectedCount);

        vm.ToggleSelection("b", ctrlPressed: true, shiftPressed: false);
        Assert.Equal(2, vm.SelectedCount);
    }

    // ---------- OCR 队列与并发 ----------

    [Fact]
    public async Task Ocr_IsSerializedAndSurvivesFailures()
    {
        var ocr = new ControllableOcr { Block = true };
        var vm = CreateVm(ocr: ocr);

        for (var i = 0; i < 5; i++)
        {
            vm.IngestCapturedImage(Image($"H{i}"), CaptureSource.Clipboard);
        }

        Assert.Equal(1, ocr.Calls);

        ocr.Release();
        await WaitForAsync(() => vm.Items.All(i => i.OcrCompleted));

        Assert.Equal(5, ocr.Calls);
        Assert.All(vm.Items, i => Assert.True(i.OcrCompleted));
    }

    [Fact]
    public async Task Ocr_Exception_DoesNotBlockQueue()
    {
        var ocr = new ControllableOcr { Throw = new InvalidOperationException("OCR 崩溃") };
        var logger = new CollectingLogger();
        var vm = CreateVm(ocr: ocr, logger: logger);

        vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);
        await WaitForAsync(() => logger.Errors.Any());

        ocr.Throw = null;
        ocr.Text = "recovered";
        vm.IngestCapturedImage(Image("H2"), CaptureSource.Clipboard);
        await WaitForAsync(() => vm.Items.Any(i => i.OcrText == "recovered"));

        Assert.Equal(2, ocr.Calls);
        Assert.Contains(logger.Errors, e => e.Contains("OCR"));
        Assert.Contains(vm.Items, i => i.OcrText == "recovered");
    }

    [Fact]
    public async Task Ocr_QueuedPayloads_AreReadOnlyWhenTheyReachTheFront()
    {
        var ocr = new ControllableOcr { Block = true };
        var storage = new FaultyStorage();
        // The simulated disk must not retain the input arrays itself.
        storage.SavePngHook = (id, _) =>
        {
            var path = $"mem://items/{id}.png";
            storage.SeedExisting(path, [42]);
            return path;
        };
        var reads = 0;
        storage.ReadHook = _ =>
        {
            Interlocked.Increment(ref reads);
            return [42];
        };
        var vm = CreateVm(storage, ocr: ocr, maxUnpinned: 0);
        var weak = Enumerable.Range(0, 30).Select(i => QueuePayload(vm, i)).ToArray();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.Equal(0, reads);
        Assert.All(weak.Skip(1), reference => Assert.False(reference.IsAlive));

        ocr.Release();
        await WaitForAsync(() => vm.Items.All(i => i.OcrCompleted));
        Assert.Equal(29, reads);
        Assert.Equal(30, ocr.Calls);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference QueuePayload(ClotheslineViewModel vm, int i)
        {
            var payload = Image($"H{i}", 1_000_000);
            vm.IngestCapturedImage(payload, CaptureSource.Clipboard);
            return new WeakReference(payload.PngBytes);
        }
    }

    [Fact]
    public async Task Ocr_Completion_IsPostedToTheCapturedContext()
    {
        var ocr = new ControllableOcr { Block = true };
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        ClotheslineViewModel vm;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            vm = CreateVm(ocr: ocr);
            vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        ocr.Release();
        await WaitForAsync(() => !context.Callbacks.IsEmpty);
        Assert.Null(Assert.Single(vm.Items).OcrText);
        while (context.Callbacks.TryDequeue(out var callback))
        {
            callback();
        }
        Assert.Equal("ocr", Assert.Single(vm.Items).OcrText);
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        public System.Collections.Concurrent.ConcurrentQueue<Action> Callbacks { get; } = new();
        public override void Post(SendOrPostCallback d, object? state) => Callbacks.Enqueue(() => d(state));
    }

    private static async Task WaitForAsync(Func<bool> completed)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!completed())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    // ---------- 其他 ----------

    [Fact]
    public void LoadPersistedItems_ManifestFailure_PreservesUnreadableIndex()
    {
        var manifest = new ThrowingManifestStore { ThrowOnLoad = true };
        var vm = CreateVm(manifest: manifest);

        vm.LoadPersistedItems();
        Assert.Empty(vm.Items);
        vm.IngestCapturedImage(Image("new"), CaptureSource.Clipboard);
        Assert.Single(vm.Items);
        Assert.Equal(0, manifest.SaveCalls);
    }

    [Fact]
    public void RemoveItem_UnknownId_ReturnsFalse()
    {
        var vm = CreateVm();
        Assert.False(vm.RemoveItem("nope"));
        Assert.Equal(0, vm.RemoveItems(new[] { "nope" }));
    }

    [Fact]
    public void GetFilePathsForIds_IgnoresUnknownIds()
    {
        var vm = CreateVm();
        vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);
        var id = vm.Items[0].Id;

        var paths = vm.GetFilePathsForIds(new[] { id, "ghost" });
        Assert.Single(paths);
    }

    [Fact]
    public void TogglePin_UnknownId_ReturnsFalse()
    {
        var vm = CreateVm();
        Assert.False(vm.TogglePin("nope"));
    }

    [Fact]
    public void RepeatedManualCapturesRemainIndependentAfterUndoAndReload()
    {
        var storage = new FaultyStorage();
        var manifest = new ThrowingManifestStore();
        var vm = CreateVm(storage, manifest: manifest);
        var a = vm.IngestCapturedImage(Image("same"), CaptureSource.RegionCapture)!;
        Assert.True(vm.TogglePin(a.Id));
        var b = vm.IngestCapturedImage(Image("same"), CaptureSource.RegionCapture)!;
        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.FilePath, b.FilePath);
        Assert.Equal(b.Id, vm.IngestCapturedImage(Image("same"), CaptureSource.ScreenshotFolder)!.Id);
        Assert.True(vm.RemoveItem(b.Id));
        Assert.True(storage.Exists(a.FilePath));
        Assert.Equal(a.Id, vm.IngestCapturedImage(Image("same"), CaptureSource.Clipboard)!.Id);
        Assert.True(vm.UndoRemove());
        Assert.True(storage.Exists(b.FilePath));
        var reloaded = CreateVm(storage, manifest: manifest);
        reloaded.LoadPersistedItems();
        Assert.Equal(new[] { a.Id, b.Id }, reloaded.Items.Select(i => i.Id));
    }

    [Fact]
    public void Ingest_SameHashTwice_KeepsSingleItem()
    {
        var vm = CreateVm();
        vm.IngestCapturedImage(Image("SAME"), CaptureSource.Clipboard);
        vm.IngestCapturedImage(Image("SAME"), CaptureSource.Clipboard);

        Assert.Single(vm.Items);
        Assert.Equal(1, vm.UnpinnedCount);
    }

    [Fact]
    public void ClipboardEvent_WithoutUiContext_IngestsInline()
    {
        var clipboard = new RecordingClipboard();
        var vm = CreateVm(clipboard: clipboard);

        clipboard.Emit(Image("before-opt-in"));
        Assert.Empty(vm.Items);
        Assert.True(vm.ApplySettings(vm.Settings with { SourcesConfigured = true, WatchClipboard = true }));
        clipboard.Emit(Image("H1"));

        Assert.Single(vm.Items);
        Assert.True(vm.ApplySettings(vm.Settings with { IntakePaused = true }));
        clipboard.Emit(Image("during-pause"));
        Assert.Single(vm.Items);
        Assert.True(vm.ApplySettings(vm.Settings with { IntakePaused = false }));
        clipboard.Emit(Image("after-resume"));
        Assert.Equal(2, vm.Items.Count);
    }

    [Fact]
    public void Ingest_EmptyPngBytes_IsRejected()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage);

        var item = vm.IngestCapturedImage(new CapturedImage(Array.Empty<byte>(), 0, 0, "EMPTY"), CaptureSource.Clipboard);

        // 期望：空字节 / 0x0 尺寸应被拒绝（会产生 0 字节文件与除零风险的缩略图）。
        Assert.Null(item);
        Assert.Empty(storage.SavedPaths);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void DrylineItemViewModel_HandlesZeroAndNegativeDimensions()
    {
        var zero = new DrylineItemViewModel(new DrylineItem("z", "p", "h", 0, 0, DateTimeOffset.UtcNow, CaptureSource.Clipboard));
        Assert.Equal(1.5, zero.AspectRatio);
        Assert.Equal(160.0, zero.PreferredPhotoWidth);
        Assert.Equal(116.0, zero.PreferredPhotoHeight);

        var negative = new DrylineItemViewModel(new DrylineItem("n", "p", "h", -100, -100, DateTimeOffset.UtcNow, CaptureSource.Clipboard));
        Assert.True(double.IsFinite(negative.PreferredPhotoWidth));
        Assert.True(double.IsFinite(negative.PreferredPhotoHeight));

        var huge = new DrylineItemViewModel(new DrylineItem("h", "p", "h", int.MaxValue, int.MaxValue, DateTimeOffset.UtcNow, CaptureSource.Clipboard));
        Assert.True(double.IsFinite(huge.PreferredPhotoWidth));
        Assert.InRange(huge.PreferredPhotoWidth, 38.0, 204.0);
    }
}
