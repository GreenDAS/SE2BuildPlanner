// Everything that reads or changes game state for the build planner.
//
// Threads:
//   client Scene.Tick postfix  -> finds the local character, whether it looks at a conveyor port,
//                                 whether a terminal/menu is open; publishes ClientView.
//   server Scene.Tick postfix  -> finds the matching server character, reads what it aims at and
//                                 what it holds, publishes Aim; runs queued requests (queue/withdraw).
//   input thread               -> reads Aim, enqueues requests (PlannerInput).
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Keen.Game2.Client.GameSystems.CameraSystems.Adapters;
using Keen.Game2.Client.GameSystems.Interaction;
using Keen.Game2.Simulation.GameSystems.BlockPlacement.Projections;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.ResourceDistribution.Conveyors;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>What the player aims at, as last seen by the server tick. Immutable.</summary>
internal sealed record AimState(bool CanQueue, bool CanUnqueue, bool AtPort, string Label)
{
    public static readonly AimState None = new(false, false, false, "");
}

internal enum RequestKind { Queue, Unqueue, Withdraw, WithdrawKeep, Produce, Produce10 }

internal static class PlannerGame
{
    // Set by Hooks.Declare (optional/required private members).
    internal static FieldInfo? PrepaidItemsField;   // CubeBlockComponent._prepaidItems (List<ItemAmount>)
    internal static FieldInfo? UseActionField;      // InteractorEntityComponent._useAction (client)
    internal static FieldInfo? TerminalScreenField; // SessionInGameUISessionComponent._terminalScreen (client)
    internal static FieldInfo? GameMenuField;       // SessionInGameUISessionComponent._inGameMenuScreen (client)

    public static volatile AimState Aim = AimState.None;
    public static volatile bool UiOpen;

    private static readonly ConcurrentQueue<RequestKind> Requests = new();
    private static readonly Dictionary<string, ItemDefinition> ItemDefs = new();

    // Client view, written by the client tick, read by the server tick.
    private static readonly object ClientLock = new();
    private static bool _clientHasCharacter;
    private static Vector3D _clientCharacterPos;
    private static bool _clientAtConveyorPort;

    // Server side state (server tick only).
    private static Entity? _serverCharacter;
    private static Entity? _lastClientCharacter;
    private static volatile bool _wasInWorld;
    private static int _serverTicks, _clientTicks;
    private static bool _loggedServerTick, _loggedClientTick, _loggedCharacter;

    public static void Request(RequestKind kind) => Requests.Enqueue(kind);

    /// <summary>Harmony postfix on Scene.Tick, both scenes. Throttled.</summary>
    public static void OnSceneTick(Scene scene)
    {
        var client = Sessions.Client;
        var server = Sessions.Server;
        if (client != null && ReferenceEquals(scene, client.Scene))
        {
            if (++_clientTicks % 4 == 0)
                ClientTick(client);
        }
        else if (server != null && ReferenceEquals(scene, server.Scene))
        {
            ServerTick(server);
        }
    }

    // ------------------------------------------------------------------ client

