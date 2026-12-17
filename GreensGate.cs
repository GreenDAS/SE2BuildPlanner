// Waits for greensutil (the shared helper plugin) before the plugin starts. One job only.
using System.Runtime.CompilerServices;
using SE2Core;

namespace SE2BuildPlanner;

/// <summary>
/// Is greensutil loaded and ready? SE2BuildPlanner uses greensutil (its log, the game sessions and more), so it
/// installs nothing until this says yes.
///
/// GreensUtil.dll must come first in the -plugins: launch line. greensutil sets Greens.Ready a second
/// or so after the engine is up. The plugin's pump calls <see cref="Check"/> once a second, but only
/// after the engine is up, so a slow start never counts as a miss.
///
/// Dan's rule: up to <see cref="MaxTries"/> failed checks, each one logged, then give up and log
/// "put GreensUtil.dll first". A greensutil that is loaded but not ready yet is not a failure: it is
/// on its way (it gets ready on its next pump).
/// </summary>
internal sealed class GreensGate
{
    /// <summary>Failed checks before giving up (Dan's rule: 5).</summary>
    public const int MaxTries = 5;

    private int _tries;

    /// <summary>True once greensutil said it is ready. Stays true.</summary>
    public bool Ready { get; private set; }

    /// <summary>True after <see cref="MaxTries"/> failed checks: greensutil isn't there; the plugin stays off.</summary>
    public bool GaveUp { get; private set; }

    /// <summary>One check (timer thread, once a second, engine up). True when greensutil is ready.</summary>
    public bool Check()
    {
        if (Ready)
            return true;
        if (GaveUp)
            return false;
        string why;
        try
        {
            if (ReadyCore())
            {
                Ready = true;
                Log.Write($"greensutil {VersionCore()} is ready{(_tries > 0 ? $" (after {_tries} failed check(s))" : "")}.");
                return true;
            }
            if (LoadedCore())
                return false;   // loaded, ready within a second: not a failure
            why = "GreensUtil.dll is loaded but its plugin class never ran (it isn't in the -plugins: line)";
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or BadImageFormatException)
        {
            why = $"GreensUtil.dll couldn't be loaded ({ex.GetType().Name})";
        }
        _tries++;
        if (_tries < MaxTries)
        {
            Log.Write($"greensutil not ready, try {_tries} of {MaxTries}: {why}. Trying again.");
            return false;
        }
        GaveUp = true;
        Log.Write($"greensutil not ready, try {_tries} of {MaxTries}: {why}. Giving up: SE2BuildPlanner is OFF. " +
                  "Put GreensUtil.dll first in the -plugins: line.");
        return false;
    }

    // Each greensutil call in its own never-inlined method, so a missing GreensUtil.dll throws inside
    // Check's try/catch, not when Check is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool ReadyCore() => GreensUtil.Greens.Ready;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool LoadedCore() => GreensUtil.Greens.Loaded;
    [MethodImpl(MethodImplOptions.NoInlining)] private static string VersionCore() => GreensUtil.Greens.Version;
}
