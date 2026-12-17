// The build planner's own logic, on plain data only (no game types). Game\ feeds it.
using System.Text.Json;

namespace SE2BuildPlanner;

/// <summary>One item type a planned block still needs. Id = the item definition's GUID.</summary>
internal sealed record ItemNeed(string Id, string Name, int Amount);

/// <summary>What the HUD shows. Immutable; replaced as a whole.</summary>
internal sealed record HudSnapshot(IReadOnlyList<string> Lines, string? Notification);

/// <summary>
/// The queue (thread-safe). Server-tick code adds entries and applies withdrawals; the input
/// thread only clears it; the HUD reads <see cref="Hud"/>.
///
/// Crediting (GreenDAS, 2026-12-17): each queued block keeps its own list of items still to collect
/// (<see cref="PlannerEntry"/>). Items are handed out first in, first out: the oldest block takes
/// what it still needs, the rest goes on to the next block, and every block that has everything
/// leaves the queue. That happens at two moments only:
///   - when a block is queued: items you already carry that no block has claimed yet;
///   - after a withdrawal at a conveyor port: what you pulled (plus anything else unclaimed you carry).
/// Welding is never watched. Items credited to a block stay credited even if you put them back in a
/// container; the next withdrawal only fetches what is still missing.
/// </summary>
internal static class Planner
{
    // Every method takes this lock: the queue is used from the server, input and UI threads.
    private static readonly object Lock = new();
    // The queued blocks, oldest first.
    private static readonly List<PlannerEntry> Entries = new();
    // How many of each needed item (by item GUID) the player carries right now, for the HUD.
    private static Dictionary<string, int> _carried = new();
    // Item GUID -> how many of the items in the player's hands are already credited to a block
    // (queued or already done), so the same Steel Plate is never counted for two blocks. When the
    // player holds fewer than this (welded them, or put them back), it shrinks to match.
    // Not saved: after a world reload, items in hand count as unclaimed again.
    private static readonly Dictionary<string, int> _claimed = new();
    // A short message shown under the queue ("Queued Armor Block (3/16)") and when it disappears.
    // The welder's current mode (GreenDAS, 2026-12-17): true = raw resources. Blocks keep their needs
    // as components; the mode only changes how the queue is shown, pulled and credited, so switching
    // the welder switches the whole queue at once.
    private static bool _raw;
    private static string? _notification;
    private static DateTime _notificationUntil;

    // The latest HUD content. Rebuilt under the lock, then swapped in whole, so the UI thread can
    // read it at any time without locking.
    public static volatile HudSnapshot Hud = new(Array.Empty<string>(), null);

    /// <summary>How many blocks are queued.</summary>
    public static int Count { get { lock (Lock) return Entries.Count; } }

    /// <summary>
    /// Adds a block to the end of the queue. Fails when the queue is full or the block needs nothing.
    /// When <paramref name="carried"/> is given (what the player holds now, by item GUID), unclaimed
    /// carried items are credited to the queue first in, first out, so a block you can already build
    /// in full is reported and leaves straight away. <paramref name="message"/> says what happened.
    /// </summary>
    public static bool TryAdd(PlannerEntry entry, IReadOnlyDictionary<string, int>? carried, out string message)
    {
        lock (Lock)
        {
            // Like SE1, the same block can be queued again and again (one entry per click).
            if (Entries.Count >= PlannerConfig.Current.QueueLimit)
            {
                message = $"Queue full ({PlannerConfig.Current.QueueLimit} blocks)";
                return false;
            }
            if (entry.IsDone)
            {
                message = $"{entry.BlockName} needs no more components";
                return false;
            }
            Entries.Add(entry);
            if (carried != null)
            {
                ShrinkClaims(carried);
                Credit(UnclaimedLocked(carried));
            }
            message = entry.IsDone
                ? $"You already carry everything for {entry.BlockName}"
                : $"Queued {entry.BlockName} ({Entries.Count}/{PlannerConfig.Current.QueueLimit})";
            Changed();
            return true;
        }
    }

