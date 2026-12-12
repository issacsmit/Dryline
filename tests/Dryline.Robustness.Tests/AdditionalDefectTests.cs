using System.Collections.Specialized;
using Dryline.Core.Abstractions;
using Dryline.Core.Collections;
using Dryline.Core.Models;
using Dryline.Core.Text;
using Dryline.Core.Triggers;
using Dryline.ViewModel;
using Xunit;
using Xunit.Abstractions;

namespace Dryline.Robustness.Tests;

/// <summary>
/// 撤销、集合重入、选择状态、通知、数值溢出与文本规范化的回归测试。
/// </summary>
public sealed class AdditionalDefectTests
{
    private readonly ITestOutputHelper _output;

    public AdditionalDefectTests(ITestOutputHelper output) => _output = output;

    private static ClotheslineViewModel CreateVm(
        FaultyStorage? storage = null,
        ControllableOcr? ocr = null,
        IManifestStore? manifest = null,
        int maxUnpinned = 24) =>
        new(
            storage ?? new FaultyStorage(),
            new RecordingClipboard(),
            new StubCapture(),
            new StubMonitorService(),
            ocr ?? new ControllableOcr(),
            new CollectingLogger(),
            maxUnpinnedItems: maxUnpinned,
            manifestStore: manifest);

    private static CapturedImage Image(string hash, int size = 8) =>
        new(new byte[size], 640, 480, hash);

    // ================= Store：撤销语义 =================

    [Fact]
    public void Undo_SkipsContentThatHasAlreadyBeenRecaptured()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a", hash: "SAME"));
        store.Remove("a", out _);

        // 用户重新截取到完全相同的内容（新的 Id，相同的 ContentHash）。
        store.Add(ItemFactory.Item("b", hash: "SAME"));

        Assert.False(store.TryUndoBatch(out _));

        var hashes = store.Items.Select(i => i.ContentHash).ToArray();
        _output.WriteLine($"撤销后条目：{string.Join(", ", store.Items.Select(i => i.Id))}");

