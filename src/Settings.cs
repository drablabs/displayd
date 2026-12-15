using System.Text.Json;
using System.Text.Json.Serialization;

namespace Displayd;

internal sealed class ZoneLayout
{
    /// <summary>Monitor device name, e.g. \\.\DISPLAY1.</summary>
    public string Monitor { get; set; } = "";
    /// <summary>Resolution when saved, shown in the editor and used to re-find the monitor if its name changes.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Relative widths of the zones, left to right, e.g. [25, 50, 25].</summary>
    public List<double> Ratios { get; set; } = new();
}

internal sealed class AppSettings
{
    // Names kept from 0.1.0 so saved settings carry over; they now apply to every supported browser.
    public bool AutoSaveChromeLayout { get; set; } = true;
    public bool AutoArrangeOnChromeStart { get; set; } = true;
    public bool ZonesEnabled { get; set; } = true;
    public bool ShiftDragSnapping { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>owner/repo for updates. Empty = use the one built into the app.</summary>
    public string UpdateRepoOverride { get; set; } = "";
    public List<ZoneLayout> Zones { get; set; } = new();
}

internal sealed class SavedWindow
{
    public string Title { get; set; } = "";
    public int Desktop { get; set; }
    public string Monitor { get; set; } = "";
    public int ShowCmd { get; set; }
    public int NormalLeft { get; set; }
    public int NormalTop { get; set; }
    public int NormalRight { get; set; }
    public int NormalBottom { get; set; }

    [JsonIgnore]
    public Native.RECT Normal
    {
        get => new(NormalLeft, NormalTop, NormalRight, NormalBottom);
        set { NormalLeft = value.Left; NormalTop = value.Top; NormalRight = value.Right; NormalBottom = value.Bottom; }
    }
}

internal sealed class SavedLayout
{
    public DateTime SavedAt { get; set; }
    public List<SavedWindow> Windows { get; set; } = new();
}

internal static class Store
{
    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Displayd");

    private static string SettingsPath => Path.Combine(Dir, "settings.json");
    public static string LogPath => Path.Combine(Dir, "displayd.log");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings LoadSettings() => Load<AppSettings>(SettingsPath) ?? new AppSettings();
    public static void SaveSettings(AppSettings s) => Save(SettingsPath, s);

    public static SavedLayout? LoadLayout(string file) => Load<SavedLayout>(Path.Combine(Dir, file));
    public static void SaveLayout(string file, SavedLayout l) => Save(Path.Combine(Dir, file), l);

    private static T? Load<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception ex)
        {
            Log($"Could not read {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private static void Save<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log($"Could not write {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static readonly object LogLock = new();

    public static void Log(string message)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 1_000_000)
                    File.Move(LogPath, LogPath + ".old", overwrite: true);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never crash the app */ }
    }
}