    /// <summary>Removes the most recent entry of this block type (Ctrl + queue key); returns the
    /// message to show.</summary>
    public static string RemoveOne(string blockKey, string blockName)
    {
        lock (Lock)
        {
            int idx = Entries.FindLastIndex(e => e.BlockKey == blockKey);
            if (idx < 0)
                return $"{blockName} is not in the queue";
            Release(Entries[idx]);
            Entries.RemoveAt(idx);
            Changed();
            return $"Removed {blockName} ({Entries.Count}/{PlannerConfig.Current.QueueLimit})";
        }
    }

    /// <summary>Removes the most recently queued block; returns its name, or null if the queue is empty.</summary>
    public static string? RemoveLast()
    {
        lock (Lock)
        {
            if (Entries.Count == 0)
                return null;
            var last = Entries[^1];
            Release(last);
            Entries.RemoveAt(Entries.Count - 1);
            Changed();
            return last.BlockName;
        }
    }

    /// <summary>Is at least one block of this type queued?</summary>
    public static bool Contains(string blockKey)
    {
        lock (Lock)
            return Entries.Any(e => e.BlockKey == blockKey);
    }

    // ------------------------------------------------------------------ per-world persistence
    // The queue is kept per world in %APPDATA%\SpaceEngineers2\BuildPlanner\queues\<world>.json
    // (never in the world save). Saved on every change.

