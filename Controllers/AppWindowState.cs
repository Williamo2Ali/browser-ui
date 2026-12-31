using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace BrowserUI;

// Per-app-window bounds memory (social platform windows and installed
// app windows alike): each launched window remembers its own size and
// position, restored the next time it is opened. Explicit rules, same
// spirit as the main window's Restore/SaveWindowBounds:
//   * Only Normal (Restored) geometry is ever captured — Maximized,
//     Minimized and Fullscreen changes never overwrite it; the last
//     Normal rect is persisted when the window leaves Normal and on
//     close, and debounced (300ms) while dragging/resizing.
//   * On restore the rect is clamped to the current display: at
//     least 300x300, at most the display's work area, and shifted
//     back fully inside the visible area.
// Persistence is a direct synchronous write to global.db
// (app_window_states, see AppStore) — never a deferred no-op.
public sealed partial class MainWindow
{
    private Dictionary<string, (int X, int Y, int Width, int Height)>? _appWindowStates;

    private Dictionary<string, (int X, int Y, int Width, int Height)> AppWindowStates =>
        _appWindowStates ??= _store.LoadAppWindowStates();

    private void ForgetAppWindowState(string appId)
    {
        _appWindowStates?.Remove(appId);
        _store.DeleteAppWindowState(appId);
    }

    // Clamp a saved rect onto the display it belongs to (the one under
    // its center, else the first display): size between 300px and the
    // work area, position pulled fully inside that work area.
    private static RectInt32 ClampAppWindowRect(RectInt32 rect)
    {
        int w = Math.Max(300, rect.Width);
        int h = Math.Max(300, rect.Height);
        int x = rect.X;
        int y = rect.Y;
        try
        {
            var areas = DisplayArea.FindAll();
            RectInt32 work = default;
            bool found = false;
            int cx = rect.X + rect.Width / 2;
            int cy = rect.Y + rect.Height / 2;
            foreach (var area in areas)
            {
                var a = area.WorkArea;
                if (cx >= a.X && cx < a.X + a.Width && cy >= a.Y && cy < a.Y + a.Height)
                {
                    work = a;
                    found = true;
                    break;
                }
            }
            if (!found && areas.Count > 0)
            {
                work = areas[0].WorkArea;
                found = true;
            }
            if (found)
            {
                w = Math.Clamp(w, 300, Math.Max(300, work.Width));
                h = Math.Clamp(h, 300, Math.Max(300, work.Height));
                x = Math.Clamp(x, work.X, Math.Max(work.X, work.X + work.Width - w));
                y = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - h));
            }
        }
        catch { } // display lookup unavailable: keep the 300px floor only
        return new RectInt32(x, y, Math.Max(300, w), Math.Max(300, h));
    }

    // Capture this window's Normal bounds from now on. The latest
    // Normal rect is kept in memory; it is written to global.db when
    // the window leaves Normal, debounced while it moves/resizes, and
    // one final time on close (all synchronous writes).
    private void WireAppWindowState(Window win, AppWindow appWin, string appId)
    {
        RectInt32? lastNormal = null;
        var timer = win.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.IsRepeating = false;

        void Persist()
        {
            if (lastNormal is { } r && r.Width >= 300 && r.Height >= 300)
            {
                AppWindowStates[appId] = (r.X, r.Y, r.Width, r.Height);
                _store.SaveAppWindowState(appId, r.X, r.Y, r.Width, r.Height);
            }
        }

        RectInt32 CurrentRect() => new(appWin.Position.X, appWin.Position.Y, appWin.Size.Width, appWin.Size.Height);

        timer.Tick += (_, _) => Persist();
        appWin.Changed += (_, e) =>
        {
            bool normal = (appWin.Presenter as OverlappedPresenter)?.State == OverlappedPresenterState.Restored;
            if (normal && (e.DidPositionChange || e.DidSizeChange || e.DidPresenterChange))
            {
                lastNormal = CurrentRect();
                timer.Stop();
                timer.Start();
            }
            else if (!normal && e.DidPresenterChange && lastNormal is not null)
            {
                // Leaving Normal (maximize/minimize/fullscreen): flush
                // the last Normal rect now — it is the one to restore.
                timer.Stop();
                Persist();
            }
        };
        win.Closed += (_, _) =>
        {
            timer.Stop();
            if ((appWin.Presenter as OverlappedPresenter)?.State == OverlappedPresenterState.Restored)
                lastNormal = CurrentRect();
            Persist();
        };
    }
}
