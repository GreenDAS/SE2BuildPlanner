// The hand welder's "raw resources / components" mode, and turning a block's missing components
// into the ore the welder would craft them from.
//
// How the game does it (decompiled playtest 4.2.0.1563 and retail 4.1.1.97, 2026-12-17):
//   - The mode is IntegrityToolComponent.IntegrityToolMode { Component, Raw }. It is stored per
//     player, not on the tool, in IntegrityToolPerPlayerData (replicated to every client). Its Mode
//     is what the player picked; ModeOverride is a short automatic switch the welder makes while it
//     crafts, so the planner reads Mode (the player's preference).
//   - In Raw mode the welder crafts each missing component from ore in the player's backpack with a
//     recipe from its BackpackItemConverterDefinition (6 recipes in vanilla: Steel Plate, Steel
//     Tube, Glass, Electronic Parts, Motor, Construction Component), then welds the component in.
//     The block itself always holds components, never ore.
//   Queued blocks keep their needs as components. The queue follows the welder's CURRENT mode
//   (GreenDAS, 2026-12-17: switch on the fly): in Raw mode it shows, pulls and credits the recipe
//   inputs (ore) for every component the welder can craft, and keeps the others as components.
using System.Runtime.CompilerServices;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Production.ItemConverters;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>
/// Reads the local player's welder mode and loads the welder's recipes into <see cref="RawRecipes"/>.
/// Call it on the thread that owns the session passed in. Never throws.
/// </summary>
internal static class WelderMode
{
    // Every item the recipes use (outputs and inputs), so the planner can count and pull them.
    private static List<(string Id, ItemDefinition Def)>? _recipeItems;
    private static string _lastWhy = "";

    /// <summary>
    /// Reads the local player's welder mode: <paramref name="raw"/> true = raw resources. Returns
    /// false when it can't be read right now (keep the last known mode); the log says why, once.
    /// </summary>
    public static bool TryRead(Session session, out bool raw)
    {
        try
        {
            bool? mode = ReadRaw(session, out string why);
            raw = mode == true;
            if (mode == null)
                LogOnce(why);
            return mode != null;
        }
        catch (Exception ex)
        {
            LogOnce($"welder mode unreadable ({ex.GetType().Name})");
            raw = false;
            return false;
        }
    }

    /// <summary>The per-player data lookup, by the game's own player id (greensutil Player.Local).
    /// Null when it can't be read yet. Never inlined, so a game build without these types fails
    /// inside TryRead's catch.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool? ReadRaw(Session session, out string why)
    {
        var me = GreensUtil.Player.Local;
        if (me == null)
        {
            why = "greensutil doesn't know the local player yet";
            return null;
        }
        // A client session has IPerPlayerDataClient (replicated copy); the in-process server of a
        // single player game has the original IPerPlayerData.
        Keen.Game2.Simulation.GameSystems.Player.IPerPlayerData? data =
            session.Get<Keen.Game2.Simulation.GameSystems.Player.IPerPlayerDataClient>();
        if (data is Keen.Game2.Simulation.GameSystems.Player.IPerPlayerDataClient replicated && !replicated.IsReplicated)
        {
            // GetPerPlayerData asserts on a client before the data has arrived from the server.
            why = "per-player data not received yet";
            return null;
        }
        data ??= session.Get<Keen.Game2.Simulation.GameSystems.Player.IPerPlayerData>();
        if (data == null)
        {
            why = "no per-player data in this session";
            return null;
        }
        var tool = data.GetPerPlayerData<IntegrityToolPerPlayerData>(me.Id);
        why = "";
        if (tool == null)
        {
            why = "no welder data for the local player";
            return null;
        }
        return tool.Mode == IntegrityToolComponent.IntegrityToolMode.Raw;
    }

    /// <summary>
    /// Loads the welder's recipes into <see cref="RawRecipes"/> (once) and hands every item they use
    /// to <paramref name="register"/> (each call), so carried counts, pulls and names cover them.
    /// </summary>
    public static void EnsureRecipes(Action<string, ItemDefinition> register)
    {
        try
        {
            EnsureRecipesCore(register);
        }
        catch (Exception ex)
        {
            LogOnce($"welder recipes unreadable ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// The welder's crafting recipes by output item, from every BackpackItemConverterDefinition the
    /// game loaded (definitions exist on every client). The first recipe found for an item wins,
    /// the same as BackpackItemConverterDefinition.TryFindRecipeForItem. Never inlined so a missing
    /// game type fails inside EnsureRecipes' catch.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureRecipesCore(Action<string, ItemDefinition> register)
    {
        if (_recipeItems == null)
        {
            var table = new Dictionary<string, RawRecipe>();
            var items = new List<(string Id, ItemDefinition Def)>();
            foreach (var conv in Singleton<DefinitionManager>.Instance.GetDefinitionsOfType<BackpackItemConverterDefinition>())
                foreach (var recipe in conv.RecipeDefinitions)
                {
                    if (recipe.Outputs.Length == 0 || recipe.Outputs[0].Item is not { } output)
                        continue;
                    string outId = output.Guid.ToString();
                    if (table.ContainsKey(outId))
                        continue;
                    double perRun = 0;
                    foreach (var o in recipe.Outputs)
                        if (o.Item.Guid == output.Guid)
                            perRun += (double)o.Amount;
                    var inputs = new List<ItemNeed>();
                    foreach (var input in recipe.Inputs)
                    {
                        string id = input.Item.Guid.ToString();
                        inputs.Add(new ItemNeed(id, PlannerGame.ItemName(input.Item), (int)Math.Ceiling((double)input.Amount)));
                        items.Add((id, input.Item));
                    }
                    table[outId] = new RawRecipe(perRun, inputs);
                    items.Add((outId, output));
                }
            // Don't keep an empty result: the definitions may not be loaded yet. Try again next time.
            if (table.Count == 0)
                return;
            RawRecipes.Set(table);
            _recipeItems = items;
            Log.Write($"Welder recipes: {table.Count} component(s) can be crafted from raw resources ("
                      + string.Join(", ", table.Select(p => $"{PlannerGame.ItemName(items.First(i => i.Id == p.Key).Def)}: "
                          + string.Join(" + ", p.Value.Inputs.Select(i => $"{i.Amount} {i.Name}")) + $" -> {p.Value.PerRun:0.##}")) + ")");
        }
        foreach (var (id, def) in _recipeItems)
            register(id, def);
    }

    private static void LogOnce(string why)
    {
        if (why == _lastWhy)
            return;
        _lastWhy = why;
        Log.Write("Welder mode: " + why + ".");
    }
}
