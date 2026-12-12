using System.Reflection;
using Keen.Game2.Client.GameSystems.Interaction;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Input;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>
/// Features:
///  - Planner: server/client Scene.Tick postfix - aim reading, queueing, withdrawing.
///  - Input:   raw key polling + a guarded InputContext.Dispatch prefix that blocks the game's
///             right/middle-mouse action only for a press the planner handled.
///  - HUD:     Avalonia overlay with the queue and notifications.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Planner = null!, Input = null!, Hud = null!;

    public static void Declare()
    {
        Planner = Feature.Define("Build planner (queue + withdraw)", f =>
        {
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
            PlannerGame.PrepaidItemsField = f.NeedField(typeof(CubeBlockComponent), "_prepaidItems");
            // Optional: degrade instead of switching the feature off.
            PlannerGame.UseActionField = Bind.Field(typeof(InteractorEntityComponent), "_useAction", out var why1);
            if (PlannerGame.UseActionField == null)
                Log.Write($"Conveyor-port detection off ({why1}); inventory blocks still work as access points.");
            var uiType = typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent);
            PlannerGame.TerminalScreenField = Bind.Field(uiType, "_terminalScreen", out _);
            PlannerGame.GameMenuField = Bind.Field(uiType, "_inGameMenuScreen", out _);
        });

        Input = Feature.Define("Planner keys", f =>
        {
            f.Prefix(typeof(InputContext), "Dispatch", typeof(Hooks), nameof(DispatchPrefix));
        }, Planner);

        Hud = Feature.Define("Planner HUD", f => { }, Planner);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        _ = PlannerConfig.Current; // load settings once, here, before the input/UI threads read them
        Input.Run(PlannerInput.EnsureSubscribed);
        // Touch Avalonia only once a world is loaded: using Dispatcher.UIThread before the game's UI
        // is up can bind it to the wrong thread (black main menu).
        Hud.Run(() =>
        {
            if (Sessions.Client != null && PlannerHud.InWorld)
                PlannerHud.EnsureStarted();
        });
        Planner.Run(() =>
        {
            if (Sessions.Client == null)
                PlannerGame.Reset();
        });
    }

    private static void SceneTickPostfix(Scene __instance) => PlannerGame.OnSceneTick(__instance);

    private static bool DispatchPrefix(InputActionDefinition action, ControlActivation activation) =>
        PlannerInput.ShouldDispatch(action, activation);
}

