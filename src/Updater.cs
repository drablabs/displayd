using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace Displayd;

/// <summary>
/// Self-update from GitHub Releases. Each release has a Displayd.exe asset and a tag like v0.2.0.
/// The running exe is renamed to Displayd.old.exe (Windows allows renaming a running exe),
/// the new one is put in its place, started, and this one exits.
/// </summary>
internal static class Updater
{
    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    public static string CurrentVersionText => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    public static string BuiltInRepo =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "UpdateRepo")?.Value ?? "";

    public static string Repo(AppSettings s) =>
        string.IsNullOrWhiteSpace(s.UpdateRepoOverride) ? BuiltInRepo : s.UpdateRepoOverride.Trim();

    public sealed record Release(Version Version, string Tag, string Notes, string DownloadUrl);

    private static HttpClient NewClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Displayd", CurrentVersionText));
        return http;
    }

    public static async Task<Release?> CheckAsync(AppSettings s)
    {
        var repo = Repo(s);
        if (string.IsNullOrWhiteSpace(repo)) return null;

        using var http = NewClient();
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v)) return null;

        string? url = null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (string.Equals(asset.GetProperty("name").GetString(), "Displayd.exe", StringComparison.OrdinalIgnoreCase))
                url = asset.GetProperty("browser_download_url").GetString();
        }
        if (url == null) return null;

        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        var current = new Version(CurrentVersion.Major, CurrentVersion.Minor, Math.Max(0, CurrentVersion.Build));
        var latest = new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        return latest > current ? new Release(latest, tag, notes, url) : null;
    }

    /// <summary>Downloads and installs the release and starts the new version. The caller should then exit.</summary>
    public static async Task InstallAsync(Release release)
    {
        var exe = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(exe)!;
        var newPath = Path.Combine(dir, "Displayd.new.exe");
        var oldPath = Path.Combine(dir, "Displayd.old.exe");

        using (var http = NewClient())
        using (var stream = await http.GetStreamAsync(release.DownloadUrl))
        using (var file = File.Create(newPath))
            await stream.CopyToAsync(file);

        if (new FileInfo(newPath).Length < 1_000_000)
            throw new InvalidOperationException("The downloaded file looks incomplete.");

        if (File.Exists(oldPath)) File.Delete(oldPath);
        File.Move(exe, oldPath);
        try
        {
            File.Move(newPath, exe);
        }
        catch
        {
            File.Move(oldPath, exe); // put things back
            throw;
        }

        Program.ReleaseSingleInstance();
        Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false });
    }

    /// <summary>Removes leftovers from the previous update.</summary>
    public static void CleanUp()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath!)!;
            foreach (var p in Directory.GetFiles(dir, "Displayd.old*.exe").Append(Path.Combine(dir, "Displayd.new.exe")))
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { /* still in use; next time */ }
            }
        }
        catch { /* the old exe may still be closing; we'll try again next start */ }
    }
}
