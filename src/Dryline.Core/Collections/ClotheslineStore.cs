using Dryline.Core.Models;

namespace Dryline.Core.Collections;

public sealed record AddItemResult(
    DrylineItem Item,
    bool WasDeduplicated,
    IReadOnlyList<DrylineItem> EvictedItems);

/// <summary>
/// Pinned items form a prefix. Loose items are chronological, newest at the right.
/// Undo positions are relative to each group so a changed pin count cannot split the groups.
/// </summary>
public sealed class ClotheslineStore
{
    private const int MaxUndoActions = 24;
    private readonly List<DrylineItem> _items = new();
    private readonly LinkedList<UndoAction> _history = new();
    private readonly Dictionary<string, List<DrylineItem>> _byHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DrylineItem> _byId = new(StringComparer.Ordinal);

    private sealed record UndoAction(IReadOnlyList<DrylineItem> Items, IReadOnlyList<int> Positions, bool IsPin = false);

    public ClotheslineStore(int maxUnpinnedItems = 24)
    {
        MaxUnpinnedItems = NormalizeCapacity(maxUnpinnedItems);
    }

    public int MaxUnpinnedItems { get; private set; }
    public bool IsUnlimitedCapacity => MaxUnpinnedItems == AppSettings.UnlimitedUnpinnedItems;
    public IReadOnlyList<DrylineItem> Items => _items;
    public int PinnedCount { get; private set; }
    public int UnpinnedCount => _items.Count - PinnedCount;
    public bool CanUndo => _history.Count > 0;

    public event Action<IReadOnlyList<DrylineItem>>? RemovalUndoDiscarded;

    public IReadOnlyList<DrylineItem> SetMaxUnpinnedItems(int maxUnpinnedItems)
    {
        MaxUnpinnedItems = NormalizeCapacity(maxUnpinnedItems);
        return TrimExcessUnpinned();
    }

    private static int NormalizeCapacity(int capacity) =>
        capacity < 0 ? new AppSettings().MaxUnpinnedItems : Math.Min(capacity, 200);

    public DrylineItem? FindByHash(string hash) =>
        !string.IsNullOrWhiteSpace(hash) && _byHash.TryGetValue(hash, out var matches) ? matches[^1] : null;

    // Each explicit shutter action is a separate file. Passive sources can echo
    // that same action through both the clipboard and a watched folder.
    public DrylineItem? FindDuplicate(CaptureSource source, string hash) =>
        source == CaptureSource.RegionCapture ? null : FindByHash(hash);

    // A newer manual capture may sort before its original after pinning.
    // It must not swallow the older card on restart or undo.
    private static bool IsEchoOf(DrylineItem item, DrylineItem other) =>
        item.Source != CaptureSource.RegionCapture &&
        (other.Source != CaptureSource.RegionCapture || other.CreatedAtUtc <= item.CreatedAtUtc);

    private bool CanRestore(DrylineItem item) =>
        !_byId.ContainsKey(item.Id) && (string.IsNullOrWhiteSpace(item.ContentHash) ||
            !_byHash.TryGetValue(item.ContentHash, out var matches) || !matches.Any(i => IsEchoOf(item, i)));

