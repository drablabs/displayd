using System.Diagnostics;
using Microsoft.Win32;

namespace Displayd;

internal static class Program
{
    private const string MutexName = "Local\\Displayd-SingleInstance";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static Mutex? _mutex;

    public static string InstallDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Displayd");

    public static string InstalledExe => Path.Combine(InstallDir, "Displayd.exe");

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
        string.Equals(Path.GetFullPath(Environment.ProcessPath!), Path.GetFullPath(InstalledExe),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies the exe to %LOCALAPPDATA%\Programs\Displayd and starts it from there.</summary>
    private static bool InstallSelf()
    {
        string step = "create the folder";
        try
        {
            bool firstInstall = !File.Exists(InstalledExe);
            Directory.CreateDirectory(InstallDir);
            if (File.Exists(InstalledExe))
            {
                // Clear read-only flags left behind by antivirus or a copy from elsewhere.
                foreach (var f in Directory.GetFiles(InstallDir, "*.exe"))
                    File.SetAttributes(f, FileAttributes.Normal);

                step = "replace the existing copy";
                try { File.Delete(InstalledExe); }
                catch
                {
                    // It may be in use; move it aside instead (Windows allows renaming a running exe).
                    var old = Path.Combine(InstallDir, $"Displayd.old-{DateTime.Now:yyyyMMddHHmmss}.exe");
                    File.Move(InstalledExe, old);
                }
            }
            step = "copy Displayd.exe";
            File.Copy(Environment.ProcessPath!, InstalledExe, overwrite: true);
            File.SetAttributes(InstalledExe, FileAttributes.Normal);

            if (firstInstall) SetStartWithWindows(true);
            CreateStartMenuShortcut();

            ReleaseSingleInstance();
            Process.Start(new ProcessStartInfo(InstalledExe, "--installed") { UseShellExecute = false });
            return true;
        }
        catch (Exception ex)
        {
            Store.Log($"Install failed at '{step}': " + ex);
            MessageBox.Show(
                $"Couldn't install Displayd (failed to {step}), so it will just run from here.\n\n" +
                $"{ex.Message}\n\nInstall folder: {InstallDir}\n\n" +
                "If antivirus blocked an earlier attempt, delete that folder and run Displayd.exe again.",
                "Displayd", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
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
