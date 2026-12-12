using System.Diagnostics;
using Dryline.Core.Collections;
using Dryline.Core.Models;
using Xunit;

namespace Dryline.Robustness.Tests;

/// <summary>
/// 容量、去重、撤销和大规模历史加载的回归测试。
/// </summary>
public sealed class StoreRobustnessTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public StoreRobustnessTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    // ---------- 容量不变量 ----------

    [Fact]
    public void Unpinning_ReportsTheOldestEvictionWhenAtCapacity()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 3);
        store.Add(ItemFactory.Item("a"));
        store.Add(ItemFactory.Item("b"));
        store.Add(ItemFactory.Item("c"));
        store.Add(ItemFactory.Item("p1", pinned: true));
        store.Add(ItemFactory.Item("p2", pinned: true));

        Assert.Equal(3, store.UnpinnedCount);

        Assert.True(store.TogglePin("p1", out var updated, out var evicted));
        Assert.NotNull(updated);
        Assert.False(updated!.IsPinned);

        Assert.Equal(3, store.UnpinnedCount);
        Assert.Equal("a", Assert.Single(evicted).Id);
        Assert.Equal(new[] { "p2", "b", "c", "p1" }, store.Items.Select(item => item.Id));
    }

    [Fact]
    public void UndoRestore_WhenFull_KeepsNewerImagesAndAllowsRetry()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 2);
        store.Add(ItemFactory.Item("a"));
        store.Add(ItemFactory.Item("b"));
        store.RemoveMany(new[] { "a", "b" });
        Assert.Equal(0, store.UnpinnedCount);

        store.Add(ItemFactory.Item("c"));
        store.Add(ItemFactory.Item("d"));
        Assert.Equal(2, store.UnpinnedCount);

        Assert.False(store.TryUndoBatch(out _));
        Assert.True(store.CanUndo);
        Assert.Equal(new[] { "c", "d" }, store.Items.Select(item => item.Id));
        store.SetMaxUnpinnedItems(4);
        Assert.True(store.TryUndoBatch(out var restored));
        Assert.Equal(2, restored.Count);
        Assert.Equal(new[] { "a", "b", "c", "d" }, store.Items.Select(item => item.Id));
    }

    [Fact]
    public void Pinned_Items_AreNeverEvicted()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 1);
        store.Add(ItemFactory.Item("p1", pinned: true));
        store.Add(ItemFactory.Item("p2", pinned: true));
        store.Add(ItemFactory.Item("u1"));
        store.Add(ItemFactory.Item("u2"));

        Assert.Equal(2, store.PinnedCount);
        Assert.Equal(1, store.UnpinnedCount);
        Assert.Contains(store.Items, i => i.Id == "p1");
        Assert.Contains(store.Items, i => i.Id == "p2");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    [InlineData(int.MinValue, false)]
    [InlineData(1, false)]
    [InlineData(200, false)]
    [InlineData(201, false)]
    [InlineData(int.MaxValue, false)]
    public void Capacity_IsNormalized(int input, bool expectUnlimited)
    {
        var store = new ClotheslineStore(input);
        Assert.Equal(expectUnlimited, store.IsUnlimitedCapacity);
        if (!expectUnlimited)
        {
            Assert.InRange(store.MaxUnpinnedItems, 1, 200);
        }
    }

    [Fact]
    public void NegativeCapacity_UsesTheDefaultLimit()
    {
        // 期望：负数容量应被拒绝或夹取到最小值，而不是被解释为"无限"。
        var store = new ClotheslineStore(-5);
        Assert.Equal(new AppSettings().MaxUnpinnedItems, store.MaxUnpinnedItems);
    }

    // ---------- 标识与去重 ----------

    [Fact]
    public void Hydrate_KeepsOnlyTheFirstDuplicateId()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 10);
        store.Hydrate(new[]
        {
            ItemFactory.Item("same-id", hash: "H1"),
            ItemFactory.Item("same-id", hash: "H2")
        });

        // 期望：Hydrate 应按 Id 去重，避免后续 Remove/TogglePin/Undo 出现歧义。
        Assert.Equal("same-id", Assert.Single(store.Items).Id);

        // 后果：按 Id 操作只能命中第一条。
        Assert.True(store.Remove("same-id", out var removed));
        Assert.NotNull(removed);
        Assert.Equal("H1", removed!.ContentHash);
        Assert.Empty(store.Items);
    }

    [Fact]
    public void Hydrate_DeduplicatesByContentHash()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 10);
        store.Hydrate(new[]
        {
            ItemFactory.Item("a", hash: "SAME"),
            ItemFactory.Item("b", hash: "SAME")
        });

        Assert.Single(store.Items);
        Assert.Equal("a", store.Items[0].Id);
    }

    [Fact]
    public void Add_NullItem_ThrowsArgumentNullException()
    {
        var store = new ClotheslineStore();
        // 期望：应抛出 ArgumentNullException 之类的明确参数异常。
        Assert.Throws<ArgumentNullException>(() => store.Add(null!));
    }

    [Fact]
    public void Search_NullFilePath_IsIgnored()
    {
        var store = new ClotheslineStore();
        store.Hydrate(new[] { ItemFactory.WithNullFilePath("a") });

        // 期望：搜索应跳过无效路径而不是崩溃。
        Assert.Empty(store.Search("a"));
    }

    [Fact]
    public void Search_EmptyQuery_ReturnsAll()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a"));
        store.Add(ItemFactory.Item("b"));

        Assert.Equal(2, store.Search(null).Count);
        Assert.Equal(2, store.Search("   ").Count);
    }

    [Fact]
    public void Add_DuplicateHash_ReturnsExistingAndKeepsPinnedPosition()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a", hash: "H1"));
        store.Add(ItemFactory.Item("b", hash: "H2"));
        store.TogglePin("a", out _);

        var result = store.Add(ItemFactory.Item("dup", hash: "H1"));

        Assert.True(result.WasDeduplicated);
        Assert.Equal("a", result.Item.Id);
        Assert.Equal(2, store.Items.Count);
    }

    // ---------- 撤销栈 ----------

    [Fact]
    public void UndoHistory_KeepsTheMostRecent24Actions()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 10);
        for (var i = 0; i < 5000; i++)
        {
            store.Add(ItemFactory.Item($"id{i}"));
            store.Remove($"id{i}", out _);
        }

        store.SetMaxUnpinnedItems(0);
        for (var i = 4999; i >= 4976; i--)
        {
            Assert.True(store.TryUndo(out var item));
            Assert.Equal($"id{i}", item!.Id);
        }
        Assert.False(store.CanUndo);
    }

    [Fact]
    public void Undo_OfPinToggle_AfterItemRemoved_IsSkipped()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a"));
        store.TogglePin("a", out _);
        store.Remove("a", out _);

        // 撤销栈顶是 Remove，撤销后恢复 a；再撤销应跳过已失效的固定动作。
        Assert.True(store.TryUndoBatch(out var restored));
        Assert.Single(restored);
        Assert.True(store.TryUndoBatch(out var pinReverted));
        Assert.Single(pinReverted);
    }

    [Fact]
    public void Undo_WhenNothingToUndo_ReturnsFalse()
    {
        var store = new ClotheslineStore();
        Assert.False(store.TryUndoBatch(out var items));
        Assert.Empty(items);
        Assert.False(store.CanUndo);
    }

    [Fact]
    public void RemoveMany_WithDuplicateAndUnknownIds_RemovesOnce()
    {
        var store = new ClotheslineStore();
        store.Add(ItemFactory.Item("a"));
        store.Add(ItemFactory.Item("b"));

        var removed = store.RemoveMany(new[] { "a", "a", "zzz" });

        Assert.Single(removed);
        Assert.Single(store.Items);
    }

    // ---------- 性能 ----------

    [Fact]
    public void Hydrate_LargeHistoryRetainsDistinctEntries()
    {
        // 记录耗时供比较。单次计时比值容易受 GC、JIT 和同时运行的测试影响。
        MeasureHydrate(1_000);
        var small = MeasureHydrate(5_000);
        var large = MeasureHydrate(10_000);
        _output.WriteLine($"Hydrate 5000 项: {small:F2}ms, 10000 项: {large:F2}ms");

        static double MeasureHydrate(int count)
        {
            var store = new ClotheslineStore(maxUnpinnedItems: 0);
            var items = Enumerable.Range(0, count)
                .Select(i => ItemFactory.Item($"id{i}"))
                .ToArray();

            var sw = Stopwatch.StartNew();
            store.Hydrate(items.Concat(items));
            sw.Stop();
            Assert.Equal(count, store.Items.Count);
            Assert.Equal(items, store.Items);
            return sw.Elapsed.TotalMilliseconds;
        }
    }

    [Fact]
    public void LoweringCapacity_FromUnlimited_EvictsExactlyTheOldestRange()
    {
        MeasureTrim(1_000);
        var small = MeasureTrim(5_000);
        var large = MeasureTrim(10_000);
        _output.WriteLine($"下调容量 5000 项: {small:F2}ms, 10000 项: {large:F2}ms");

        static double MeasureTrim(int count)
        {
            var store = new ClotheslineStore(maxUnpinnedItems: 0); // unlimited
            store.Hydrate(Enumerable.Range(0, count).Select(i => ItemFactory.Item($"id{i}")).ToArray());

            var sw = Stopwatch.StartNew();
            var evicted = store.SetMaxUnpinnedItems(6);
            sw.Stop();

            Assert.Equal(count - 6, evicted.Count);
            Assert.Equal(6, store.UnpinnedCount);
            Assert.Equal(Enumerable.Range(0, count).Select(i => $"id{i}"),
                evicted.Concat(store.Items).Select(i => i.Id));
            return sw.Elapsed.TotalMilliseconds;
        }
    }
}