    private static void ClientTick(Session client)
    {
        if (!_loggedClientTick)
        {
            _loggedClientTick = true;
            Log.Write("Client tick hook running.");
        }
        PlannerHud.InWorld = true;
        Interlocked.Exchange(ref PlannerHud.LastWorldTick, Environment.TickCount64);
        _wasInWorld = true;

        Entity? character = null;
        foreach (var e in client.GetEntitiesOfType<CharacterHUDComponent>())
        {
            character = e;
            break;
        }
        if (character == null)
        {
            // Fallback: the character the local player controls.
            foreach (var e in client.GetEntitiesOfType<CharacterComponent>())
            {
                foreach (var c in e.Components)
                    if (c is Keen.Game2.Client.WorldObjects.Character.CharacterControllableComponent cc
                        && cc.Controller is Keen.Game2.Client.GameSystems.PlayerControl.PlayerControllerComponent)
                    {
                        character = e;
                        break;
                    }
                if (character != null)
                    break;
            }
        }
        if (character != null && !ReferenceEquals(character, _lastClientCharacter))
        {
            _lastClientCharacter = character;
            Log.Write("Local character found on the client.");
        }

        bool atPort = false;
        if (character != null && UseActionField != null)
        {
            foreach (var c in character.Components)
            {
                if (c is InteractorEntityComponent interactor)
                {
                    atPort = UseActionField.GetValue(interactor) is UseConveyorAction;
                    break;
                }
            }
        }

        bool uiOpen = false, gameMenu = false;
        if (TerminalScreenField != null || GameMenuField != null)
        {
            foreach (var sc in client.SessionComponents.Components)
            {
                if (sc.GetType().Name != "SessionInGameUISessionComponent")
                    continue;
                gameMenu = GameMenuField?.GetValue(sc) != null;
                uiOpen = gameMenu || TerminalScreenField?.GetValue(sc) != null;
                break;
            }
        }
        try
        {
            var window = Singleton<VRageCore>.Instance.Engine?.Single<Keen.VRage.Core.Platform.IPlatformWindows>()?.Window;
            if (window != null && (!window.IsActive || window.ShowCursor))
                uiOpen = true; // alt-tabbed, chat, or any screen with a free mouse cursor
        }
        catch { }
        if (uiOpen != UiOpen)
            Log.Write(uiOpen ? "Planner keys paused (menu/terminal/free cursor/unfocused)." : "Planner keys active.");
        UiOpen = uiOpen;
        PlannerHud.GameMenuOpen = gameMenu;

        lock (ClientLock)
        {
            _clientHasCharacter = character != null;
            if (character != null)
                _clientCharacterPos = character.Data.GetWorldTransform().Position;
            _clientAtConveyorPort = atPort;
        }
    }

    // ------------------------------------------------------------------ server

    private static void ServerTick(Session server)
    {
        _serverTicks++;
        bool hasRequest = !Requests.IsEmpty;
        if (!hasRequest && _serverTicks % 3 != 0)
            return;
        if (!_loggedServerTick)
        {
            _loggedServerTick = true;
            Log.Write("Server tick hook running.");
        }

        bool hasChar;
        Vector3D pos;
        bool clientAtPort;
        lock (ClientLock)
        {
            hasChar = _clientHasCharacter;
            pos = _clientCharacterPos;
            clientAtPort = _clientAtConveyorPort;
        }

        if (!hasChar)
        {
            _serverCharacter = null;
            Aim = AimState.None;
            while (Requests.TryDequeue(out _)) { }
            return;
        }

        var character = FindServerCharacter(server, pos);
        if (character == null)
        {
            Aim = AimState.None;
            while (Requests.TryDequeue(out _)) { }
            return;
        }

        EnsureWorldLoaded(server);
        var target = ReadTarget(character, clientAtPort);
        bool toolOk = ToolAllowsQueue(character);
        Aim = new AimState(
            target.QueueKind != null && target.Missing.Count > 0 && toolOk,
            target.QueueKind != null && toolOk,
            target.Port != null, target.Label);

        while (Requests.TryDequeue(out var request))
        {
            switch (request)
            {
                case RequestKind.Queue:
                    DoQueue(character, target);
                    break;
                case RequestKind.Unqueue:
                    if (target.QueueKind == null)
                        Log.Write("Unqueue: not aiming at a block.");
                    else
                    {
                        string m = Planner.RemoveOne(target.BlockKey, target.BlockName);
                        Planner.Notify(m);
                        Log.Write($"Unqueue: {m}");
                    }
                    break;
                case RequestKind.Withdraw:
                case RequestKind.WithdrawKeep:
                    DoWithdraw(character, target, keepQueue: request == RequestKind.WithdrawKeep);
                    break;
                case RequestKind.Produce:
                case RequestKind.Produce10:
                    DoProduce(target, request == RequestKind.Produce10 ? 10 : 1);
                    break;
            }
        }

        if (_serverTicks % 30 == 0)
            PublishCarried(character);
    }