    public IReadOnlyList<DrylineItem> Hydrate(IEnumerable<DrylineItem> persistedItems)
    {
        ArgumentNullException.ThrowIfNull(persistedItems);
        var unique = new List<DrylineItem>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in persistedItems)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.FilePath))
            {
                continue;
            }

            var hasHash = !string.IsNullOrWhiteSpace(item.ContentHash);
            if (hasHash && hashes.TryGetValue(item.ContentHash, out var index) && IsEchoOf(item, unique[index]))
            {
                var first = unique[index];
                var useOcr = !first.OcrCompleted && item.OcrCompleted;
                unique[index] = first with
                {
                    IsPinned = first.IsPinned || item.IsPinned,
                    OcrCompleted = first.OcrCompleted || item.OcrCompleted,
                    OcrText = useOcr ? item.OcrText : first.OcrText
                };
                continue;
            }

            if (!ids.Add(item.Id))
            {
                continue;
            }
            if (hasHash && (item.Source != CaptureSource.RegionCapture || !hashes.ContainsKey(item.ContentHash)))
            {
                hashes[item.ContentHash] = unique.Count;
            }
            unique.Add(item);
        }

        ClearUndo();
        _items.Clear();
        _byHash.Clear();
        _byId.Clear();
        _items.AddRange(unique.Where(i => i.IsPinned));
        PinnedCount = _items.Count;
        _items.AddRange(unique.Where(i => !i.IsPinned));
        foreach (var item in _items)
        {
            Index(item);
        }
        return TrimExcessUnpinned();
    }

    public AddItemResult Add(DrylineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.FilePath);
        var existing = _byId.GetValueOrDefault(item.Id) ?? FindDuplicate(item.Source, item.ContentHash);
        if (existing is not null)
        {
            if (!existing.IsPinned && !ReferenceEquals(_items[^1], existing))
            {
                _items.Remove(existing);
                _items.Add(existing);
            }
            return new AddItemResult(existing, true, []);
        }

        InsertInOrder(item);
        return new AddItemResult(item, false, TrimExcessUnpinned());
    }

    public bool TogglePin(string id, out DrylineItem? updated) => TogglePin(id, out updated, out _);

    public bool TogglePin(string id, out DrylineItem? updated, out IReadOnlyList<DrylineItem> evicted,
        Func<IReadOnlyList<DrylineItem>, bool>? tryCommit = null)
    {
        var index = _items.FindIndex(i => i.Id == id);
        if (index < 0)
        {
            updated = null;
            evicted = [];
            return false;
        }

        var current = _items[index];
        var position = current.IsPinned ? index : index - PinnedCount;
        _items.RemoveAt(index);
        if (current.IsPinned)
        {
            PinnedCount--;
        }
        updated = current with { IsPinned = !current.IsPinned };
        InsertInOrder(updated);
        evicted = TrimExcessUnpinned();
        if (tryCommit?.Invoke(evicted) == false)
        {
            _items.Remove(updated);
            Unindex(updated);
            InsertInOrder(current, position);
            ReturnEvictions(evicted);
            updated = null;
            evicted = [];
            return false;
        }
        Remember(new UndoAction([current, .. evicted], [position], IsPin: true));
        return true;
    }

    // Keep images whose handoff to the Recycle Bin failed. A later trim can retry.
    public void ReturnEvictions(IReadOnlyList<DrylineItem> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            var item = items[i];
            if (!_byId.ContainsKey(item.Id))
                InsertInOrder(item, 0);
        }
    }

    public bool UpdateOcrText(string id, string ocrText, out DrylineItem? updated)
    {
        var index = _items.FindIndex(i => i.Id == id);
        if (index < 0)
        {
            updated = null;
            return false;
        }

        updated = _items[index] with { OcrText = ocrText, OcrCompleted = true };
        _items[index] = updated;
        Index(updated);
        return true;
    }

    public bool Remove(string id, out DrylineItem? removed)
    {
        removed = RemoveMany([id]).FirstOrDefault();
        return removed is not null;
    }

    public IReadOnlyList<DrylineItem> RemoveMany(IEnumerable<string> ids, bool recordUndo = true,
        Func<IReadOnlyList<DrylineItem>, bool>? tryCommit = null)
    {
        var idSet = new HashSet<string>(ids, StringComparer.Ordinal);
        if (idSet.Count == 0)
        {
            return [];
        }

        var removed = new List<DrylineItem>();
        var positions = new List<int>();
        var pinned = PinnedCount;
        var index = 0;
        _items.RemoveAll(item =>
        {
            var original = index++;
            if (!idSet.Contains(item.Id))
            {
                return false;
            }
            positions.Add(item.IsPinned ? original : original - pinned);
            removed.Add(item);
            Unindex(item);
            return true;
        });
        if (removed.Count > 0 && tryCommit?.Invoke(removed) == false)
        {
            RestoreInOrder(removed, positions);
            return [];
        }
        if (recordUndo && removed.Count > 0)
        {
            Remember(new UndoAction(removed, positions));
        }
        return removed;
    }

    public bool TryUndo(out DrylineItem? restored)
    {
        var success = TryUndoBatch(out var batch);
        restored = batch.FirstOrDefault();
        return success;
    }

    public bool TryUndoBatch(
        out IReadOnlyList<DrylineItem> affectedItems,
        Func<string, bool>? fileStillExists = null,
        Func<IReadOnlyList<DrylineItem>, bool>? prepareRestore = null,
        Func<bool>? tryCommit = null)
    {
        affectedItems = [];
        while (_history.Last is { } node)
        {
            var action = node.Value;
            if (action.IsPin)
            {
                var original = action.Items[0];
                if (!_byId.TryGetValue(original.Id, out var current) || current.IsPinned == original.IsPinned)
                {
                    Discard(node);
                    continue;
                }
                var displaced = action.Items.Skip(1)
                    .Where(CanRestore).ToArray();
                var looseCount = UnpinnedCount + (original.IsPinned ? -1 : 1) + displaced.Length;
                if ((!IsUnlimitedCapacity && looseCount > MaxUnpinnedItems) ||
                    (displaced.Length > 0 && prepareRestore?.Invoke(displaced) == false) ||
                    (fileStillExists is not null && displaced.Any(i => !fileStillExists(i.FilePath))))
                {
                    return false;
                }
                var position = _items.IndexOf(current) - (current.IsPinned ? 0 : PinnedCount);
                _items.Remove(current);
                Unindex(current);
                var reverted = current with { IsPinned = original.IsPinned };
                InsertInOrder(reverted, action.Positions[0]);
                ReturnEvictions(displaced);
                if (tryCommit?.Invoke() == false)
                {
                    RemoveMany(displaced.Select(i => i.Id).Append(reverted.Id), recordUndo: false);
                    InsertInOrder(current, position);
                    return false;
                }
                Discard(node);
                affectedItems = [reverted, .. displaced];
                return true;
            }

            var restore = new List<DrylineItem>();
            var positions = new List<int>();
            for (var i = 0; i < action.Items.Count; i++)
            {
                var item = action.Items[i];
                if (CanRestore(item))
                {
                    restore.Add(item);
                    positions.Add(action.Positions[i]);
                }
            }
            if (restore.Count == 0)
            {
                Discard(node);
                return false;
            }

            // Never sacrifice newer images to make room for an undo, or release a
            // snapshot after a partial restore. The user can free space and retry.
            if ((!IsUnlimitedCapacity && restore.Count(i => !i.IsPinned) > MaxUnpinnedItems - UnpinnedCount) ||
                (prepareRestore is not null && !prepareRestore(restore)) ||
                (fileStillExists is not null && restore.Any(i => !fileStillExists(i.FilePath))))
            {
                return false;
            }

            RestoreInOrder(restore, positions);
            if (tryCommit?.Invoke() == false)
            {
                RemoveMany(restore.Select(i => i.Id), recordUndo: false);
                return false;
            }
            Discard(node);
            affectedItems = restore;
            return true;
        }
        return false;
    }

    private void RestoreInOrder(List<DrylineItem> restore, List<int> positions)
    {
        // Merge each ordered group once, even for large non-contiguous selections.
        var remaining = _items.ToArray();
        var pinned = PinnedCount;
        _items.Clear();
        var cursor = 0;
        for (var i = 0; i < restore.Count; i++)
        {
            var item = restore[i];
            var target = item.IsPinned ? positions[i] : PinnedCount + positions[i];
            var end = item.IsPinned ? pinned : remaining.Length;
            while (cursor < end && _items.Count < target)
            {
                _items.Add(remaining[cursor++]);
            }
            _items.Add(item);
            if (item.IsPinned)
            {
                PinnedCount++;
            }
            Index(item);
        }
        _items.AddRange(remaining.AsSpan(cursor));
    }

    public IReadOnlyList<DrylineItem> ClearAll()
    {
        var existing = _items.ToArray();
        ClearUndo();
        _items.Clear();
        _byHash.Clear();
        _byId.Clear();
        PinnedCount = 0;
        return existing;
    }

    public void ClearUndo()
    {
        while (_history.First is { } node)
        {
            Discard(node);
        }
    }

    private void Remember(UndoAction action)
    {
        _history.AddLast(action);
        if (_history.Count > MaxUndoActions)
        {
            Discard(_history.First!);
        }
    }

    private void Discard(LinkedListNode<UndoAction> node)
    {
        _history.Remove(node);
        if (!node.Value.IsPin)
        {
            RemovalUndoDiscarded?.Invoke(node.Value.Items);
        }
        else if (node.Value.Items.Count > 1)
        {
            RemovalUndoDiscarded?.Invoke(node.Value.Items.Skip(1).ToArray());
        }
    }

    public IReadOnlyList<DrylineItem> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return _items.ToArray();
        }

        var trimmed = query.Trim();
        return _items
            .Where(i =>
                i.OcrText?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) == true ||
                Path.GetFileName(i.FilePath)?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();
    }

    private IReadOnlyList<DrylineItem> TrimExcessUnpinned()
    {
        var excess = UnpinnedCount - MaxUnpinnedItems;
        if (IsUnlimitedCapacity || excess <= 0)
        {
            return [];
        }

        var evicted = _items.GetRange(PinnedCount, excess);
        _items.RemoveRange(PinnedCount, excess);
        foreach (var item in evicted)
        {
            Unindex(item);
        }
        return evicted;
    }

    private void InsertInOrder(DrylineItem item, int position = int.MaxValue)
    {
        if (item.IsPinned)
        {
            _items.Insert(Math.Min(position, PinnedCount), item);
            PinnedCount++;
        }
        else
        {
            _items.Insert(PinnedCount + Math.Min(position, UnpinnedCount), item);
        }
        Index(item);
    }

    private void Index(DrylineItem item)
    {
        _byId[item.Id] = item;
        if (!string.IsNullOrWhiteSpace(item.ContentHash))
        {
            if (!_byHash.TryGetValue(item.ContentHash, out var matches))
                _byHash.Add(item.ContentHash, matches = []);
            var existing = matches.FindIndex(i => i.Id == item.Id);
            if (existing < 0) matches.Add(item);
            else matches[existing] = item;
        }
    }

    private void Unindex(DrylineItem item)
    {
        _byId.Remove(item.Id);
        if (!string.IsNullOrWhiteSpace(item.ContentHash) && _byHash.TryGetValue(item.ContentHash, out var matches))
        {
            matches.RemoveAll(i => i.Id == item.Id);
            if (matches.Count == 0) _byHash.Remove(item.ContentHash);
        }
        if (item.IsPinned)
        {
            PinnedCount--;
        }
    }
}
