using System.Diagnostics;

namespace Displayd;

internal sealed class TrayApp : ApplicationContext
{
    private AppSettings _settings;
    private readonly VirtualDesktops _vd = new();
    private readonly NotifyIcon _icon;
    private readonly List<BrowserLayout> _browsers;
    private readonly ZoneManager _zones;
    private readonly System.Windows.Forms.Timer _updateTimer = new();
    private readonly ToolStripMenuItem _updateItem;
    private Updater.Release? _pendingRelease;
    private bool _balloonIsUpdate;
    private ZoneEditorForm? _editor;

    public TrayApp(string[] args)
    {
        _settings = Store.LoadSettings();
        ZoneManager.AddDefaultsIfEmpty(_settings);
        Store.SaveSettings(_settings);
        Store.Log($"Displayd {Updater.CurrentVersionText} started on Windows {Environment.OSVersion.Version}.");

        _browsers = Browser.All.Select(b => new BrowserLayout(b, _vd, () => _settings, msg => Notify(msg))).ToList();
        _zones = new ZoneManager(() => _settings);

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"Displayd {Updater.CurrentVersionText}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Arrange browser windows now", null, (_, _) => Notify(ArrangeAll()));
        menu.Items.Add("Save browser layout now", null, (_, _) => Notify(SaveAll()));
        menu.Items.Add(Toggle("Remember browser layout automatically", () => _settings.AutoSaveChromeLayout,
            v => _settings.AutoSaveChromeLayout = v));
        menu.Items.Add(Toggle("Arrange the browser when it opens", () => _settings.AutoArrangeOnChromeStart,
            v => _settings.AutoArrangeOnChromeStart = v));
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Screen zones…", null, (_, _) => OpenZoneEditor());
        menu.Items.Add(Toggle("Zone hotkeys and Shift-drag snapping", () => _settings.ZonesEnabled,
            v => { _settings.ZonesEnabled = v; _zones.Apply(); }));
        menu.Items.Add(new ToolStripSeparator());

        var startup = new ToolStripMenuItem("Start with Windows") { Checked = Program.StartsWithWindows, CheckOnClick = true };
        startup.CheckedChanged += (_, _) => Program.SetStartWithWindows(startup.Checked);
        menu.Items.Add(startup);
        _updateItem = new ToolStripMenuItem("Check for updates", null, async (_, _) => await UpdateClicked());
        menu.Items.Add(_updateItem);
        menu.Items.Add("Diagnostics…", null, (_, _) => ShowDiagnostics());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Displayd", null, (_, _) => ExitThread());

        _icon = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application,
            Text = "Displayd",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => OpenZoneEditor();
        _icon.BalloonTipClicked += async (_, _) =>
        {
            if (_balloonIsUpdate && _pendingRelease != null) await InstallUpdate(_pendingRelease);
        };

        foreach (var b in _browsers) b.Start();
        _zones.Apply();

        if (args.Contains("--installed"))
            Notify("Displayd is installed and running here in the tray. It starts with Windows and remembers your Chrome and Firefox layouts.");
        if (args.Contains("--updated"))
        {
            Notify($"Displayd updated to {Updater.CurrentVersionText}.");
            var t = new System.Windows.Forms.Timer { Interval = 5000 };
            t.Tick += (_, _) => { t.Stop(); t.Dispose(); Updater.CleanUp(); };
            t.Start();
            t.Start();
        }
        else Updater.CleanUp();

