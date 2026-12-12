// Keys: read raw devices before the game processes input; block the game's own action for a press
// only when the planner handled it.
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

internal static class PlannerInput
{
    // Defaults; players rebind them in keys.json next to the DLL.
    private const string QueueDefault = "Mouse::Right";
    private const string WithdrawDefault = "Mouse::Middle";
    // The keyboard reports the generic CTRL/SHIFT keys (VK 17/16); "LeftControl" never reads as down.
    private const string ModifierDefault = "Keyboard::Control";
    private const string ProduceModifierDefault = "Keyboard::Shift";
    private const string ClearDefault = "Keyboard::NumpadSubtract";
    private const string RemoveLastDefault = "Keyboard::Numpad0";
    private const string HudDefault = "Keyboard::NumpadAdd";

    private static Key? _queue, _withdraw, _mod, _produce, _clear, _removeLast, _hud;
    private static InputDeviceManager? _subscribed;
    private static int _modVk, _produceVk;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    // Belt and braces for modifiers: the game window has focus whenever these are read (UiOpen gate).
    private static bool WinKeyDown(int vk) => vk != 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;

    // Game actions to block (GUID strings) and until when: set on a handled press, cleared on release.
    private static volatile HashSet<Guid> _swallow = new();
    private static bool _swallowQueue, _swallowWithdraw;

    private sealed class Key(string id, string def)
    {
        public readonly DigitalInput Input = PluginKeys.Get(id, def);
        public readonly bool Mouse = PluginKeys.IsMouse(id, def);
        public bool Down;

        /// <summary>Updates state; true on the frame the key goes down.</summary>
        public bool Pressed(InputDeviceManager dm)
        {
            bool now = Read(dm);
            bool pressed = now && !Down;
            Down = now;
            return pressed;
        }

        public bool Read(InputDeviceManager dm)
        {
            var device = Mouse ? dm.Mouse : dm.Keyboard;
            return device != null && device.GetDigitalState(Input);
        }
    }

    /// <summary>Engine thread, from the 1 Hz tick: subscribe once the input system exists.</summary>
    public static void EnsureSubscribed()
    {
        InputDeviceManager? dm;
        try { dm = Singleton<InputDeviceManager>.Instance; }
        catch { return; } // input system not up yet - try again next tick
        if (dm == null || ReferenceEquals(dm, _subscribed))
            return;
        _queue ??= new Key("queue", QueueDefault);
        _withdraw ??= new Key("withdraw", WithdrawDefault);
        _mod ??= new Key("modifier", ModifierDefault);
        _produce ??= new Key("produceModifier", ProduceModifierDefault);
        _modVk = PluginKeys.IsMouse("modifier", ModifierDefault) ? 0 : PluginKeys.GetVirtualKey("modifier", ModifierDefault);
        _produceVk = PluginKeys.IsMouse("produceModifier", ProduceModifierDefault) ? 0 : PluginKeys.GetVirtualKey("produceModifier", ProduceModifierDefault);
        _clear ??= new Key("clearQueue", ClearDefault);
        _removeLast ??= new Key("removeLast", RemoveLastDefault);
        _hud ??= new Key("toggleHud", HudDefault);
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        dm.OnBeforeProcessInput += OnBeforeProcessInput;
        _subscribed = dm;
        Log.Write($"Keys: queue={PluginKeys.Label("queue", QueueDefault)}, withdraw={PluginKeys.Label("withdraw", WithdrawDefault)}, " +
                  $"modifier={PluginKeys.Label("modifier", ModifierDefault)} (+queue: remove block, +withdraw: keep queue), produce (with withdraw)={PluginKeys.Label("produceModifier", ProduceModifierDefault)}, clear={PluginKeys.Label("clearQueue", ClearDefault)}, remove-last={PluginKeys.Label("removeLast", RemoveLastDefault)}, " +
                  $"HUD={PluginKeys.Label("toggleHud", HudDefault)}");
    }

    public static void Unsubscribe()
    {
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        _subscribed = null;
    }

    private static void OnBeforeProcessInput(InputDeviceManager dm) => Hooks.Input.Run(() =>
    {
        if (_queue == null || _withdraw == null || _mod == null || _produce == null || _clear == null || _removeLast == null || _hud == null)
            return;

        bool queuePressed = _queue.Pressed(dm);
        bool withdrawPressed = _withdraw.Pressed(dm);
        bool clearPressed = _clear.Pressed(dm);
        bool removeLastPressed = _removeLast.Pressed(dm);
        bool hudPressed = _hud.Pressed(dm);

        // Release ends the block on the game's action for that key.
        if (_swallowQueue && !_queue.Down)
            _swallowQueue = false;
        if (_swallowWithdraw && !_withdraw.Down)
            _swallowWithdraw = false;

        if (!PlannerGame.UiOpen && PlannerHud.InWorld)
        {
            var aim = PlannerGame.Aim;
            bool mod = _mod.Read(dm) || WinKeyDown(_modVk);
            bool produce = _produce.Read(dm) || WinKeyDown(_produceVk); // Shift+withdraw: send the queue to assemblers (SE1)
            if (queuePressed && mod)
                Log.Write($"Remove pressed (Ctrl + queue key): aiming at a queueable block with a welder = {aim.CanUnqueue} ({aim.Label}).");
            if (queuePressed)
            {
                if (mod && aim.CanUnqueue)
                {
                    PlannerGame.Request(RequestKind.Unqueue);
                    _swallowQueue = true;
                }
                else if (!mod && aim.CanQueue)
                {
                    PlannerGame.Request(RequestKind.Queue);
                    _swallowQueue = true;
                }
            }
            if (withdrawPressed && produce && aim.AtPort && Planner.Count > 0)
            {
                Log.Write($"Produce pressed: {(mod ? "10 sets" : "1 set")}.");
                PlannerGame.Request(mod ? RequestKind.Produce10 : RequestKind.Produce);
                _swallowWithdraw = true;
            }
            else if (withdrawPressed && aim.AtPort && Planner.Count > 0)
            {
                Log.Write($"Withdraw pressed: modifier {(mod ? "down - keep queue" : "up")}.");
                PlannerGame.Request(mod ? RequestKind.WithdrawKeep : RequestKind.Withdraw);
                _swallowWithdraw = true;
            }
            if (clearPressed && Planner.Count > 0)
            {
                Planner.Clear();
                Planner.Notify("Build planner cleared");
            }
            if (removeLastPressed)
            {
                string? removed = Planner.RemoveLast();
                Planner.Notify(removed != null ? $"Removed {removed} from the queue" : "Build planner queue is empty");
            }
            if (hudPressed)
                PlannerHud.Hidden = !PlannerHud.Hidden;
        }

        var set = new HashSet<Guid>();
        if (_swallowQueue)
            AddAll(set, PlannerConfig.Current.SwallowOnQueue);
        if (_swallowWithdraw)
            AddAll(set, PlannerConfig.Current.SwallowOnWithdraw);
        _swallow = set;
    });

    private static void AddAll(HashSet<Guid> set, List<string> ids)
    {
        foreach (var s in ids)
            if (Guid.TryParse(s, out var g))
                set.Add(g);
    }

    /// <summary>Harmony prefix on internal InputContext.Dispatch. Returns false only for the game
    /// action of a press the planner handled; End/Cancel always pass so nothing stays stuck.</summary>
    public static bool ShouldDispatch(InputActionDefinition action, ControlActivation activation)
    {
        var set = _swallow;
        if (set.Count == 0 || activation == ControlActivation.End || activation == ControlActivation.Cancel)
            return true;
        return !set.Contains(action.Guid);
    }
}
