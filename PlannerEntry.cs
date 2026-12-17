// One queued block and what it still needs. Plain data only (no game types).
using System.Text.Json.Serialization;

namespace SE2BuildPlanner;

/// <summary>
/// One queued block: its block type (definition GUID), its name, the items it was missing when it
/// was queued (<see cref="Items"/>, never changed), and what is still left to collect for it
/// (<see cref="Remaining"/>, by item GUID).
///
/// How Remaining goes down (GreenDAS, 2026-12-17): only when the planner credits items to the block,
/// which happens when it is queued (items you already carry and that no other block has claimed) and
/// when you pull at a conveyor port. Nothing watches welding, and putting items back into a container
/// does not add them back. A block whose Remaining is empty is done and leaves the queue.
/// Saved in the world's queue file with what is left (<see cref="Left"/>); a file from before this
/// change has no Left, so the block starts with all of <see cref="Items"/> still needed.
/// </summary>
internal sealed class PlannerEntry
{
    /// <summary>The block type (definition GUID), used to find "the latest entry of this type".</summary>
    public string BlockKey { get; }
    /// <summary>The block's display name, for the HUD and messages.</summary>
    public string BlockName { get; }
    /// <summary>What the block was missing when it was queued. Used for Ctrl+withdraw (full set).</summary>
    public IReadOnlyList<ItemNeed> Items { get; }

    // Item GUID -> how many are still to be collected for this block. Only positive amounts are kept.
    private readonly Dictionary<string, int> _remaining = new();

    /// <summary>What is still left to collect, by item GUID (saved in the queue file).</summary>
    public IReadOnlyDictionary<string, int> Left => _remaining;

    /// <summary>A newly queued block: everything in <paramref name="items"/> is still needed.</summary>
    public PlannerEntry(string blockKey, string blockName, IReadOnlyList<ItemNeed> items)
        : this(blockKey, blockName, items, null) { }

    /// <summary>Also used when loading the queue file. <paramref name="left"/> null (older file) means
    /// nothing has been credited yet.</summary>
    [JsonConstructor]
    public PlannerEntry(string blockKey, string blockName, IReadOnlyList<ItemNeed> items, IReadOnlyDictionary<string, int>? left)
    {
        BlockKey = blockKey;
        BlockName = blockName;
        Items = items ?? Array.Empty<ItemNeed>();
        if (left != null)
        {
            foreach (var (id, n) in left)
                if (n > 0)
                    _remaining[id] = n;
            return;
        }
        foreach (var n in Items)
            if (n != null && n.Amount > 0)
                _remaining[n.Id] = _remaining.GetValueOrDefault(n.Id) + n.Amount;
    }

    /// <summary>What is still left to collect, in the order of <see cref="Items"/>.</summary>
    [JsonIgnore]
    public IEnumerable<ItemNeed> Remaining =>
        Items.Where(n => _remaining.ContainsKey(n.Id))
             .DistinctBy(n => n.Id)
             .Select(n => new ItemNeed(n.Id, n.Name, _remaining[n.Id]));

    /// <summary>Everything collected: the block can leave the queue.</summary>
    [JsonIgnore]
    public bool IsDone => _remaining.Count == 0;

    /// <summary>How many of this item are still left to collect (0 if none).</summary>
    public int StillNeeds(string itemId) => _remaining.GetValueOrDefault(itemId);

    /// <summary>How many of this item have been credited to the block so far.</summary>
    public int Credited(string itemId) =>
        Items.Where(n => n.Id == itemId).Sum(n => n.Amount) - StillNeeds(itemId);

    /// <summary>
    /// Credits up to <paramref name="available"/> of an item to this block and returns how many it
    /// took (never more than it still needs). The caller passes what's left on to the next block.
    /// </summary>
    public int Take(string itemId, int available)
    {
        if (available <= 0 || !_remaining.TryGetValue(itemId, out int left))
            return 0;
        int taken = Math.Min(left, available);
        if (taken == left)
            _remaining.Remove(itemId);
        else
            _remaining[itemId] = left - taken;
        return taken;
    }
}
