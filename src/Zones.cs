using System.Drawing.Drawing2D;

namespace Displayd;

/// <summary>
/// Splits monitors into side-by-side zones and snaps windows into them,
/// with hotkeys (Ctrl+Alt+1..9, Ctrl+Alt+Left/Right) or by holding Shift while dragging.
/// </summary>
internal sealed class ZoneManager : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly HotkeyWindow _hotkeys;
    private readonly ZoneOverlay _overlay = new();
    private readonly System.Windows.Forms.Timer _dragTimer = new() { Interval = 40 };
    private readonly Native.WinEventDelegate _hookProc; // kept as a field so it isn't garbage-collected
    private IntPtr _hook;
    private IntPtr _dragHwnd;
    private int _hoverZone = -1;
    private Rectangle _hoverRect;

    public ZoneManager(Func<AppSettings> settings)
    {
        _settings = settings;
        _hotkeys = new HotkeyWindow(OnHotkey);
        _hookProc = OnWinEvent;
        _dragTimer.Tick += (_, _) => DragTick();
    }

    public void Apply()
    {
        var s = _settings();
        _hotkeys.UnregisterAll();
        if (s.ZonesEnabled)
        {
            for (int i = 1; i <= 9; i++)
                _hotkeys.Register(i, Native.MOD_CONTROL | Native.MOD_ALT, (uint)(Keys.D0 + i));
            _hotkeys.Register(20, Native.MOD_CONTROL | Native.MOD_ALT, (uint)Keys.Left);
            _hotkeys.Register(21, Native.MOD_CONTROL | Native.MOD_ALT, (uint)Keys.Right);
        }

        bool wantHook = s.ZonesEnabled && s.ShiftDragSnapping;
        if (wantHook && _hook == IntPtr.Zero)
        {
            _hook = Native.SetWinEventHook(Native.EVENT_SYSTEM_MOVESIZESTART, Native.EVENT_SYSTEM_MOVESIZEEND,
                IntPtr.Zero, _hookProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        }
        else if (!wantHook && _hook != IntPtr.Zero)
        {
            Native.UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
    }

    // ------------------------------------------------------------------ geometry

    public static ZoneLayout? LayoutFor(AppSettings s, Screen screen)
    {
        var byName = s.Zones.FirstOrDefault(z => z.Monitor == screen.DeviceName);
        if (byName != null && (byName.Width == 0 || byName.Width == screen.Bounds.Width)) return byName;
        // Monitor got a different name (e.g. after a driver update): match by resolution.
        return s.Zones.FirstOrDefault(z => z.Width == screen.Bounds.Width && z.Height == screen.Bounds.Height) ?? byName;
    }

    public static List<Rectangle> ComputeZones(Rectangle area, IReadOnlyList<double> ratios)
    {
        var result = new List<Rectangle>();
        var valid = ratios.Where(r => r > 0).ToList();
        if (valid.Count == 0) return result;
        double total = valid.Sum();
        double acc = 0;
        int x = area.Left;
        for (int i = 0; i < valid.Count; i++)
        {
            acc += valid[i];
            int right = i == valid.Count - 1 ? area.Right : area.Left + (int)Math.Round(area.Width * acc / total);
            result.Add(Rectangle.FromLTRB(x, area.Top, right, area.Bottom));
            x = right;
        }
        return result;
    }

    public List<Rectangle> ZonesFor(Screen screen)
    {
        var layout = LayoutFor(_settings(), screen);
        return layout == null ? new() : ComputeZones(screen.WorkingArea, layout.Ratios);
    }

    /// <summary>Sensible defaults: split ultrawide monitors 25/50/25, leave normal ones alone.</summary>
    public static void AddDefaultsIfEmpty(AppSettings s)
    {
        if (s.Zones.Count > 0) return;
        foreach (var screen in Screen.AllScreens)
        {
            double aspect = (double)screen.Bounds.Width / screen.Bounds.Height;
            if (aspect >= 2.1)
                s.Zones.Add(new ZoneLayout
                {
                    Monitor = screen.DeviceName,
                    Width = screen.Bounds.Width,
                    Height = screen.Bounds.Height,
                    Ratios = new() { 25, 50, 25 },
                });
        }
    }

    private static int ZoneIndexOf(Rectangle window, List<Rectangle> zones)
    {
        int best = -1; long bestArea = 0;
        for (int i = 0; i < zones.Count; i++)
        {
            var inter = Rectangle.Intersect(window, zones[i]);
            long area = (long)inter.Width * inter.Height;
            if (area > bestArea) { bestArea = area; best = i; }
        }
        return best;
    }

    private static bool IsSnappable(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindowVisible(hwnd)) return false;
        var cls = Native.GetClass(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        return (Native.Style(hwnd) & Native.WS_CHILD) == 0;
    }

    // ------------------------------------------------------------------ hotkeys

    private void OnHotkey(int id)
    {
        var hwnd = Native.GetForegroundWindow();
        if (!IsSnappable(hwnd)) return;
        var screen = Screen.FromHandle(hwnd);

        if (id >= 1 && id <= 9)
        {
            var zones = ZonesFor(screen);
            if (id <= zones.Count) Native.MoveWindowVisible(hwnd, zones[id - 1]);
            return;
        }

        // Left / right: move to the neighbouring zone, continuing onto the next monitor.
        int dir = id == 20 ? -1 : 1;
        var screens = Screen.AllScreens.OrderBy(sc => sc.Bounds.Left).ToList();
        var all = new List<Rectangle>();
        foreach (var sc in screens)
        {
            var z = ZonesFor(sc);
            all.AddRange(z.Count > 0 ? z : new List<Rectangle> { sc.WorkingArea });
        }
        int cur = ZoneIndexOf(Native.GetVisibleBounds(hwnd), all);
        int next = Math.Clamp(cur + dir, 0, all.Count - 1);
        if (cur < 0) next = dir > 0 ? 0 : all.Count - 1;
        Native.MoveWindowVisible(hwnd, all[next]);
    }

    // ------------------------------------------------------------------ shift + drag

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0) return;
        if (evt == Native.EVENT_SYSTEM_MOVESIZESTART)
        {
            _dragHwnd = hwnd;
            _hoverZone = -1;
            _dragTimer.Start();
        }
        else if (evt == Native.EVENT_SYSTEM_MOVESIZEEND)
        {
            _dragTimer.Stop();
            bool snap = _overlay.Visible && _hoverZone >= 0 && hwnd == _dragHwnd;
            var target = _hoverRect;
            _overlay.HideOverlay();
            if (snap)
            {
                // Let Windows finish its own move first, then snap.
                var t = new System.Windows.Forms.Timer { Interval = 30 };
                t.Tick += (_, _) => { t.Stop(); t.Dispose(); Native.MoveWindowVisible(hwnd, target); };
                t.Start();
            }
            _dragHwnd = IntPtr.Zero;
        }
    }

    private void DragTick()
    {
        bool shift = (Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0;
        Native.GetCursorPos(out var pt);
        var screen = Screen.FromPoint(new Point(pt.X, pt.Y));
        var zones = ZonesFor(screen);
        if (!shift || zones.Count < 2)
        {
            _overlay.HideOverlay();
            _hoverZone = -1;
            return;
        }
        _hoverZone = zones.FindIndex(z => z.Contains(pt.X, pt.Y));
        _hoverRect = _hoverZone >= 0 ? zones[_hoverZone] : Rectangle.Empty;
        _overlay.ShowOverlay(screen.WorkingArea, zones, _hoverZone);
    }

    public void Preview(Screen screen, List<Rectangle> zones)
    {
        _overlay.ShowOverlay(screen.WorkingArea, zones, -1, showSizes: true);
        var t = new System.Windows.Forms.Timer { Interval = 1500 };
        t.Tick += (_, _) => { t.Stop(); t.Dispose(); _overlay.HideOverlay(); };
        t.Start();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWinEvent(_hook);
        _hotkeys.UnregisterAll();
        _hotkeys.DestroyHandle();
        _overlay.Dispose();
        _dragTimer.Dispose();
    }

    // ------------------------------------------------------------------ helpers

    private sealed class HotkeyWindow : NativeWindow
    {
        private readonly Action<int> _onHotkey;
        private readonly List<int> _ids = new();

        public HotkeyWindow(Action<int> onHotkey)
        {
            _onHotkey = onHotkey;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // message-only window
        }

        public void Register(int id, uint mods, uint vk)
        {
            if (Native.RegisterHotKey(Handle, id, mods | Native.MOD_NOREPEAT, vk)) _ids.Add(id);
            else Store.Log($"Hotkey {id} is already used by another app.");
        }

        public void UnregisterAll()
        {
            foreach (var id in _ids) Native.UnregisterHotKey(Handle, id);
            _ids.Clear();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY) _onHotkey(m.WParam.ToInt32());
            base.WndProc(ref m);
        }
    }
}