    // Which world's queue is loaded (null = none, so nothing is saved).
    private static string? _worldKey;
    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };

    private static string QueueFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "BuildPlanner", "queues");

    /// <summary>The queue file for a world. Characters Windows doesn't allow in file names become "_".</summary>
    private static string FileFor(string worldKey)
    {
        var safe = new string(worldKey.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return Path.Combine(QueueFolder, safe + ".json");
    }

    /// <summary>Entering a world: replace the in-memory queue with that world's saved one. Entries
    /// whose block or items no longer resolve (<paramref name="known"/> false) are skipped.</summary>
    public static int LoadWorld(string worldKey, Func<string, bool> known)
    {
        lock (Lock)
        {
            _worldKey = worldKey;
            Entries.Clear();
            _claimed.Clear();
            int skipped = 0;
            try
            {
                string path = FileFor(worldKey);
                if (File.Exists(path))
                {
                    var saved = JsonSerializer.Deserialize<List<PlannerEntry>>(File.ReadAllText(path)) ?? new();
                    // Keep each saved entry whose items still exist in the game (a mod may have
                    // been removed), up to the current queue limit.
                    foreach (var e in saved)
                    {
                        if (e?.Items == null || !e.Items.All(i => i?.Id != null && known(i.Id)))
                        {
                            skipped++;
                            continue;
                        }
                        if (e.IsDone)
                            continue;   // nothing left to collect
                        if (Entries.Count < PlannerConfig.Current.QueueLimit)
                            Entries.Add(e);
                    }
                }
            }
            catch (Exception ex)
            {
                skipped = -1;
                SE2Core.Log.Write($"Saved queue unreadable, starting empty: {ex.Message}");
            }
            if (skipped != 0)
                Backup(worldKey); // keep the original before the next save overwrites it
            RebuildHud();
            return skipped;
        }
    }

    /// <summary>Copies the world's queue file to .bak (best effort).</summary>
    private static void Backup(string worldKey)
    {
        try
        {
            string path = FileFor(worldKey);
            if (File.Exists(path))
                File.Copy(path, path + ".bak", overwrite: true);
        }
        catch { }
    }

    /// <summary>The world's id changed (a new world got its id on first save): keep the queue and
    /// save it under the new id from now on.</summary>
    public static void RekeyWorld(string worldKey)
    {
        lock (Lock)
        {
            if (_worldKey == null || _worldKey == worldKey)
                return;
            _worldKey = worldKey;
            Changed();
        }
    }

    /// <summary>Leaving a world: forget the in-memory queue (it is already saved).</summary>
    public static void UnloadWorld()
    {
        lock (Lock)
        {
            _worldKey = null;
            Entries.Clear();
            _claimed.Clear();
            _carried = new();
            RebuildHud();
        }
    }

    /// <summary>The queue changed: refresh the HUD and save the world's queue file.
    /// Caller holds the lock.</summary>
    private static void Changed()
    {
        RebuildHud();
        if (_worldKey == null)
            return;   // not in a world: nothing to save to
        try
        {
            // Write to a temp file, then swap it in, so a crash mid-write can't leave half a file.
            Directory.CreateDirectory(QueueFolder);
            string path = FileFor(_worldKey);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Entries, SaveOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            SE2Core.Log.Write($"Could not save the queue: {ex.Message}");
        }
    }

    /// <summary>Empties the queue (clear key) and starts over: items in hand count as unclaimed again.</summary>
    public static void Clear()
    {
        lock (Lock)
        {
            Entries.Clear();
            _claimed.Clear();
            Changed();
        }
    }

    /// <summary>What every queued block still needs, added up, in first-seen order (withdraw, produce).</summary>
    public static List<ItemNeed> TotalRemaining()
    {
        lock (Lock)
            return Sum(Entries.SelectMany(e => e.RemainingFor(_raw)));
    }

    /// <summary>What every queued block still needs as COMPONENTS, whatever the welder's mode. Send to
    /// assembler uses this: assemblers make components, not ore.</summary>
    public static List<ItemNeed> TotalRemainingComponents()
    {
        lock (Lock)
            return Sum(Entries.SelectMany(e => e.Remaining));
    }

    /// <summary>A full set for every queued block, ignoring anything already credited (Ctrl+withdraw).</summary>
    public static List<ItemNeed> TotalFullSet()
    {
        lock (Lock)
            return Sum(Entries.SelectMany(e => e.FullSetFor(_raw)));
    }

    /// <summary>
    /// After a withdrawal. <paramref name="carriedBefore"/> is what the player held just before it and
    /// <paramref name="pulled"/> what it moved, both by item GUID. The pulled items, plus (when
    /// <paramref name="includeUnclaimed"/>) anything held before that no block had claimed, are
    /// credited to the queue, oldest block first. Returns how many blocks became complete and left.
    /// </summary>
    public static int CreditPull(IReadOnlyDictionary<string, int> carriedBefore, IReadOnlyDictionary<string, int> pulled,
        bool includeUnclaimed)
    {
        lock (Lock)
        {
            ShrinkClaims(carriedBefore);
            var amounts = includeUnclaimed ? UnclaimedLocked(carriedBefore) : new Dictionary<string, int>();
            foreach (var (id, n) in pulled)
                amounts[id] = amounts.GetValueOrDefault(id) + n;
            int removed = Credit(amounts);
            Changed();
            return removed;
        }
    }

    /// <summary>How many of this item in the player's hands are already credited to a block.</summary>
    public static int Claimed(string itemId)
    {
        lock (Lock)
            return _claimed.GetValueOrDefault(itemId);
    }

    /// <summary>What the player carries that no block has claimed yet, by item GUID.</summary>
    public static Dictionary<string, int> Unclaimed(IReadOnlyDictionary<string, int> carried)
    {
        lock (Lock)
        {
            ShrinkClaims(carried);
            return UnclaimedLocked(carried);
        }
    }

    /// <summary>Server tick publishes how many of each needed item the player carries (for the HUD).</summary>
    public static void SetCarried(Dictionary<string, int> carried)
    {
        lock (Lock)
        {
            _carried = carried;
            ShrinkClaims(carried);
            RebuildHud();
        }
    }

    /// <summary>The welder's mode, as last seen (true = raw resources).</summary>
    public static bool Raw { get { lock (Lock) return _raw; } }

    /// <summary>The welder's mode was read (tick): switches the whole queue to it. Returns true when
    /// it changed.</summary>
    public static bool SetRaw(bool raw)
    {
        lock (Lock)
        {
            if (_raw == raw)
                return false;
            _raw = raw;
            RebuildHud();
            return true;
        }
    }

    /// <summary>Shows a short message on the HUD for NotificationSeconds (planner.json).</summary>
    public static void Notify(string message)
    {
        lock (Lock)
        {
            _notification = message;
            _notificationUntil = DateTime.UtcNow.AddSeconds(PlannerConfig.Current.NotificationSeconds);
            RebuildHud();
        }
    }

    /// <summary>Called by the HUD timer so expired notifications disappear.</summary>
    public static void ExpireNotification()
    {
        lock (Lock)
        {
            if (_notification != null && DateTime.UtcNow > _notificationUntil)
            {
                _notification = null;
                RebuildHud();
            }
        }
    }

    // ------------------------------------------------------------------ crediting (caller holds the lock)

    /// <summary>
    /// The player holds fewer of an item than are claimed: the difference was welded or put back in a
    /// container. The blocks keep their credit (nothing is re-added to the queue); the claim just can't
    /// be bigger than what is actually in hand, so later withdrawals count again.
    /// </summary>
    private static void ShrinkClaims(IReadOnlyDictionary<string, int> carried)
    {
        foreach (var id in _claimed.Keys.ToList())
            if (carried.TryGetValue(id, out int have) && have < _claimed[id])
                SetClaim(id, have);
    }

    /// <summary>What is held beyond the claims, by item GUID (never negative).</summary>
    private static Dictionary<string, int> UnclaimedLocked(IReadOnlyDictionary<string, int> carried) =>
        carried.ToDictionary(p => p.Key, p => Math.Max(0, p.Value - _claimed.GetValueOrDefault(p.Key)));

    /// <summary>
    /// Hands out <paramref name="amounts"/> (by item GUID) to the queued blocks, oldest first: each
    /// block takes what it still needs and passes the rest on. Whatever is handed out becomes claimed.
    /// Blocks that now have everything leave the queue. Returns how many left.
    /// </summary>
    private static int Credit(IReadOnlyDictionary<string, int> amounts)
    {
        var pool = amounts.Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value);
        foreach (var entry in Entries)
            entry.TakeFrom(pool, _raw, (id, taken) => SetClaim(id, _claimed.GetValueOrDefault(id) + taken));
        return Entries.RemoveAll(e => e.IsDone);
    }

    /// <summary>A block was removed by hand: its credited items in hand are free for other blocks again.</summary>
    private static void Release(PlannerEntry entry)
    {
        foreach (var (id, n) in entry.CreditedItems)
            SetClaim(id, _claimed.GetValueOrDefault(id) - n);
    }

    private static void SetClaim(string id, int amount)
    {
        if (amount > 0)
            _claimed[id] = amount;
        else
            _claimed.Remove(id);
    }

    /// <summary>Adds up item amounts into one list, one line per item type, in the order each item
    /// type first appears.</summary>
    private static List<ItemNeed> Sum(IEnumerable<ItemNeed> needs)
    {
        var order = new List<string>();
        var totals = new Dictionary<string, (string Name, int Amount)>();
        foreach (var n in needs)
        {
            if (totals.TryGetValue(n.Id, out var t))
                totals[n.Id] = (t.Name, t.Amount + n.Amount);
            else
            {
                totals[n.Id] = (n.Name, n.Amount);
                order.Add(n.Id);
            }
        }
        return order.Select(id => new ItemNeed(id, totals[id].Name, totals[id].Amount)).ToList();
    }

    /// <summary>
    /// Rebuilds the HUD text from the queue. Looks like:
    ///   BUILD PLANNER  3/16
    ///     Light Armor Block x2
    ///     Small Cargo Container
    ///   Still to get (in hand / left):
    ///     ok Steel Plate  15/15
    ///        Computer  0/8
    /// "left" is what the queued blocks still need after everything already credited to them; "in
    /// hand" is what you carry that no block has claimed yet. Lines starting with "  ok" are drawn
    /// green by the HUD. Caller holds the lock.
    /// </summary>
    private static void RebuildHud()
    {
        var lines = new List<string>();
        if (Entries.Count > 0)
        {
            lines.Add($"BUILD PLANNER  {Entries.Count}/{PlannerConfig.Current.QueueLimit}  ({(_raw ? "raw resources" : "components")})");
            // Same block queued several times: one line with "xN".
            foreach (var group in Entries.GroupBy(e => e.BlockName))
                lines.Add(group.Count() > 1 ? $"  {group.Key} x{group.Count()}" : $"  {group.Key}");
            lines.Add("Still to get (in hand / left):");
            foreach (var n in Sum(Entries.SelectMany(e => e.RemainingFor(_raw))))
            {
                int have = Math.Max(0, _carried.GetValueOrDefault(n.Id) - _claimed.GetValueOrDefault(n.Id));
                string mark = have >= n.Amount ? "  ok " : "     ";
                lines.Add($"{mark}{n.Name}  {Math.Min(have, n.Amount)}/{n.Amount}");
            }
        }
        string? note = _notification != null && DateTime.UtcNow <= _notificationUntil ? _notification : null;
        Hud = new HudSnapshot(lines, note);
    }
}

