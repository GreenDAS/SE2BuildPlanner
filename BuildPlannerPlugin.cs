// Entry point of the plugin. The game creates this class when it loads the DLL named in its
// -plugins: launch argument, keeps it alive for the whole run, and disposes it on exit.
using Keen.VRage.Core;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2BuildPlanner;

/// <summary>
/// SE2 prototype: BuildPlanner.
///
/// Recreates SE1's build planner: right mouse (holding a hand welder) on an unfinished or projected
/// block queues its missing components (max 16 blocks, planner.json); middle mouse at a conveyor port
/// or inventory block pulls them from the conveyor network into the character's inventory
/// (Ctrl+middle keeps the queue). A small HUD lists the queue. Keys rebind in keys.json.
///
/// Layout (keeps game updates cheap - see the skill's "Surviving game updates"):
///   Game\      the ONLY code that touches the game: feature declarations + hooks (Game\Hooks.cs)
///              and reads/writes of game state. A game update means fixing this folder.
///   *.cs       the prototype's own logic, on plain data. No Keen.* namespaces except math.
///   SE2Core\   shared core, vendored from the skill (log, sessions, features, compat). Don't edit.
///
/// Load: SpaceEngineers2.exe "-plugins:C:\path\to\SE2BuildPlanner.dll"
/// Log:  %APPDATA%\SpaceEngineers2\BuildPlanner\BuildPlanner*.log
///
/// How it starts up:
///   1. The constructor only opens the log and starts a 1-second timer (nothing else is safe yet).
///   2. Each timer tick runs Pump() on a thread-pool thread. Pump waits until the game engine
///      exists, then installs the Harmony patches once (Feature.InstallAll).
///   3. From then on, every second Pump queues one Tick onto the engine thread, which refreshes
///      the known game sessions and lets the plugin's features do their periodic work.
/// </summary>
public class BuildPlannerPlugin : IPlugin, IDisposable
{
    // Fires Pump() once a second on a background (thread-pool) thread.
    private readonly Timer _timer;
    // True once the Harmony patches have been installed (done only once per run).
    private bool _installed;
    // 1 while a Tick is waiting on the engine thread's queue, so we never queue a second one.
    private int _tickQueued;
    // Set when the game shuts the plugin down; volatile because several threads read it.
    private volatile bool _disposed;

    public BuildPlannerPlugin(PluginHost host)
    {
        // Keep the constructor tiny. The game relaunches itself once at startup, so this runs in
        // a bootstrapper process too, long before the engine or Avalonia exist. Never patch,
        // bind ports or touch game/Avalonia types here.
        Log.Init("BuildPlanner");
        Log.Write("Plugin loaded.");
        // First Pump after 2 seconds, then every second.
        _timer = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
    }

    /// <summary>Runs once a second on a timer thread. Installs the patches when the engine is up,
    /// then hands a Tick to the engine thread.</summary>
    private void Pump()
    {
        try
        {
            // Only the process that brings up the engine gets past this check.
            if (!_disposed && VRageCore.HasValue)
            {
                if (!_installed)
                {
                    _installed = true;
                    // Declares every feature, checks all its game hooks/members exist, then patches
                    // only the features that are complete. Logs one ON/OFF line per feature.
                    try { Feature.InstallAll(new HarmonyLib.Harmony("se2.BuildPlanner".ToLowerInvariant())); }
                    catch (Exception ex) { Log.Write($"Install failed: {ex}"); }
                }

                // Game state is only safe to touch on the engine thread: queue a 1 Hz tick there.
                // CompareExchange flips _tickQueued from 0 to 1 only if no tick is already waiting,
                // so a slow engine frame can't pile up several ticks.
                if (Interlocked.CompareExchange(ref _tickQueued, 1, 0) == 0)
                {
                    Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() =>
                    {
                        // Now on the engine thread. Allow the next tick to be queued.
                        Interlocked.Exchange(ref _tickQueued, 0);
                        if (_disposed)
                            return;
                        // Find the current client/server sessions (they change when a world loads or unloads).
                        try { Sessions.Refresh(); }
                        catch (Exception ex) { Log.Write($"Session refresh failed: {ex.Message}"); }
                        // The plugin's own once-a-second work (see Game\Hooks.cs).
                        global::SE2BuildPlanner.Game.Hooks.Tick();
                    });
                }
            }
        }
        catch (Exception ex)
        {
            // Never let an exception escape a timer thread: it would take the whole game down.
            Log.Write($"Pump error: {ex.Message}");
        }
        // Write any buffered log lines to disk.
        Log.Flush();
    }

    /// <summary>Called by the game on shutdown: stop the timer and close the log.</summary>
    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        try { global::SE2BuildPlanner.Game.PlannerInput.Unsubscribe(); } catch { }
        try { PlannerHud.Stop(); } catch { }
        Log.Close();
    }
}