    private static Entity? FindServerCharacter(Session server, Vector3D clientPos)
    {
        if (_serverCharacter != null)
        {
            try
            {
                var p = _serverCharacter.Data.GetWorldTransform().Position;
                if (Vector3D.DistanceSquared(p, clientPos) < 9.0)
                    return _serverCharacter;
            }
            catch
            {
                // entity went away
            }
            _serverCharacter = null;
        }

        Entity? best = null;
        double bestD = 25.0; // within 5 m
        foreach (var e in server.GetEntitiesOfType<CharacterComponent>())
        {
            double d = Vector3D.DistanceSquared(e.Data.GetWorldTransform().Position, clientPos);
            if (d < bestD)
            {
                bestD = d;
                best = e;
            }
        }
        _serverCharacter = best;
        if (best != null && !_loggedCharacter)
        {
            _loggedCharacter = true;
            Log.Write($"Server character matched ({Math.Sqrt(bestD):0.00} m from client).");
        }
        return best;
    }

    private sealed class Target
    {
        public string Label = "";
        public string? QueueKind;          // "block" | "projection" | null
        public string BlockKey = ""; // block definition GUID: entries match by block type
        public string BlockName = "";
        public List<(ItemDefinition Def, int Amount)> Missing = new();
        public Entity? Port;               // block whose inventories / network we pull from
    }

    private static Target ReadTarget(Entity character, bool clientAtPort)
    {
        var t = new Target();
        InteractedEntityProviderServerComponent? provider = Find<InteractedEntityProviderServerComponent>(character);
        Entity? aimed = provider?.InteractedEntity;
        if (provider == null || aimed == null)
            return t;

        var block = aimed.TryGet<CubeBlockComponent>();
        if (block != null)
        {
            t.Label = Name(block.Definition);
            if (block.EffectiveBuildProgress < 1f)
            {
                t.QueueKind = "block";
                t.BlockKey = block.Definition.Guid.ToString();
                t.BlockName = t.Label;
                t.Missing = MissingForBlock(block);
            }
            if (clientAtPort || (PlannerConfig.Current.AnyInventoryBlockIsPort && HasConveyorInventory(aimed)))
                t.Port = aimed;
            return t;
        }

        var projection = aimed.TryGet<ProjectionSourceComponent>();
        if (projection != null && projection.ProjectionData != null && provider.HasActiveInteraction)
        {
            var child = provider.CurrentInteraction.ProjectionTargetBlock;
            var ob = projection.TryGetOB(child);
            var def = ob?.Definition.Definitions.OfType<CubeBlockDefinition>().FirstOrDefault();
            if (def != null)
            {
                t.Label = Name(def) + " (projected)";
                t.QueueKind = "projection";
                t.BlockKey = def.Guid.ToString();
                t.BlockName = Name(def);
                t.Missing = Merge(def.Items.Select(i => (i.Item, (int)Math.Ceiling((double)i.Amount))));
            }
        }
        return t;
    }

    /// <summary>Items still needed = items for (current progress .. 1) minus items already in the
    /// block's prepaid pool. Same sums IntegrityToolComponent.TransferEligibleItemsToPool uses.</summary>
    private static List<(ItemDefinition, int)> MissingForBlock(CubeBlockComponent block)
    {
        var need = new List<(ItemDefinition, int)>();
        using (Buffer<ItemAmount> buffer = default)
        {
            BufferReference<ItemAmount> items = buffer;
            block.Definition.GetItemsForProgress(items, block.EffectiveBuildProgress, 1f);
            for (int i = 0; i < buffer.Count; i++)
                need.Add((buffer[i].Item, (int)Math.Ceiling((double)buffer[i].Amount)));
        }
        var merged = Merge(need);

        if (PrepaidItemsField?.GetValue(block) is List<ItemAmount> prepaid)
        {
            foreach (var p in prepaid)
            {
                int idx = merged.FindIndex(m => ReferenceEquals(m.Def, p.Item));
                if (idx >= 0)
                    merged[idx] = (merged[idx].Def, merged[idx].Amount - (int)Math.Floor((double)p.Amount));
            }
        }
        merged.RemoveAll(m => m.Amount <= 0);
        return merged;
    }

    private static List<(ItemDefinition Def, int Amount)> Merge(IEnumerable<(ItemDefinition Def, int Amount)> items)
    {
        var list = new List<(ItemDefinition Def, int Amount)>();
        foreach (var (def, amount) in items)
        {
            if (def == null || amount <= 0)
                continue;
            int idx = list.FindIndex(m => ReferenceEquals(m.Def, def));
            if (idx >= 0)
                list[idx] = (def, list[idx].Amount + amount);
            else
                list.Add((def, amount));
        }
        return list;
    }