/// <summary>
/// Settings, read from planner.json next to the plugin DLL (written with defaults on first run).
/// Keys are rebound separately, in keys.json (see PluginKeys / README).
/// </summary>
internal sealed class PlannerConfig
{
    /// <summary>Maximum number of queued blocks.</summary>
    public int QueueLimit { get; set; } = 16;

    /// <summary>What must be in the character's hands to queue a block with the queue key:
    /// "welder" (default, SE1 behaviour), "welderOrEmptyHands" or "any".</summary>
    public string QueueTools { get; set; } = "welder";

    /// <summary>Withdraw only what the player doesn't already carry.</summary>
    public bool SubtractCarried { get; set; } = true;

    /// <summary>Also treat any block with a conveyor-connected inventory (cargo, assembler...) as an
    /// access point, not only conveyor ports.</summary>
    public bool AnyInventoryBlockIsPort { get; set; } = true;

    /// <summary>Produce (Shift+withdraw): split each component evenly across EVERY conveyor-connected
    /// production block on the grid that can make it (all assembler types, refineries...), instead of
    /// filling the first one. false = old behaviour (first block that accepts it).</summary>
    public bool SpreadProduction { get; set; } = true;

    /// <summary>false = never show the HUD panel.</summary>
    public bool ShowHud { get; set; } = true;
    /// <summary>HUD position: distance in pixels from the window's right edge and top edge.</summary>
    public double HudRight { get; set; } = 24;
    public double HudTop { get; set; } = 220;
    public double HudFontSize { get; set; } = 15;
    /// <summary>How long a HUD message such as "Queued ..." stays up.</summary>
    public double NotificationSeconds { get; set; } = 4;

