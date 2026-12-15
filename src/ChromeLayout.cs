using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Displayd;

internal sealed record LiveWindow(IntPtr Hwnd, string Title, int Desktop, Native.WINDOWPLACEMENT Placement, string Monitor);

/// <summary>
/// Watches Chrome. While Chrome runs it keeps a saved copy of where every Chrome window is
/// (virtual desktop, monitor, size, maximised). When Chrome starts and restores its session,
/// it puts each window back on the desktop/monitor it was on.
/// </summary>
internal sealed class ChromeLayout : IDisposable
{
    private readonly VirtualDesktops _vd;
    private readonly Func<AppSettings> _settings;
    private readonly Action<string> _notify;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };

    private readonly Dictionary<uint, bool> _isChromePid = new();

    private bool _chromeRunning;
    private string? _prevSignature;
    private string? _committedSignature;

    // Arrange-on-start state
    private bool _pendingArrange;
    private DateTime _chromeStartedAt;
    private string? _prevTitleSignature;
    private int _stableTicks;
    private DateTime _noSaveUntil = DateTime.MinValue;

    public ChromeLayout(VirtualDesktops vd, Func<AppSettings> settings, Action<string> notify)
    {
        _vd = vd;
        _settings = settings;
        _notify = notify;
        _timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        // If Chrome is already open when Displayd starts, don't rearrange it.
        _chromeRunning = FindChromeWindows().Count > 0;
        _timer.Start();
    }

    // ------------------------------------------------------------------ enumeration

    private bool IsChrome(uint pid)
    {
        if (_isChromePid.TryGetValue(pid, out bool v)) return v;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            v = string.Equals(p.ProcessName, "chrome", StringComparison.OrdinalIgnoreCase);
        }
        catch { v = false; }
        if (_isChromePid.Count > 500) _isChromePid.Clear();
        _isChromePid[pid] = v;
        return v;
    }

    public List<IntPtr> FindChromeWindows()
    {
        var result = new List<IntPtr>();
        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd)) return true;
            if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return true;
            if ((Native.ExStyle(hwnd) & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (Native.GetClass(hwnd) != "Chrome_WidgetWin_1") return true;
            if (string.IsNullOrWhiteSpace(Native.GetTitle(hwnd))) return true;
            var wp = Native.GetPlacement(hwnd);
            if (wp.rcNormalPosition.Width < 200 || wp.rcNormalPosition.Height < 150) return true;
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!IsChrome(pid)) return true;
            result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public List<LiveWindow> Snapshot()
    {
        var hwnds = FindChromeWindows();
        if (hwnds.Count == 0) return new();
        var ids = _vd.GetDesktopIds();
        return hwnds.Select(h =>
        {
            var wp = Native.GetPlacement(h);
            var monitor = Screen.FromRectangle(wp.rcNormalPosition.ToRectangle()).DeviceName;
            return new LiveWindow(h, Native.GetTitle(h), _vd.GetWindowDesktopNumber(h, ids), wp, monitor);
        }).ToList();
    }

    private static string Signature(IEnumerable<LiveWindow> ws) => string.Join("|", ws
        .OrderBy(w => w.Hwnd.ToInt64())
        .Select(w => $"{w.Hwnd}:{w.Desktop}:{w.Placement.showCmd}:{w.Placement.rcNormalPosition.Left},{w.Placement.rcNormalPosition.Top},{w.Placement.rcNormalPosition.Right},{w.Placement.rcNormalPosition.Bottom}"));

    // ------------------------------------------------------------------ timer

    private void Tick()
    {
        try { TickCore(); }
        catch (Exception ex) { Store.Log("Tick error: " + ex); }
    }

    private void TickCore()
    {
        var s = _settings();
        var hwnds = FindChromeWindows();

        if (hwnds.Count == 0)
        {
            if (_chromeRunning) Store.Log("Chrome closed.");
            _chromeRunning = false;
            _pendingArrange = false;
            _prevSignature = null;
            return;
        }

        if (!_chromeRunning)
        {
            _chromeRunning = true;
            Store.Log($"Chrome started ({hwnds.Count} window(s)).");
            if (s.AutoArrangeOnChromeStart && Store.LoadLayout() is { Windows.Count: > 0 })
            {
                _pendingArrange = true;
                _chromeStartedAt = DateTime.Now;
                _prevTitleSignature = null;
                _stableTicks = 0;
            }
        }

        if (_pendingArrange)
        {
            // Wait for Chrome to finish restoring its windows and for their titles to settle.
            var titleSig = string.Join("|", hwnds.OrderBy(h => h.ToInt64()).Select(h => h + "=" + Native.GetTitle(h)));
            _stableTicks = titleSig == _prevTitleSignature ? _stableTicks + 1 : 0;
            _prevTitleSignature = titleSig;
            var elapsed = DateTime.Now - _chromeStartedAt;
            var saved = Store.LoadLayout();
            bool allBack = saved != null && hwnds.Count >= saved.Windows.Count;

            if ((_stableTicks >= 2 && elapsed.TotalSeconds >= 4 && allBack) ||
                (_stableTicks >= 3 && elapsed.TotalSeconds >= 8) ||
                elapsed.TotalSeconds >= 30)
            {
                _pendingArrange = false;
                Arrange(automatic: true);
            }
            return; // never save while Chrome is still restoring
        }

        if (!s.AutoSaveChromeLayout || DateTime.Now < _noSaveUntil) return;

        // Save only once a layout has been the same for two ticks in a row. When you quit
        // Chrome, its windows disappear within a second, so a half-closed state never gets saved.
        var snap = Snapshot();
        var sig = Signature(snap);
        if (sig == _prevSignature && sig != _committedSignature && snap.Count > 0)
        {
            Commit(snap);
            _committedSignature = sig;
        }
        _prevSignature = sig;
    }

    private static void Commit(List<LiveWindow> snap)
    {
        var layout = new SavedLayout
        {
            SavedAt = DateTime.Now,
            Windows = snap.Select(w => new SavedWindow
            {
                Title = w.Title,
                Desktop = Math.Max(0, w.Desktop),
                Monitor = w.Monitor,
                ShowCmd = w.Placement.showCmd,
                Normal = w.Placement.rcNormalPosition,
            }).ToList(),
        };
        Store.SaveLayout(layout);
    }

    /// <summary>Saves the current Chrome layout immediately.</summary>
    public int SaveNow()
    {
        var snap = Snapshot();
        if (snap.Count == 0) return 0;
        Commit(snap);
        _committedSignature = Signature(snap);
        Store.Log($"Layout saved manually ({snap.Count} windows).");
        return snap.Count;
    }

    // ------------------------------------------------------------------ arrange

    private static readonly Regex Counter = new(@"^\(\d+\+?\)\s*|\d+", RegexOptions.Compiled);
    private const string ChromeSuffix = " - Google Chrome";

    private static string Normalize(string title)
    {
        if (title.EndsWith(ChromeSuffix)) title = title[..^ChromeSuffix.Length];
        return Counter.Replace(title, "").Trim().ToLowerInvariant();
    }

    private static int Score(SavedWindow s, LiveWindow w)
    {
        int score = 0;
        if (s.Title == w.Title) score += 100;
        else
        {
            var a = Normalize(s.Title);
            var b = Normalize(w.Title);
            if (a.Length > 0 && a == b) score += 80;
            else
            {
                var ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                var tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                if (ta.Count > 0 && tb.Count > 0)
                    score += (int)(60.0 * ta.Intersect(tb).Count() / ta.Union(tb).Count());
            }
        }
        var r = w.Placement.rcNormalPosition;
        var n = s.Normal;
        if (r.Left == n.Left && r.Top == n.Top && r.Right == n.Right && r.Bottom == n.Bottom) score += 30;
        else if (w.Monitor == s.Monitor) score += 10;
        if (w.Placement.showCmd == s.ShowCmd) score += 5;
        return score;
    }

    /// <summary>Puts Chrome windows back where the saved layout says.</summary>
    public string Arrange(bool automatic)
    {
        var saved = Store.LoadLayout();
        if (saved == null || saved.Windows.Count == 0) return "No saved layout yet.";

        var live = Snapshot();
        if (live.Count == 0) return "Chrome isn't open.";

        // Greedy best-match between saved slots and open windows.
        var pairs = new List<(SavedWindow s, LiveWindow w, int score)>();
        foreach (var s in saved.Windows)
            foreach (var w in live)
                pairs.Add((s, w, Score(s, w)));

        var usedS = new HashSet<SavedWindow>();
        var usedW = new HashSet<IntPtr>();
        var matches = new List<(SavedWindow s, LiveWindow w)>();
        foreach (var p in pairs.OrderByDescending(p => p.score))
        {
            if (usedS.Contains(p.s) || usedW.Contains(p.w.Hwnd)) continue;
            usedS.Add(p.s); usedW.Add(p.w.Hwnd);
            matches.Add((p.s, p.w));
        }

        int neededDesktops = matches.Count == 0 ? 1 : matches.Max(m => m.s.Desktop) + 1;
        _vd.EnsureDesktopCount(neededDesktops);
        int current = Math.Max(0, _vd.GetCurrentDesktopNumber());

        // Pass 1: bring windows to the current desktop and size/position them.
        // (Maximising a window that sits on another desktop would make Windows jump to that desktop.)
        foreach (var (s, w) in matches)
        {
            if (w.Desktop != current && w.Desktop >= 0) _vd.MoveWindowToDesktop(w.Hwnd, current);

            var wp = w.Placement;
            wp.length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>();
            wp.flags = 0;
            wp.rcNormalPosition = s.Normal;
            wp.showCmd = s.ShowCmd switch
            {
                Native.SW_SHOWMAXIMIZED => Native.SW_SHOWMAXIMIZED,
                Native.SW_SHOWMINIMIZED => Native.SW_SHOWMINIMIZED,
                _ => Native.SW_SHOWNORMAL,
            };
            Native.SetWindowPlacement(w.Hwnd, ref wp);
        }

        // Pass 2: send each window to its desktop.
        int moved = 0, failed = 0;
        foreach (var (s, w) in matches)
        {
            if (s.Desktop == current) { moved++; continue; }
            if (_vd.MoveWindowToDesktop(w.Hwnd, s.Desktop)) moved++;
            else failed++;
        }

        _noSaveUntil = DateTime.Now.AddSeconds(5);
        _committedSignature = null;

        var desktops = matches.Select(m => m.s.Desktop).Distinct().Count();
        var msg = failed == 0
            ? $"Arranged {moved} Chrome window(s) across {desktops} desktop(s)."
            : $"Arranged {moved} Chrome window(s); {failed} couldn't be moved to their desktop ({_vd.LastError}).";
        if (live.Count > matches.Count) msg += $" {live.Count - matches.Count} new window(s) left as they were.";
        Store.Log((automatic ? "Auto-arrange: " : "Arrange: ") + msg);
        if (automatic) _notify(msg);
        return msg;
    }

    public void Dispose() => _timer.Dispose();
}