    private static bool ToolAllowsQueue(Entity character)
    {
        string mode = PlannerConfig.Current.QueueTools;
        if (string.Equals(mode, "any", StringComparison.OrdinalIgnoreCase))
            return true;
        Entity? tool = Find<ToolsComponent>(character)?.CurrentTool;
        if (tool == null)
            return string.Equals(mode, "welderOrEmptyHands", StringComparison.OrdinalIgnoreCase);
        foreach (var c in tool.Components)
            if (c is IntegrityToolComponent itc && itc.Definition != null && itc.Definition.IntegrityChange > 0f)
                return true;
        return false;
    }

    private static void DoQueue(Entity character, Target target)
    {
        if (target.QueueKind == null)
        {
            Planner.Notify("Nothing to queue there");
            return;
        }
        if (!ToolAllowsQueue(character))
        {
            Planner.Notify("Hold a welder to queue blocks");
            return;
        }
        var needs = new List<ItemNeed>();
        foreach (var (def, amount) in target.Missing)
        {
            string id = def.Guid.ToString();
            ItemDefs[id] = def;
            needs.Add(new ItemNeed(id, Name(def), amount));
        }
        Planner.TryAdd(new PlannerEntry(target.BlockKey, target.BlockName, needs), out string msg);
        Planner.Notify(msg);
        Log.Write($"Queue: {msg} [{string.Join(", ", needs.Select(n => $"{n.Name} x{n.Amount}"))}]");
        PublishCarried(character);
    }

    private static void DoWithdraw(Entity character, Target target, bool keepQueue)
    {
        if (target.Port == null)
        {
            Planner.Notify("Not at a conveyor port");
            return;
        }
        var needs = Planner.TotalNeeds();
        if (needs.Count == 0)
        {
            Planner.Notify("Build planner queue is empty");
            return;
        }

        var characterInvs = All<InventoryComponent>(character);
        if (characterInvs.Count == 0)
        {
            Planner.Notify("No character inventory found");
            Log.Write("Withdraw: character has no InventoryComponent.");
            return;
        }

        var starts = StartInventories(target.Port);
        if (starts.Count == 0)
        {
            Planner.Notify("No conveyor network here");
            return;
        }

        int pulled = 0;
        var missing = new List<string>();
        bool full = false;
        foreach (var need in needs)
        {
            if (!ItemDefs.TryGetValue(need.Id, out var def))
                continue;
            int want = need.Amount;
            // Ctrl+withdraw pulls a full set every time, whatever is already carried.
            if (PlannerConfig.Current.SubtractCarried && !keepQueue)
                want -= Carried(characterInvs, def);
            if (want <= 0)
                continue;

            int remaining = want;
            if (!full)
            {
                foreach (var source in Sources(starts, def, characterInvs))
                {
                    foreach (var dest in characterInvs)
                    {
                        if (remaining <= 0)
                            break;
                        int moved = (int)Math.Floor((double)source.TransferByDef(dest, def, null, remaining, true));
                        remaining -= moved;
                        pulled += moved;
                    }
                    if (remaining <= 0)
                        break;
                    if (source.CountItem(def) > 0)
                    {
                        full = true; // the source still had some but nothing more fits
                        break;
                    }
                }
            }
            if (remaining > 0)
                missing.Add($"{need.Name} x{remaining}");
        }

        int removed = 0;
        if (!keepQueue)
            removed = Planner.RemoveSatisfied(CarriedAll(characterInvs));

        string msg = $"Pulled {pulled} items";
        if (removed > 0)
            msg += $", {removed} block(s) done";
        if (full)
            msg += " - inventory full (or a source refused)";
        if (missing.Count > 0)
            msg += ". Missing: " + string.Join(", ", missing.Take(5)) + (missing.Count > 5 ? ", ..." : "");
        Planner.Notify(msg);
        Log.Write($"Withdraw (keep={keepQueue}): {msg}");
        PublishCarried(character);
    }

