// Keys: read raw devices before the game processes input; block the game's own action for a press
// only when the planner handled it.
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner.Game;

/// <summary>
/// The planner's keys and what each press does (defaults, SE1 style):
///   Right mouse (with a welder, aiming at a block)   queue the block
///   Ctrl + right mouse                               remove one of that block type from the queue
///   Middle mouse (aiming at a conveyor port)         withdraw the queue's components
///   Ctrl + middle mouse                              withdraw a full set and keep the queue
///   Shift + middle mouse                             send the queue to production (Ctrl: 10 sets)
///   Numpad -   clear the queue      Numpad 0   remove the last block      Numpad +   show/hide the HUD
/// The keys are read on the input thread; the actual work is requested from PlannerGame, which
/// does it on the game's own thread.
/// </summary>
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

    // The keys, created once the input system exists.
    private static Key? _queue, _withdraw, _mod, _produce, _clear, _removeLast, _hud;
    private static InputDeviceManager? _subscribed;   // the input system we listen to
    // Windows virtual-key codes of the two modifiers (0 when the modifier is a mouse button).
    private static int _modVk, _produceVk;

    // Windows' own "is this key down right now?" call, used as a second check for modifiers.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    // Belt and braces for modifiers: the game window has focus whenever these are read (UiOpen gate).
    private static bool WinKeyDown(int vk) => vk != 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;

    // Game actions to block (GUID strings) and until when: set on a handled press, cleared on release.
    private static volatile HashSet<Guid> _swallow = new();
    private static bool _swallowQueue, _swallowWithdraw;   // true while that key's press is ours

    /// <summary>One rebindable key: its input, whether it's a mouse button, and whether it was
    /// down last frame (to detect the moment it's pressed).</summary>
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

        /// <summary>Is the key held down right now?</summary>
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
            return;   // already listening to this one
        // Resolve every key once (keys.json or the default).
        _queue ??= new Key("queue", QueueDefault);
        _withdraw ??= new Key("withdraw", WithdrawDefault);
        _mod ??= new Key("modifier", ModifierDefault);
        _produce ??= new Key("produceModifier", ProduceModifierDefault);
        _modVk = PluginKeys.IsMouse("modifier", ModifierDefault) ? 0 : PluginKeys.GetVirtualKey("modifier", ModifierDefault);
        _produceVk = PluginKeys.IsMouse("produceModifier", ProduceModifierDefault) ? 0 : PluginKeys.GetVirtualKey("produceModifier", ProduceModifierDefault);
        _clear ??= new Key("clearQueue", ClearDefault);
        _removeLast ??= new Key("removeLast", RemoveLastDefault);
        _hud ??= new Key("toggleHud", HudDefault);
        // Move our listener to this input system (it runs every frame before the game reads input).
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        dm.OnBeforeProcessInput += OnBeforeProcessInput;
        _subscribed = dm;
        Log.Write($"Keys: queue={PluginKeys.Label("queue", QueueDefault)}, withdraw={PluginKeys.Label("withdraw", WithdrawDefault)}, " +
                  $"modifier={PluginKeys.Label("modifier", ModifierDefault)} (+queue: remove block, +withdraw: keep queue), produce (with withdraw)={PluginKeys.Label("produceModifier", ProduceModifierDefault)}, clear={PluginKeys.Label("clearQueue", ClearDefault)}, remove-last={PluginKeys.Label("removeLast", RemoveLastDefault)}, " +
                  $"HUD={PluginKeys.Label("toggleHud", HudDefault)}");
    }

    /// <summary>Stop listening to the keyboard and mouse.</summary>
    public static void Unsubscribe()
    {
        if (_subscribed != null)
            _subscribed.OnBeforeProcessInput -= OnBeforeProcessInput;
        _subscribed = null;
    }

    /// <summary>Input thread, every frame, before the game handles input: read our keys, turn
    /// presses into requests, and decide which game actions to block this frame.</summary>
    private static void OnBeforeProcessInput(InputDeviceManager dm) => Hooks.Input.Run(() =>
    {
        if (_queue == null || _withdraw == null || _mod == null || _produce == null || _clear == null || _removeLast == null || _hud == null)
            return;

        // Read every key every frame, so each one's "was down" state stays correct.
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

        // Only act while playing: not in a menu, the terminal or chat, and only inside a world.
        if (!PlannerGame.UiOpen && PlannerHud.InWorld)
        {
            // What the player is looking at, as last worked out on the game thread.
            var aim = PlannerGame.Aim;
            bool mod = _mod.Read(dm) || WinKeyDown(_modVk);
            bool produce = _produce.Read(dm) || WinKeyDown(_produceVk); // Shift+withdraw: send the queue to assemblers (SE1)
            if (queuePressed && mod)
                Log.Write($"Remove pressed (Ctrl + queue key): aiming at a queueable block with a welder = {aim.CanUnqueue} ({aim.Label}).");
            // Queue key: queue the aimed block, or with the modifier remove one of it. Only block the
            // game's own right-click when we actually did something with it.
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
            // Withdraw key at a conveyor port with something queued: produce (Shift) or withdraw.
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
            // The numpad keys only change the plugin's own queue and HUD, so they run right here.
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

        // Publish which game actions to block this frame (read by ShouldDispatch). A new set is
        // swapped in whole, so the other thread never sees it half built.
        var set = new HashSet<Guid>();
        if (_swallowQueue)
            AddAll(set, PlannerConfig.Current.SwallowOnQueue);
        if (_swallowWithdraw)
            AddAll(set, PlannerConfig.Current.SwallowOnWithdraw);
        _swallow = set;
    });

    /// <summary>Adds the action GUIDs from planner.json to the set (bad entries are skipped).</summary>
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