    /// <summary>Game input actions (GUIDs) blocked while the queue key press is handled by the planner.
    /// Default: ToolSecondary (right mouse).</summary>
    public List<string> SwallowOnQueue { get; set; } = new() { "f1789abd-986b-464a-9c2a-7ebd13c53c25" };

    /// <summary>Game input actions blocked while a withdraw press is handled. Default: ToolTertiary and
    /// PaintBlock (middle mouse).</summary>
    public List<string> SwallowOnWithdraw { get; set; } = new() { "ba689cc1-83f3-4473-aef6-882607dd3467", "6a759ebb-23fa-4532-95b7-868d7753f927" };

    // Loaded the first time anything asks for it, then kept for the whole run.
    private static PlannerConfig? _current;
    public static PlannerConfig Current => _current ??= Load();

    // The folder the plugin DLL is in (planner.json lives there).
    private static string Folder => Path.GetDirectoryName(typeof(PlannerConfig).Assembly.Location) ?? AppContext.BaseDirectory;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Reads planner.json (or uses defaults), keeps the queue limit between 1 and 100,
    /// and writes a default file on first run so players can see what to change.</summary>
    private static PlannerConfig Load()
    {
        string path = Path.Combine(Folder, "planner.json");
        PlannerConfig cfg;
        try
        {
            cfg = File.Exists(path)
                ? JsonSerializer.Deserialize<PlannerConfig>(File.ReadAllText(path), Options) ?? new PlannerConfig()
                : new PlannerConfig();
        }
        catch (Exception ex)
        {
            SE2Core.Log.Write($"planner.json unreadable, using defaults: {ex.Message}");
            return new PlannerConfig();
        }
        cfg.QueueLimit = Math.Clamp(cfg.QueueLimit, 1, 100);
        if (!File.Exists(path))
        {
            try { File.WriteAllText(path, JsonSerializer.Serialize(cfg, Options)); }
            catch { } // read-only folder: defaults still apply
        }
        SE2Core.Log.Write($"Config: limit {cfg.QueueLimit}, tools {cfg.QueueTools}, subtractCarried {cfg.SubtractCarried}, anyInventoryIsPort {cfg.AnyInventoryBlockIsPort}");
        return cfg;
    }
}