    /// <summary>SE1's Shift+withdraw: put the queued components (times <paramref name="sets"/>) into
    /// production in assemblers on the port's grid. The planner queue is left as it is.</summary>
    private static void DoProduce(Target target, int sets)
    {
        if (target.Port == null)
        {
            Planner.Notify("Not at a conveyor port");
            return;
        }
        var needs = Planner.TotalNeeds();
        if (needs.Count == 0)
        {
            Planner.Notify("Build planner queue is empty");
            return;
        }

        // The aimed block first (if it is an assembler), then every conveyor-connected producer on the grid.
        var converters = new List<ItemConverterComponent>();
        var aimedConv = Find<ItemConverterComponent>(target.Port);
        if (aimedConv != null && HasConveyorInventory(target.Port))
            converters.Add(aimedConv);
        var grid = target.Port.GetTopLevelParent()?.TryGet<CubeGridComponent>();
        grid?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            var conv = Find<ItemConverterComponent>(b.Entity);
            if (conv != null && !converters.Contains(conv) && HasConveyorInventory(b.Entity))
                converters.Add(conv);
        });
        if (converters.Count == 0)
        {
            Planner.Notify("No assembler on this grid");
            Log.Write("Produce: no ItemConverterComponent on the port's grid.");
            return;
        }

        var queued = new List<string>();
        var cannot = new List<string>();
        string? where = null;
        bool spread = PlannerConfig.Current.SpreadProduction;
        var usedBlocks = new HashSet<ItemConverterComponent>();
        foreach (var need in needs)
        {
            if (!ItemDefs.TryGetValue(need.Id, out var def))
                continue;
            int amount = need.Amount * sets;
            if (spread)
            {
                int placed = Spread(converters, def, amount, usedBlocks);
                if (placed > 0)
                    queued.Add($"{placed} {need.Name}");
                if (placed < amount)
                    cannot.Add(placed > 0 ? $"{need.Name} (queues full, {amount - placed} left)" : need.Name);
                continue;
            }
            bool done = false;
            foreach (var conv in converters)
            {
                var recipe = FindRecipe(conv, def, out double perRun);
                if (recipe == null)
                    continue;
                int times = Math.Max(1, (int)Math.Ceiling(amount / perRun));
                if (!conv.TryEnqueueRecipe(recipe, times))
                    continue; // that assembler's queue is full: try the next one
                queued.Add($"{amount} {need.Name}");
                where ??= BlockLabel(conv.Entity);
                done = true;
                break;
            }
            if (!done)
                cannot.Add(need.Name);
        }

        if (spread && usedBlocks.Count > 0)
            where = usedBlocks.Count == 1 ? BlockLabel(usedBlocks.First().Entity) : $"{usedBlocks.Count} production blocks";
        string msg = queued.Count > 0
            ? $"Queued in {where ?? "assembler"}{(sets > 1 ? $" (x{sets})" : "")}: " + string.Join(", ", queued.Take(6)) + (queued.Count > 6 ? ", ..." : "")
            : "Nothing could be queued for production";
        if (cannot.Count > 0)
            msg += ". No assembler here makes: " + string.Join(", ", cannot.Take(5)) + (cannot.Count > 5 ? ", ..." : "");
        Planner.Notify(msg);
        Log.Write($"Produce (sets={sets}, {converters.Count} producer(s)): {msg}");
    }

    /// <summary>
    /// Splits <paramref name="amount"/> of one item evenly across every converter that has a recipe
    /// for it (whatever the block type). Each block gets amount/n (the remainder goes one each to the
    /// first blocks), rounded up to whole recipe runs. A block whose queue is full is skipped and its
    /// share is handed to the blocks that accepted theirs. Returns how many items were queued.
    /// Server thread only (calls ItemConverterComponent.TryEnqueueRecipe directly).
    /// </summary>
    private static int Spread(List<ItemConverterComponent> converters, ItemDefinition def, int amount, HashSet<ItemConverterComponent> used)
    {
        var makers = new List<(ItemConverterComponent Conv, ItemRecipeDefinition Recipe, double PerRun)>();
        foreach (var conv in converters)
        {
            var recipe = FindRecipe(conv, def, out double perRun);
            if (recipe != null)
                makers.Add((conv, recipe, perRun));
        }
        int placed = 0;
        int left = amount;
        // Pass 1 splits across all makers; later passes re-split what full queues refused among the
        // makers that still accept. Stops when everything is placed or nobody accepts any more.
        while (left > 0 && makers.Count > 0)
        {
            int n = makers.Count, share = left / n, extra = left % n;
            var accepted = new List<(ItemConverterComponent, ItemRecipeDefinition, double)>();
            int placedThisPass = 0;
            for (int i = 0; i < n; i++)
            {
                int want = share + (i < extra ? 1 : 0);
                if (want <= 0)
                {
                    accepted.Add(makers[i]);
                    continue;
                }
                var (conv, recipe, perRun) = makers[i];
                int times = Math.Max(1, (int)Math.Ceiling(want / perRun));
                if (!conv.TryEnqueueRecipe(recipe, times))
                    continue; // queue full: drop this maker, its share is re-split next pass
                int made = (int)Math.Min(int.MaxValue, Math.Round(times * perRun));
                placedThisPass += Math.Min(made, left - placedThisPass);
                used.Add(conv);
                accepted.Add(makers[i]);
            }
            placed += placedThisPass;
            left = amount - placed;
            if (accepted.Count == makers.Count && placedThisPass == 0)
                break;
            if (accepted.Count == makers.Count)
                continue; // nobody refused: loop ends because left <= 0 (rounding up covers it)
            makers = accepted;
        }
        Log.Write($"Spread {Name(def)}: {placed}/{amount} over {used.Count} block(s) total so far.");
        return Math.Min(placed, amount);
    }

    private static ItemRecipeDefinition? FindRecipe(ItemConverterComponent conv, ItemDefinition item, out double perRun)
    {
        perRun = 1;
        var def = conv.Definition;
        if (def == null)
            return null;
        foreach (var list in def.RecipeDefinitions.Values)
            foreach (var recipes in list)
                foreach (var recipe in recipes.Recipes)
                    foreach (var output in recipe.Outputs)
                        if (output.Item == item)
                        {
                            perRun = Math.Max(1e-6, (double)output.Amount);
                            return recipe;
                        }
        return null;
    }

    private static string BlockLabel(Entity e)
    {
        var b = e.TryGet<CubeBlockComponent>();
        return b != null ? Name(b.Definition) : "assembler";
    }

    /// <summary>Inventories of the port block; if it has none (a plain conveyor/port block), any    /// conveyor-connected inventory on the same grid stands in as the network's start.</summary>
    private static List<InventoryComponent> StartInventories(Entity port)
    {
        var list = All<InventoryComponent>(port).Where(i => i.ConveyorSystem != null).ToList();
        if (list.Count > 0)
            return list;

        var grid = port.GetTopLevelParent()?.TryGet<CubeGridComponent>();
        if (grid != null)
        {
            InventoryComponent? found = null;
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                if (found != null)
                    return;
                foreach (var c in b.Entity.Components)
                    if (c is InventoryComponent inv && inv.ConveyorSystem != null)
                    {
                        found = inv;
                        return;
                    }
            }, includeSubgrids: false);
            if (found != null)
            {
                Log.Write("Withdraw: aimed block has no inventory; using another inventory on the same grid as the network start.");
                list.Add(found);
            }
        }
        return list;
    }

    /// <summary>Start inventories, then everything reachable over conveyors that contains the item.</summary>
    private static List<InventoryComponent> Sources(List<InventoryComponent> starts, ItemDefinition def, List<InventoryComponent> exclude)
    {
        var seen = new HashSet<InventoryComponent>(ReferenceEqualityComparer.Instance);
        foreach (var e in exclude)
            seen.Add(e);
        var result = new List<InventoryComponent>();
        foreach (var start in starts)
        {
            if (seen.Add(start) && start.CountItem(def) > 0)
                result.Add(start);
            var en = ConveyorSystemComponent.IterateReachableInventories(start, def, false, true);
            try
            {
                while (en.MoveNext())
                {
                    var inv = en.Current;
                    if (inv != null && seen.Add(inv))
                        result.Add(inv);
                }
            }
            finally
            {
                en.Dispose();
            }
        }
        return result;
    }

    private static int Carried(List<InventoryComponent> invs, ItemDefinition def)
    {
        double sum = 0;
        foreach (var inv in invs)
            sum += (double)inv.CountItem(def);
        return (int)Math.Floor(sum);
    }

    private static Dictionary<string, int> CarriedAll(List<InventoryComponent> invs)
    {
        var map = new Dictionary<string, int>();
        foreach (var (id, def) in ItemDefs)
            map[id] = Carried(invs, def);
        return map;
    }

    private static void PublishCarried(Entity character)
    {
        if (Planner.Count == 0)
            return;
        Planner.SetCarried(CarriedAll(All<InventoryComponent>(character)));
    }

    private static bool HasConveyorInventory(Entity e)
    {
        foreach (var c in e.Components)
            if (c is InventoryComponent inv && inv.ConveyorSystem != null)
                return true;
        return false;
    }

    // entity.TryGet<T>() throws for component types without a default tag (InventoryComponent):
    // scan the components instead.
    private static T? Find<T>(Entity e) where T : class
    {
        foreach (var c in e.Components)
            if (c is T t)
                return t;
        return null;
    }

    private static List<T> All<T>(Entity e) where T : class
    {
        var list = new List<T>();
        foreach (var c in e.Components)
            if (c is T t)
                list.Add(t);
        return list;
    }

    private static string Name(CubeBlockDefinition def)
    {
        try
        {
            string s = def.LocalizableBlockTypeDisplayName.ToString();
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        }
        catch { }
        try { return def.UIData.Name.ToString(); } catch { return "Block"; }
    }

    private static string Name(ItemDefinition def)
    {
        try
        {
            string s = def.DisplayName.ToString();
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        }
        catch { }
        return def.Guid.ToString()[..8];
    }

    private static string? _loadedWorld;

    /// <summary>First server tick in a world: load that world's saved queue (once).</summary>
    private static void EnsureWorldLoaded(Session server)
    {
        if (_loadedWorld != null)
        {
            // A new world only gets its id when first saved: follow it so the queue is found next time.
            if (_serverTicks % 300 == 0)
            {
                string now = WorldKey(server);
                if (now != _loadedWorld)
                {
                    Log.Write($"World id changed {_loadedWorld} -> {now}: queue now saved under the new id.");
                    _loadedWorld = now;
                    Planner.RekeyWorld(now);
                }
            }
            return;
        }
        string key = WorldKey(server);
        _loadedWorld = key;
        int skipped = Planner.LoadWorld(key, ResolveItem);
        Log.Write($"Queue for world {key}: loaded {Planner.Count} entries" + (skipped > 0 ? $", skipped {skipped} whose items no longer exist (original kept as .bak)." : skipped < 0 ? " (saved file was unreadable, kept as .bak)." : "."));
    }

    private static string WorldKey(Session server)
    {
        string key = "world";
        try
        {
            var info = server.SessionComponents.TryGet<GameSaveInfoSessionComponent>();
            if (info != null)
                key = info.PersistentID != Guid.Empty ? info.PersistentID.ToString() : (string.IsNullOrWhiteSpace(info.SaveName) ? key : info.SaveName);

        }
        catch (Exception ex)
        {
            Log.Write($"Could not read the world id ({ex.Message}); using one shared queue file.");
        }
        return key;
    }

    /// <summary>Saved item GUID -> definition (needed to withdraw entries loaded from disk).</summary>
    private static bool ResolveItem(string id)
    {
        if (ItemDefs.ContainsKey(id))
            return true;
        if (!Guid.TryParse(id, out var guid))
            return false;
        if (Singleton<DefinitionManager>.Instance.TryGetDefinition(guid, out var d) && d is ItemDefinition item)
        {
            ItemDefs[id] = item;
            return true;
        }
        return false;
    }

    /// <summary>World unloaded: forget everything tied to it.</summary>
    public static void Reset()
    {
        if (_wasInWorld)
        {
            _wasInWorld = false;
            Planner.UnloadWorld();
            _loadedWorld = null;
            ItemDefs.Clear();
            Log.Write("Left the world: queue saved and unloaded.");
        }
        _loadedWorld = null;
        _lastClientCharacter = null;
        _loggedCharacter = false;
        _serverCharacter = null;
        Aim = AimState.None;
        UiOpen = false;
        PlannerHud.InWorld = false;
        PlannerHud.GameMenuOpen = false;
        lock (ClientLock)
            _clientHasCharacter = false;
        while (Requests.TryDequeue(out _)) { }
    }
}
