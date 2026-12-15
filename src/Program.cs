using System.Diagnostics;
using Microsoft.Win32;

namespace Displayd;

internal static class Program
{
    private const string MutexName = "Local\\Displayd-SingleInstance";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static Mutex? _mutex;

    private static readonly string LocalAppData =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>
    /// Where Displayd installs itself. If the first folder is unusable (e.g. antivirus left a locked file
    /// there), the second is used instead.
    /// </summary>
    private static readonly string[] InstallDirs =
    {
        Path.Combine(LocalAppData, "Programs", "Displayd"),
        Path.Combine(LocalAppData, "Displayd", "App"),
    };

    private static string? _installDir;

    public static string InstallDir => _installDir ??=
        InstallDirs.FirstOrDefault(d => IsUnder(Environment.ProcessPath!, d))
        ?? InstallDirs.FirstOrDefault(d => File.Exists(Path.Combine(d, "Displayd.exe")))
        ?? InstallDirs[0];

    public static string InstalledExe => Path.Combine(InstallDir, "Displayd.exe");

    private static bool IsUnder(string file, string dir) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(file))?.TrimEnd('\\'),
            Path.GetFullPath(dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool portable = args.Contains("--portable");
        _mutex = new Mutex(true, MutexName, out bool firstInstance);
        if (!firstInstance)
        {
            if (!args.Contains("--startup"))
                MessageBox.Show("Displayd is already running — look for its icon in the system tray (near the clock).",
                    "Displayd", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!portable && !IsRunningFromInstallDir())
        {
            if (InstallSelf()) return;
        }

        Application.Run(new TrayApp(args));
        ReleaseSingleInstance();
    }

    public static void ReleaseSingleInstance()
    {
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        _mutex = null;
    }

    private static bool IsRunningFromInstallDir() =>
        InstallDirs.Any(d => IsUnder(Environment.ProcessPath!, d));

    /// <summary>Copies the exe into the install folder and starts it from there.</summary>
    private static bool InstallSelf()
    {
        var errors = new List<string>();
        foreach (var dir in InstallDirs)
        {
            string step = "create the folder";
            try
            {
                var target = Path.Combine(dir, "Displayd.exe");
                bool firstInstall = !InstallDirs.Any(d => File.Exists(Path.Combine(d, "Displayd.exe")));
                Directory.CreateDirectory(dir);
                if (File.Exists(target))
                {
                    step = "replace the existing copy";
                    try { File.SetAttributes(target, FileAttributes.Normal); } catch { }
                    try { File.Delete(target); }
                    catch
                    {
                        // It may be in use; move it aside instead (Windows allows renaming a running exe).
                        File.Move(target, Path.Combine(dir, $"Displayd.old-{DateTime.Now:yyyyMMddHHmmss}.exe"));
                    }
                }
                step = "copy Displayd.exe";
                File.Copy(Environment.ProcessPath!, target, overwrite: true);
                try { File.SetAttributes(target, FileAttributes.Normal); } catch { }

                _installDir = dir;
                if (firstInstall || StartsWithWindows) SetStartWithWindows(true);
                CreateStartMenuShortcut();

                ReleaseSingleInstance();
                Process.Start(new ProcessStartInfo(target, "--installed") { UseShellExecute = false });
                return true;
            }
            catch (Exception ex)
            {
                Store.Log($"Install to {dir} failed at '{step}': " + ex);
                errors.Add($"{dir}\n  failed to {step}: {ex.Message}");
            }
        }

        MessageBox.Show(
            "Couldn't install Displayd, so it will just run from here.\n\n" + string.Join("\n\n", errors) +
            "\n\nIf antivirus blocked an earlier attempt, restart the PC, delete those folders, and run Displayd.exe again.",
            "Displayd", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private static void CreateStartMenuShortcut()
    {
        try
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var lnk = Path.Combine(programs, "Displayd.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnk);
            shortcut.TargetPath = InstalledExe;
            shortcut.WorkingDirectory = InstallDir;
            shortcut.Description = "Displayd — window and desktop manager";
            shortcut.Save();
        }
        catch (Exception ex)
        {
            Store.Log("Start menu shortcut failed: " + ex.Message);
        }
    }

    public static void RemoveStartMenuShortcut()
    {
        try
        {
            var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Displayd.lnk");
            if (File.Exists(lnk)) File.Delete(lnk);
        }
        catch { }
    }

    public static bool StartsWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Displayd") is string;
        }
    }

    public static void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        var exe = File.Exists(InstalledExe) ? InstalledExe : Environment.ProcessPath!;
        if (enabled) key.SetValue("Displayd", $"\"{exe}\" --startup");
        else key.DeleteValue("Displayd", throwOnMissingValue: false);
    }
}