/// <summary>Translucent, click-through overlay that shows the zones on a monitor.</summary>
internal sealed class ZoneOverlay : Form
{
    private Rectangle _area;
    private List<Rectangle> _zones = new();
    private int _hover = -1;
    private bool _showSizes;

    public ZoneOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(20, 20, 24);
        Opacity = 0.55;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE |
                                Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST);
            return cp;
        }
    }

    public void ShowOverlay(Rectangle area, List<Rectangle> zones, int hover, bool showSizes = false)
    {
        bool changed = area != _area || hover != _hover || showSizes != _showSizes || !zones.SequenceEqual(_zones);
        _area = area; _zones = zones; _hover = hover; _showSizes = showSizes;
        if (!Visible) Show();
        if (changed)
        {
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, area.Left, area.Top, area.Width, area.Height,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            Invalidate();
        }
    }

    public void HideOverlay()
    {
        if (Visible) Hide();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var border = new Pen(Color.White, 3);
        using var hoverBrush = new SolidBrush(Color.FromArgb(0, 120, 215));
        using var font = new Font("Segoe UI", 28, FontStyle.Bold, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        for (int i = 0; i < _zones.Count; i++)
        {
            var z = _zones[i];
            var r = new Rectangle(z.Left - _area.Left + 8, z.Top - _area.Top + 8, z.Width - 16, z.Height - 16);
            if (i == _hover) g.FillRectangle(hoverBrush, r);
            g.DrawRectangle(border, r);
            var text = (i + 1).ToString();
            if (_showSizes) text += $"\n{z.Width} px";
            g.DrawString(text, _showSizes ? small : font, Brushes.White, r, center);
        }
    }
}