        // 期望：撤销应遵守与 Add/Hydrate 相同的哈希去重不变量。
        Assert.Equal("SAME", Assert.Single(hashes));
        Assert.Equal("b", Assert.Single(store.Items).Id);
    }

    [Fact]
    public void Undo_RestoresOriginalOrder()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a"));
        store.Add(ItemFactory.Item("b"));
        store.Add(ItemFactory.Item("c"));

        store.Remove("a", out _);
        Assert.True(store.TryUndoBatch(out _));

        var ids = store.Items.Select(i => i.Id).ToArray();
        _output.WriteLine($"原顺序 a,b,c；删除 a 再撤销后：{string.Join(",", ids)}");

        // 期望：撤销应恢复原始时间顺序。
        Assert.Equal(new[] { "a", "b", "c" }, ids);
    }

    [Fact]
    public void Add_EmptyContentHash_KeepsUnrelatedImages()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a", hash: string.Empty));
        store.Add(ItemFactory.Item("b", hash: string.Empty));

        // 期望：空哈希应被视为"未知"，不参与去重。
        Assert.Equal(new[] { "a", "b" }, store.Items.Select(item => item.Id));
    }

    [Fact]
    public void Hydrate_KeepsFirstDuplicateAndMergesPinnedState()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 10);
        store.Hydrate(new[]
        {
            ItemFactory.Item("a", hash: "SAME", pinned: false),
            ItemFactory.Item("b", hash: "SAME", pinned: true)
        });

        Assert.Single(store.Items);
        Assert.True(store.Items[0].IsPinned);
    }

    // ================= ViewModel：批量撤销与集合重入 =================

    [Fact]
    public void BatchRemove_Over24Items_UndoRestoresEveryImage()
    {
        var storage = new FaultyStorage();
        var vm = CreateVm(storage, maxUnpinned: 60);

        var ids = new List<string>();
        for (var i = 0; i < 25; i++)
        {
            vm.IngestCapturedImage(Image($"H{i}"), CaptureSource.Clipboard);
            ids.Add(vm.Items[^1].Id);
        }

        Assert.Equal(25, vm.RemoveItems(ids));
        Assert.Empty(vm.Items);

        // 期望：一次批量删除应被完整撤销。
        Assert.True(vm.UndoRemove());
        _output.WriteLine($"批量删除 25 项后撤销，恢复 {vm.Items.Count} 项");

        Assert.Equal(25, vm.Items.Count);
    }

    [Fact]
    public void RebuildVisibleItems_Reentrancy_AppliesLatestState()
    {
        var manifest = new ThrowingManifestStore
        {
            Saved = [ItemFactory.Item("a"), ItemFactory.Item("b")]
        };
        var vm = CreateVm(manifest: manifest);
        vm.LoadPersistedItems();

        var triggered = false;
        vm.Items.CollectionChanged += (_, e) =>
        {
            if (!triggered && e.Action == NotifyCollectionChangedAction.Reset)
            {
                triggered = true;
                // 模拟 UI 在集合重置回调中同步删除条目（真实场景：卡片动画/搜索联动）。
                vm.RemoveItem("a");
            }
        };

        vm.SearchQuery = " ";

        _output.WriteLine($"重建后 Items = [{string.Join(",", vm.Items.Select(i => i.Id))}]");

        Assert.True(triggered, "前置条件：重入回调应当被触发");
        Assert.Equal("b", Assert.Single(vm.Items).Id);
        Assert.False(vm.RemoveItem("a"));
    }

    [Fact]
    public void ToggleSelection_IgnoresUnknownId()
    {
        var vm = CreateVm();

        vm.ToggleSelection("does-not-exist", ctrlPressed: false, shiftPressed: false);

        // 期望：未知 Id 不应进入选择集合。
        Assert.Equal(0, vm.SelectedCount);
        Assert.False(vm.HasSelection);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void ShouldRevealOnTopEdge_ChangeIsNotified()
    {
        var vm = CreateVm();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.IngestCapturedImage(Image("H1"), CaptureSource.Clipboard);

        _output.WriteLine($"通知的属性：{string.Join(", ", changed)}");

        Assert.True(vm.ShouldRevealOnTopEdge);
        Assert.Contains(nameof(vm.ShouldRevealOnTopEdge), changed);
    }

    [Fact]
    public async Task Ocr_SkipsItemsRemovedWhileQueued()
    {
        var ocr = new ControllableOcr { Block = true };
        var vm = CreateVm(ocr: ocr);

        vm.IngestCapturedImage(Image("A"), CaptureSource.Clipboard);
        var b = vm.IngestCapturedImage(Image("B"), CaptureSource.Clipboard);

        Assert.NotNull(b);
        Assert.True(vm.RemoveItem(b.Id));

        ocr.Release();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!Assert.Single(vm.Items).OcrCompleted)
        {
            await Task.Delay(10, timeout.Token);
        }

        // 期望：已删除/已淘汰的条目不应继续消耗 OCR 资源。
        Assert.Equal(1, ocr.Calls);
    }

    [Fact]
    public void LoadPersistedItems_OverCapacity_PersistsTrimAndRecyclesOnlyOldestFile()
    {
        var storage = new FaultyStorage();
        var items = Enumerable.Range(0, 7).Select(i => ItemFactory.Item($"id{i}")).ToArray();
        foreach (var item in items)
        {
            storage.SeedExisting(item.FilePath, [1, 2, 3]);
        }

        var manifest = new ThrowingManifestStore { Saved = items };
        var vm = CreateVm(storage, manifest: manifest, maxUnpinned: 6);

        vm.LoadPersistedItems();

        _output.WriteLine($"清单 7 项、容量 6 -> 内存 {vm.Items.Count} 项，回收 {storage.RecycledPaths.Count} 个文件，清单保存 {manifest.SaveCalls} 次");

        Assert.Equal(6, vm.Items.Count);
        Assert.Equal(items[0].FilePath, Assert.Single(storage.RecycledPaths));
        Assert.Equal(items.Skip(1).Select(item => item.Id), manifest.Saved.Select(item => item.Id));
        Assert.True(manifest.SaveCalls > 0);
    }

    // ================= 触发器 / 几何溢出 =================

    [Fact]
    public void NotifyRetracted_TimeSpanMaxValueSaturates()
    {
        var engine = new TopEdgeTriggerEngine(new TopEdgeTriggerConfig(PostRetractCooldownMs: 350));

        var ex = Record.Exception(() => engine.NotifyRetracted(TimeSpan.MaxValue));

        _output.WriteLine($"NotifyRetracted(TimeSpan.MaxValue) -> {ex?.GetType().Name}: {ex?.Message}");
        Assert.Null(ex);
    }

    [Fact]
    public void HotKeyBinding_IsValid_RejectsOutOfRangeVirtualKey()
    {
        var binding = new HotKeyBinding(HotKeyModifiers.Control, uint.MaxValue);

        // 期望：超出 Win32 VK 范围的值应判为非法。
        Assert.False(binding.IsValid);
    }

    [Fact]
    public void HotKeyBinding_IsValid_RejectsModifierAsMainKey()
    {
        var binding = new HotKeyBinding(HotKeyModifiers.Control, 0x11); // VK_CONTROL

        // 期望：主键本身是修饰键的组合应判为非法。
        Assert.False(binding.IsValid);
    }

    [Fact]
    public void HotKeyBinding_IsValid_RejectsUnknownModifierBits()
    {
        var binding = new HotKeyBinding((HotKeyModifiers)0x8000, 0x41);

        Assert.False(binding.IsValid);
    }

    // ================= 文本规范化 =================

    [Fact]
    public void OcrTextNormalizer_CollapsesDoubleSpaceBetweenCjk()
    {
        var result = OcrTextNormalizer.Normalize("中  文");

        _output.WriteLine($"\"中  文\" -> \"{result}\"");
        Assert.Equal("中文", result);
        Assert.Equal("中\n文", OcrTextNormalizer.Normalize("中\n文"));
    }

    [Fact]
    public void OcrTextNormalizer_HandlesSurrogatePairCjk()
    {
        var input = "𠀀 𠀁"; // CJK 扩展 B（UTF-16 代理对）
        var result = OcrTextNormalizer.Normalize(input);

        _output.WriteLine($"代理对 CJK -> \"{result}\"（长度 {result.Length}）");
        Assert.Equal("𠀀𠀁", result);
    }

    [Fact]
    public void OcrTextNormalizer_CollapsesSingleSpaceBetweenBmpCjk()
    {
        Assert.Equal("中文", OcrTextNormalizer.Normalize("中 文"));
    }

    [Fact]
    public void OcrTextNormalizer_PreservesLatinWordSpaces()
    {
        Assert.Equal("hello world", OcrTextNormalizer.Normalize("hello world"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void OcrTextNormalizer_BlankInput_ReturnsEmpty(string? input)
    {
        Assert.Equal(string.Empty, OcrTextNormalizer.Normalize(input));
    }

    [Fact]
    public void OcrTextNormalizer_LoneSurrogate_DoesNotThrow()
    {
        var ex = Record.Exception(() => OcrTextNormalizer.Normalize("中\uD840 文"));

        Assert.Null(ex);
    }
}