        _updateTimer.Interval = 20_000; // first check shortly after start, then every 6 hours
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = 6 * 60 * 60 * 1000;
            if (_settings.CheckForUpdates) await CheckForUpdates(silent: true);
        };
        _updateTimer.Start();
    }

    private ToolStripMenuItem Toggle(string text, Func<bool> get, Action<bool> set)
    {
        var item = new ToolStripMenuItem(text) { Checked = get(), CheckOnClick = true };
        item.CheckedChanged += (_, _) => { set(item.Checked); Store.SaveSettings(_settings); };
        return item;
    }

    private void Notify(string message, bool isUpdate = false)
    {
        _balloonIsUpdate = isUpdate;
        _icon.ShowBalloonTip(5000, "Displayd", message, ToolTipIcon.None);
    }

    private void OpenZoneEditor()
    {
        if (_editor is { IsDisposed: false }) { _editor.Activate(); return; }
        _editor = new ZoneEditorForm(_settings, _zones, saved =>
        {
            _settings = saved;
            Store.SaveSettings(_settings);
            _zones.Apply();
        });
        _editor.Show();
    }

    // ------------------------------------------------------------------ updates

    private async Task UpdateClicked()
    {
        if (_pendingRelease != null) await InstallUpdate(_pendingRelease);
        else await CheckForUpdates(silent: false);
    }

    private async Task CheckForUpdates(bool silent)
    {
        if (string.IsNullOrWhiteSpace(Updater.Repo(_settings)))
        {
            if (!silent) Notify("This copy of Displayd wasn't built with an update source.");
            return;
        }
        try
        {
            var release = await Updater.CheckAsync(_settings);
            if (release == null)
            {
                if (!silent) Notify($"You're on the latest version ({Updater.CurrentVersionText}).");
                return;
            }
            _pendingRelease = release;
            _updateItem.Text = $"Install update {release.Version.ToString(3)}";
            Notify($"Displayd {release.Version.ToString(3)} is available. Click here to install it.", isUpdate: true);
        }
        catch (Exception ex)
        {
            Store.Log("Update check failed: " + ex.Message);
            if (!silent) Notify("Couldn't check for updates: " + ex.Message);
        }
    }

    private async Task InstallUpdate(Updater.Release release)
    {
        var notes = string.IsNullOrWhiteSpace(release.Notes) ? "" : "\n\nWhat's new:\n" + release.Notes.Trim();
        if (notes.Length > 1500) notes = notes[..1500] + "…";
        var answer = MessageBox.Show(
            $"Update Displayd from {Updater.CurrentVersionText} to {release.Version.ToString(3)}?{notes}",
            "Displayd update", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        try
        {
            _icon.Text = "Displayd — updating…";
            foreach (var b in _browsers) b.SaveNow();
            await Updater.InstallAsync(release);
            ExitThread();
        }
        catch (Exception ex)
        {
            Store.Log("Update failed: " + ex);
            _icon.Text = "Displayd";
            MessageBox.Show("The update didn't install:\n\n" + ex.Message, "Displayd",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ------------------------------------------------------------------ diagnostics

    private void ShowDiagnostics()
    {
        var lines = new List<string>
        {
            $"Displayd {Updater.CurrentVersionText}",
            $"Windows build: {Environment.OSVersion.Version}",
            _vd.Diagnose(),
            $"Current desktop: {_vd.GetCurrentDesktopNumber() + 1}",
            "",
            "Monitors:",
        };
        foreach (var s in Screen.AllScreens)
        {
            var z = ZoneManager.LayoutFor(_settings, s);
            lines.Add($"  {s.DeviceName}  {s.Bounds.Width}×{s.Bounds.Height} at ({s.Bounds.X},{s.Bounds.Y})" +
                      (s.Primary ? "  [main]" : "") +
                      (z != null && z.Ratios.Count > 0 ? $"  zones: {string.Join(" / ", z.Ratios)}" : ""));
        }
        foreach (var b in _browsers)
        {
            var name = b.Browser.Name;
            var live = b.Snapshot();
            var layout = Store.LoadLayout(b.Browser.LayoutFile);
            lines.Add("");
            lines.Add($"{name} windows open now: {live.Count}");
            foreach (var w in live) lines.Add($"  Desktop {w.Desktop + 1}, {w.Monitor}: {Short(w.Title)}");
            if (layout == null) lines.Add($"Saved {name} layout: none yet");
            else
            {
                lines.Add($"Saved {name} layout ({layout.SavedAt:ddd HH:mm}): {layout.Windows.Count} window(s)");
                foreach (var w in layout.Windows) lines.Add($"  Desktop {w.Desktop + 1}, {w.Monitor}: {Short(w.Title)}");
            }
        }
        lines.Add("");
        lines.Add($"Update source: {(string.IsNullOrEmpty(Updater.Repo(_settings)) ? "none" : Updater.Repo(_settings))}");
        lines.Add($"Data folder: {Store.Dir}");

        var text = string.Join(Environment.NewLine, lines);
        var answer = MessageBox.Show(text + "\n\nCopy this to the clipboard and open the data folder?",
            "Displayd diagnostics", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
        if (answer == DialogResult.Yes)
        {
            Clipboard.SetText(text);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Store.Dir}\"") { UseShellExecute = true });
        }
    }

    /// <summary>Arranges every supported browser that's open.</summary>
    private string ArrangeAll()
    {
        var open = _browsers.Where(b => b.FindWindows().Count > 0).ToList();
        if (open.Count == 0) return "Neither Chrome nor Firefox is open.";
        return string.Join(" ", open.Select(b => b.Arrange(automatic: false)));
    }

    /// <summary>Saves the layout of every supported browser that's open.</summary>
    private string SaveAll()
    {
        var saved = _browsers.Select(b => (b.Browser.Name, n: b.SaveNow())).Where(x => x.n > 0).ToList();
        if (saved.Count == 0) return "Neither Chrome nor Firefox is open, nothing to save.";
        return string.Join(" ", saved.Select(x => $"Saved the layout of {x.n} {x.Name} window(s)."));
    }

    private static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;

    protected override void ExitThreadCore()
    {
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var b in _browsers) b.Dispose();
        _zones.Dispose();
        _updateTimer.Dispose();
        base.ExitThreadCore();
    }
}
