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
    // Item GUID -> how many items from the player's hands this block has taken so far (components, or
    // raw resources when the welder was on raw), so removing the block frees exactly those. Not saved.
    private readonly Dictionary<string, int> _credited = new();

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
    public int Credited(string itemId) => _credited.GetValueOrDefault(itemId);

    /// <summary>Every item this block has taken from the player's hands, by item GUID.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, int> CreditedItems => _credited;

    /// <summary>What is still left, in the welder's current mode: components, or (raw) the raw
    /// resources the welder crafts them from (components without a welder recipe stay components).</summary>
    public List<ItemNeed> RemainingFor(bool raw) => raw ? RawRecipes.ToRaw(Remaining) : Remaining.ToList();

    /// <summary>A full set of what the block was missing when queued, in the welder's current mode.</summary>
    public List<ItemNeed> FullSetFor(bool raw) => raw ? RawRecipes.ToRaw(Items) : Items.ToList();

    /// <summary>
    /// Credits items from <paramref name="pool"/> (by item GUID) to this block, taking them out of the
    /// pool, and reports each item taken through <paramref name="onTaken"/>. Components in the pool
    /// always count (the welder uses carried components first in either mode). When
    /// <paramref name="raw"/> (welder on raw resources), raw resources then count too: each whole
    /// recipe run the pool can pay for covers that many components.
    /// </summary>
    public void TakeFrom(Dictionary<string, int> pool, bool raw, Action<string, int> onTaken)
    {
        foreach (var id in _remaining.Keys.ToList())
        {
            int n = Math.Min(_remaining[id], pool.GetValueOrDefault(id));
            if (n <= 0)
                continue;
            Reduce(id, n);
            Use(id, n, pool, onTaken);
        }
        if (!raw)
            return;
        foreach (var id in _remaining.Keys.ToList())
        {
            if (!RawRecipes.TryGet(id, out var recipe) || recipe.Inputs.Count == 0)
                continue;
            int left = _remaining[id];
            // Runs still needed, limited by what the pool can pay for.
            int runs = (int)Math.Ceiling(left / recipe.PerRun);
            foreach (var input in recipe.Inputs)
                if (input.Amount > 0)
                    runs = Math.Min(runs, pool.GetValueOrDefault(input.Id) / input.Amount);
            if (runs <= 0)
                continue;
            foreach (var input in recipe.Inputs)
                Use(input.Id, runs * input.Amount, pool, onTaken);
            int made = Math.Min(left, (int)Math.Floor(runs * recipe.PerRun));
            if (made > 0)
                Reduce(id, made);
        }
    }

    /// <summary>This block now needs <paramref name="n"/> fewer of a component.</summary>
    private void Reduce(string id, int n)
    {
        int left = _remaining[id] - n;
        if (left <= 0)
            _remaining.Remove(id);
        else
            _remaining[id] = left;
    }

    /// <summary>Takes <paramref name="n"/> of an item out of the pool and books it to this block.</summary>
    private void Use(string id, int n, Dictionary<string, int> pool, Action<string, int> onTaken)
    {
        if (n <= 0)
            return;
        pool[id] = pool.GetValueOrDefault(id) - n;
        _credited[id] = _credited.GetValueOrDefault(id) + n;
        onTaken(id, n);
    }
}
