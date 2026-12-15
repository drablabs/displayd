using System.Globalization;

namespace Displayd;

/// <summary>Lets you choose how each monitor is split into zones.</summary>
internal sealed class ZoneEditorForm : Form
{
    private readonly AppSettings _work;
    private readonly ZoneManager _zones;
    private readonly Action<AppSettings> _onSave;
    private readonly Screen[] _screens = Screen.AllScreens.OrderBy(s => s.Bounds.Left).ToArray();

    private readonly ComboBox _monitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
    private readonly TextBox _ratios = new() { Width = 200 };
    private readonly Label _widths = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly CheckBox _enabled = new() { Text = "Zone hotkeys and Shift-drag snapping on", AutoSize = true };
    private readonly CheckBox _shiftDrag = new() { Text = "Snap by holding Shift while dragging a window", AutoSize = true };
    private bool _loading;

    public ZoneEditorForm(AppSettings current, ZoneManager zones, Action<AppSettings> onSave)
    {
        // Edit a copy; nothing changes until Save.
        _work = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(current))!;
        _zones = zones;
        _onSave = onSave;

        Text = "Displayd — Screen zones";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        Font = new Font("Segoe UI", 9.5f);

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        Controls.Add(root);

        root.Controls.Add(new Label { Text = "Monitor", AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
        foreach (var s in _screens)
            _monitor.Items.Add($"{s.DeviceName.Replace(@"\\.\", "")} — {s.Bounds.Width} × {s.Bounds.Height}" + (s.Primary ? "  (main)" : ""));
        root.Controls.Add(_monitor);

        root.Controls.Add(Spacer());
        root.Controls.Add(new Label
        {
            Text = "Zone widths, left to right (e.g. 25, 50, 25). Leave empty for no zones.",
            AutoSize = true, Font = new Font(Font, FontStyle.Bold),
        });
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        row.Controls.Add(_ratios);
        var preview = new Button { Text = "Preview", AutoSize = true };
        preview.Click += (_, _) => PreviewCurrent();
        row.Controls.Add(preview);
        root.Controls.Add(row);
        root.Controls.Add(_widths);

        var presets = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(520, 0), Margin = new Padding(0, 6, 0, 0) };
        presets.Controls.Add(Preset("Thirds", () => "1, 1, 1"));
        presets.Controls.Add(Preset("25 / 50 / 25", () => "25, 50, 25"));
        presets.Controls.Add(Preset("Middle 1920 px", () => MiddleOf(1920)));
        presets.Controls.Add(Preset("Middle 2560 px", () => MiddleOf(2560)));
        presets.Controls.Add(Preset("Halves", () => "1, 1"));
        presets.Controls.Add(Preset("No zones", () => ""));
        root.Controls.Add(presets);

        root.Controls.Add(Spacer());
        _enabled.Checked = _work.ZonesEnabled;
        _shiftDrag.Checked = _work.ShiftDragSnapping;
        root.Controls.Add(_enabled);
        root.Controls.Add(_shiftDrag);

        root.Controls.Add(Spacer());
        root.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = SystemColors.GrayText,
            Text = "Ctrl + Alt + 1, 2, 3…   snap the active window into zone 1, 2, 3…\n" +
                   "Ctrl + Alt + ← / →   move it one zone left or right (and on to the next monitor)\n" +
                   "Shift while dragging   show the zones; let go over one to snap into it",
        });

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, 12, 0, 0) };
        var save = new Button { Text = "Save", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true };
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => Close();
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        root.Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;

        _monitor.SelectedIndexChanged += (_, _) => LoadMonitor();
        _ratios.TextChanged += (_, _) => { if (!_loading) { StoreMonitor(); UpdateWidths(); } };

        // Start on the widest monitor, which is the one most likely to want zones.
        var widest = Array.IndexOf(_screens, _screens.OrderByDescending(s => (double)s.Bounds.Width / s.Bounds.Height).First());
        _monitor.SelectedIndex = Math.Max(0, widest);
    }

    private static Control Spacer() => new Panel { Height = 8, Width = 1, Margin = Padding.Empty };

    private Button Preset(string text, Func<string> value)
    {
        var b = new Button { Text = text, AutoSize = true };
        b.Click += (_, _) => { _ratios.Text = value(); PreviewCurrent(); };
        return b;
    }

    private Screen Current => _screens[Math.Max(0, _monitor.SelectedIndex)];

    private string MiddleOf(int px)
    {
        int w = Current.WorkingArea.Width;
        if (px >= w) return "1";
        int side = (w - px) / 2;
        return $"{side}, {px}, {w - px - side}";
    }

    private static List<double> Parse(string text) => text
        .Split(new[] { ',', '/', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0)
        .Where(v => v > 0)
        .ToList();

    private void LoadMonitor()
    {
        _loading = true;
        var layout = ZoneManager.LayoutFor(_work, Current);
        _ratios.Text = layout == null ? "" : string.Join(", ", layout.Ratios.Select(r => r.ToString(CultureInfo.InvariantCulture)));
        _loading = false;
        UpdateWidths();
    }

    private void StoreMonitor()
    {
        var s = Current;
        _work.Zones.RemoveAll(z => z.Monitor == s.DeviceName);
        var ratios = Parse(_ratios.Text);
        if (ratios.Count > 0)
            _work.Zones.Add(new ZoneLayout { Monitor = s.DeviceName, Width = s.Bounds.Width, Height = s.Bounds.Height, Ratios = ratios });
    }

    private void UpdateWidths()
    {
        var zones = ZoneManager.ComputeZones(Current.WorkingArea, Parse(_ratios.Text));
        _widths.Text = zones.Count == 0 ? "No zones on this monitor." : "Zone widths: " + string.Join("  |  ", zones.Select(z => $"{z.Width} px"));
    }

    private void PreviewCurrent()
    {
        var zones = ZoneManager.ComputeZones(Current.WorkingArea, Parse(_ratios.Text));
        if (zones.Count > 0) _zones.Preview(Current, zones);
    }

    private void Save()
    {
        StoreMonitor();
        _work.ZonesEnabled = _enabled.Checked;
        _work.ShiftDragSnapping = _shiftDrag.Checked;
        _onSave(_work);
        Close();
    }
}
