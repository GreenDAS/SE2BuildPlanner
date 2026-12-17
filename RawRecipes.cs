// The hand welder's raw-resource recipes, as plain data (no game types). Game\WelderMode.cs fills
// it from the game's definitions; the queue uses it to show, pull and credit raw resources.
namespace SE2BuildPlanner;

/// <summary>One welder recipe: one run makes <see cref="PerRun"/> of a component from <see cref="Inputs"/>
/// (raw resources, whole amounts per run).</summary>
internal sealed record RawRecipe(double PerRun, IReadOnlyList<ItemNeed> Inputs);

/// <summary>
/// The welder's recipes by component GUID. In raw resources mode the welder crafts these components
/// from raw resources in your backpack; any other component still has to be carried as a component.
/// </summary>
internal static class RawRecipes
{
    // Replaced as a whole, so readers on other threads always see a complete table.
    private static volatile IReadOnlyDictionary<string, RawRecipe> _byComponent = new Dictionary<string, RawRecipe>();

    /// <summary>Is the table filled yet?</summary>
    public static bool Loaded => _byComponent.Count > 0;

    /// <summary>Sets the whole table (component GUID -> recipe).</summary>
    public static void Set(IReadOnlyDictionary<string, RawRecipe> recipes) => _byComponent = recipes;

    /// <summary>The welder recipe for a component, if it has one.</summary>
    public static bool TryGet(string componentId, out RawRecipe recipe)
    {
        if (_byComponent.TryGetValue(componentId, out var r) && r.PerRun > 0)
        {
            recipe = r;
            return true;
        }
        recipe = null!;
        return false;
    }

    /// <summary>
    /// Turns component needs into what the welder uses in raw resources mode: for each component with
    /// a recipe, enough whole runs to make it, times the recipe's inputs; other components stay as
    /// they are. One line per item, in first-seen order.
    /// </summary>
    public static List<ItemNeed> ToRaw(IEnumerable<ItemNeed> components)
    {
        var order = new List<string>();
        var totals = new Dictionary<string, (string Name, int Amount)>();
        void Add(string id, string name, int amount)
        {
            if (amount <= 0)
                return;
            if (totals.TryGetValue(id, out var t))
                totals[id] = (t.Name, t.Amount + amount);
            else
            {
                totals[id] = (name, amount);
                order.Add(id);
            }
        }
        foreach (var n in components)
        {
            if (TryGet(n.Id, out var recipe))
            {
                int runs = (int)Math.Ceiling(n.Amount / recipe.PerRun);
                foreach (var input in recipe.Inputs)
                    Add(input.Id, input.Name, runs * input.Amount);
            }
            else
                Add(n.Id, n.Name, n.Amount);
        }
        return order.Select(id => new ItemNeed(id, totals[id].Name, totals[id].Amount)).ToList();
    }
}
