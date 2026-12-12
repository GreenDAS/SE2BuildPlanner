// Small HUD panel (Avalonia overlay). UI thread only; reads Planner.Hud snapshots.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using SE2Core;

namespace SE2BuildPlanner;

/// <summary>
/// The on-screen panel listing the queue and the components it needs. It is a semi-transparent
/// box added to the game window's overlay layer (above the game, ignores the mouse), and a timer
/// refreshes it four times a second from <see cref="Planner.Hud"/>.
/// </summary>
internal static class PlannerHud
{
    private static Border? _panel;          // the dark box
    private static StackPanel? _list;       // one text line per queue/component line
    private static TextBlock? _note;        // the yellow notification under the list
    private static DispatcherTimer? _timer; // UI-thread timer that calls Refresh()
    private static HudSnapshot? _shown;     // the snapshot currently drawn (skip redraws when unchanged)
    private static int _started;            // 1 once building has started (Interlocked guard)

    /// <summary>Visible only while in a world (set from the engine thread).</summary>
    public static volatile bool InWorld;

    /// <summary>Environment.TickCount64 of the last client world tick. Loading screens and the main
    /// menu stop the world ticking, so a stale value hides the panel straight away.</summary>
    public static long LastWorldTick;

    /// <summary>The in-game (Esc) menu is open: hide the panel.</summary>
    public static volatile bool GameMenuOpen;

    // True while the world has ticked within the last second.
    private static bool WorldLive => Environment.TickCount64 - Interlocked.Read(ref LastWorldTick) < 1000;

    /// <summary>Toggled by the HUD key.</summary>
    public static volatile bool Hidden;

    /// <summary>Safe from any thread; builds the overlay on the UI thread once.</summary>
    public static void EnsureStarted()
    {
        // Interlocked.Exchange sets _started to 1 and tells us if it already was: only the first caller builds.
        if (!PlannerConfig.Current.ShowHud || Interlocked.Exchange(ref _started, 1) == 1)
            return;
        // The game's UI isn't up yet: undo the flag and try again on a later tick.
        if (Application.Current == null)
        {
            Interlocked.Exchange(ref _started, 0);
            return;
        }
        Log.Write("HUD: starting overlay.");
        Dispatcher.UIThread.Post(() =>
        {
            try { Build(); }
            catch (Exception ex)
            {
                Log.Write($"HUD failed to start: {ex.Message}");
            }
        });
    }

    /// <summary>UI thread: creates the panel and its timer and adds them to the game window.</summary>
    private static void Build()
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window == null)
        {
            Interlocked.Exchange(ref _started, 0); // try again on the next tick
            return;
        }
        // The overlay layer draws above everything else in the window.
        var layer = OverlayLayer.GetOverlayLayer(window);
        if (layer == null)
        {
            Interlocked.Exchange(ref _started, 0);
            return;
        }

        // Build: a dark rounded box holding the list and the yellow notification line.
        var cfg = PlannerConfig.Current;
        _list = new StackPanel { Orientation = Avalonia.Layout.Orientation.Vertical };
        _note = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(255, 214, 120)),
            FontSize = cfg.HudFontSize,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 420,
            IsVisible = false,
        };
        var stack = new StackPanel { Orientation = Avalonia.Layout.Orientation.Vertical, Spacing = 2 };
        stack.Children.Add(_list);
        stack.Children.Add(_note);
        _panel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(150, 10, 14, 20)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 6),
            Child = stack,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        // Position from planner.json, measured from the window's top-right corner.
        Canvas.SetRight(_panel, cfg.HudRight);
        Canvas.SetTop(_panel, cfg.HudTop);
        layer.Children.Add(_panel);

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Refresh());
        _timer.Start();
        Log.Write("HUD overlay attached.");
    }

    /// <summary>UI thread, every 250 ms: show or hide the panel and redraw it when the queue changed.</summary>
    private static void Refresh()
    {
        try
        {
            Planner.ExpireNotification();
            var snap = Planner.Hud;
            // Show only in a running world, with no Esc menu, not hidden by the key, and with something to show.
            bool visible = InWorld && WorldLive && !GameMenuOpen && !Hidden && (snap.Lines.Count > 0 || snap.Notification != null);
            if (_panel == null || _list == null || _note == null)
                return;
            _panel.IsVisible = visible;
            if (!visible || ReferenceEquals(snap, _shown))
                return;
            _shown = snap;

            // Redraw: first line (the title) bold and a bit bigger; "ok" lines green, the rest white.
            double size = PlannerConfig.Current.HudFontSize;
            _list.Children.Clear();
            for (int i = 0; i < snap.Lines.Count; i++)
            {
                string line = snap.Lines[i];
                _list.Children.Add(new TextBlock
                {
                    Text = line,
                    FontSize = i == 0 ? size + 1 : size,
                    FontWeight = i == 0 ? FontWeight.Bold : FontWeight.Normal,
                    Foreground = new SolidColorBrush(line.StartsWith("  ok", StringComparison.Ordinal)
                        ? Color.FromRgb(140, 230, 140)
                        : Color.FromRgb(225, 232, 240)),
                });
            }
            _note.Text = snap.Notification ?? "";
            _note.IsVisible = snap.Notification != null;
        }
        catch (Exception ex)
        {
            Log.Write($"HUD refresh failed, HUD stopped: {ex.Message}");
            _timer?.Stop();
        }
    }

    /// <summary>Removes the panel from the window (safe from any thread).</summary>
    public static void Stop()
    {
        if (_panel == null)
            return; // never started: don't touch Avalonia
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                _timer?.Stop();
                if (_panel?.Parent is Panel p)
                    p.Children.Remove(_panel);
            }
            catch { }
        });
    }
}
