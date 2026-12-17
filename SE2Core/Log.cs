// SE2Core - shared prototype core. VENDORED from the prototype-engineers skill (core\).
//
// LOCAL PATCH (SE2BuildPlanner, copied from StayCrouchedMP 2026-12-17; not from the skill):
//  - 2026-12-15: one log file per plugin, overwritten each launch (Dan's rule).
//  - 2026-12-15 (greensutil move): the log itself now lives in greensutil (GreensUtil.PluginLog). This
//    file keeps the members SE2Core uses (Init, Write, Flush, Close, Short, Path) and forwards them.
//    If GreensUtil.dll can't be loaded at all, lines still go to the same file, written directly, so
//    the "put GreensUtil.dll first" message can be read.
// A core update from the skill would overwrite this file: re-apply the patch.
using System.Runtime.CompilerServices;

namespace SE2Core;

/// <summary>
/// SE2Core's log, forwarding to greensutil's <c>PluginLog</c>:
/// %APPDATA%\SpaceEngineers2\&lt;Short&gt;\&lt;Short&gt;.log, one file, started empty each launch.
/// Any thread may call <see cref="Write"/>. Logging is best-effort and never throws.
/// </summary>
internal static class Log
{
    // The greensutil PluginLog, kept as object so this class never needs GreensUtil.dll to load.
    // Null when greensutil couldn't be loaded: then the fallback writer below is used.
    private static object? _greensLog;
    private static readonly object FallbackGate = new();
    private static bool _fallbackStarted;

    public static string Short { get; private set; } = "Plugin";
    public static string? Path { get; private set; }

    public static void Init(string shortName)
    {
        Short = shortName;
        Path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", shortName, shortName + ".log");
        try { _greensLog = ViaGreens.Open(shortName); }
        catch (Exception) { _greensLog = null; }   // GreensUtil.dll missing: fallback writer
    }

    /// <summary>Queue a line. Prefixed with the time and [Short] automatically.</summary>
    public static void Write(string message)
    {
        var log = _greensLog;
        if (log != null)
        {
            try { ViaGreens.Write(log, message); return; }
            catch (Exception) { }
        }
        WriteDirect($"{DateTime.Now:HH:mm:ss.fff} [{Short}] {message}");
    }

    /// <summary>Write queued lines to disk now (the plugin's pump calls this once a second).</summary>
    public static void Flush()
    {
        var log = _greensLog;
        if (log == null)
            return;
        try { ViaGreens.Flush(log); }
        catch (Exception) { }
    }

    /// <summary>Game shutdown. greensutil closes the file itself; this only writes what is left.</summary>
    public static void Close() => Flush();

    /// <summary>Only used when GreensUtil.dll can't be loaded: write the line straight to the same file
    /// (emptied on the first line, like PluginLog does).</summary>
    private static void WriteDirect(string line)
    {
        if (Path == null)
            return;
        lock (FallbackGate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                if (_fallbackStarted)
                    File.AppendAllText(Path, line + Environment.NewLine);
                else
                {
                    File.WriteAllText(Path, line + Environment.NewLine);
                    _fallbackStarted = true;
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>The only code here that names greensutil types. Each method is never inlined, so a missing
    /// GreensUtil.dll fails inside the caller's try/catch instead of when the caller is compiled.</summary>
    private static class ViaGreens
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Open(string name) => GreensUtil.PluginLog.For(name);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Write(object log, string message) => ((GreensUtil.PluginLog)log).Write(message);

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Flush(object log) => ((GreensUtil.PluginLog)log).Flush();
    }
}
