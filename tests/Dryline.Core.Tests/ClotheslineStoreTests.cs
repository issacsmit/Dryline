using Dryline.Core.Collections;
using Dryline.Core.Models;
using Dryline.Core.Text;
using Xunit;

namespace Dryline.Core.Tests;

public sealed class ClotheslineStoreTests
{
    [Fact]
    public void Pin_KeepsItemLeftOfUnpinnedAndProtectsFromEviction()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 2);
        var a = MakeItem("a", "HASH_A");
        var b = MakeItem("b", "HASH_B");
        var c = MakeItem("c", "HASH_C");
        var d = MakeItem("d", "HASH_D");

        store.Add(a);
        store.TogglePin("a", out _);
        store.Add(b);
        store.Add(c);
        var addD = store.Add(d);

        Assert.Single(addD.EvictedItems);
        Assert.Equal("b", addD.EvictedItems[0].Id);
        Assert.Equal(new[] { "a", "c", "d" }, store.Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void Add_DeduplicatesByContentHashAndBumpsUnpinnedToRightmostEnd()
    {
        var store = new ClotheslineStore(maxUnpinnedItems: 5);
        store.Add(MakeItem("a", "HASH_A"));
        store.Add(MakeItem("b", "HASH_B"));

        var dup = store.Add(MakeItem("a2", "HASH_A") with { Source = CaptureSource.Clipboard });
        Assert.True(dup.WasDeduplicated);
        Assert.Equal(2, store.Items.Count);
        Assert.Equal(new[] { "b", "a" }, store.Items.Select(i => i.Id).ToArray());
    }

    [Fact]
    public void PinnedRepeatDoesNotMergeAnEarlierExternalCardOnLoadOrUndo()
    {
        var store = new ClotheslineStore();
        var first = MakeItem("external", "hash") with { Source = CaptureSource.Clipboard };
        var repeat = MakeItem("repeat", "hash") with { IsPinned = true, CreatedAtUtc = first.CreatedAtUtc.AddSeconds(1) };
        store.Hydrate([repeat, first]);
        Assert.Equal(2, store.Items.Count);
        Assert.True(store.Remove(first.Id, out _));
        Assert.True(store.TryUndo(out _));
        Assert.Equal(new[] { repeat.Id, first.Id }, store.Items.Select(i => i.Id));
    }

    [Fact]
    public void RemoveAndUndo_RestoresItem()
    {
        var store = new ClotheslineStore();
        store.Add(MakeItem("a", "HASH_A"));

        Assert.True(store.Remove("a", out var removed));
        Assert.Equal("a", removed?.Id);
        Assert.Empty(store.Items);
        Assert.True(store.CanUndo);

        Assert.True(store.TryUndo(out var restored));
        Assert.Equal("a", restored?.Id);
        Assert.Single(store.Items);
    }

    [Fact]
    public void Search_MatchesOcrTextCaseInsensitively()
    {
        var store = new ClotheslineStore();
        store.Add(MakeItem("a", "HASH_A"));
        store.Add(MakeItem("b", "HASH_B"));
        store.UpdateOcrText("a", "Invoice #4821 Total 199", out _);
        store.UpdateOcrText("b", "截图工具设计草图", out _);

        Assert.Single(store.Search("invoice"));
        Assert.Single(store.Search("设计草图"));
        Assert.Equal(2, store.Search(" ").Count);
    }

    [Fact]
    public void OcrTextNormalizer_CollapsesCjkSpacesButPreservesLatinWordSpaces()
    {
        Assert.Equal("截图工具 2026 OCR Test", OcrTextNormalizer.Normalize("截 图 工 具 2026 OCR Test"));
    }

    [Fact]
    public void ClearAll_RemovesPinnedUnpinnedAndUndoHistory()
    {
        var store = new ClotheslineStore();
        store.Add(MakeItem("a", "HASH_A"));
        store.TogglePin("a", out _);
        store.Add(MakeItem("b", "HASH_B"));
        store.Add(MakeItem("c", "HASH_C"));
        store.Remove("c", out _);
        Assert.True(store.CanUndo);

        var cleared = store.ClearAll();

        Assert.Equal(2, cleared.Count);
        Assert.Empty(store.Items);
        Assert.Equal(0, store.PinnedCount);
        Assert.Equal(0, store.UnpinnedCount);
        Assert.False(store.CanUndo);
    }

    private static DrylineItem MakeItem(string id, string hash) =>
        new(id, $"C:\\items\\{id}.png", hash, 800, 600, DateTimeOffset.UtcNow, CaptureSource.RegionCapture);
}
