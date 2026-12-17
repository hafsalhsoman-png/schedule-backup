// ScheduleBackupSetup.exe installs the app for the current Windows user (no administrator rights).
// The same file is copied to the program folder as uninstall.exe.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using System.Xml.Linq;
using Microsoft.Win32;

static class Setup
{
    static string name = "Schedule Backup";
    static bool quiet;
    const string UninstallKeys = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";

    [STAThread]
    static int Main(string[] args)
    {
        // Options: /uninstall, /quiet, /dir=<folder>, /name=<display name>
        string dir = null;
        bool uninstall = Path.GetFileName(Application.ExecutablePath).Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase);
        foreach (var a in args)
        {
            if (a == "/uninstall") uninstall = true;
            else if (a == "/quiet") quiet = true;
            else if (a.StartsWith("/dir=")) dir = a.Substring(5);
            else if (a.StartsWith("/name=")) name = a.Substring(6);
        }
        if (dir == null)
            dir = uninstall ? Path.GetDirectoryName(Application.ExecutablePath)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\ScheduleBackup");
        try
        {
            if (IsRunning(dir))
            {
                Say("Schedule Backup is open or a backup is running. Close it, or wait for the backup to finish, then try again.");
                return 1;
            }
            return uninstall ? Uninstall(dir) : Install(dir);
        }
        catch (Exception ex)
        {
            Say("Setup could not finish.\n\n" + ex.Message);
            return 1;
        }
    }

    static void Say(string text)
    {
        if (!quiet) MessageBox.Show(text, name + " Setup");
    }

    static bool Ask(string text)
    {
        return quiet || MessageBox.Show(text, name + " Setup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
    }

    static bool IsRunning(string dir)
    {
        string app = Path.Combine(dir, "ScheduleBackup.exe");
        return Process.GetProcessesByName("ScheduleBackup").Any(p =>
        {
            try { return p.MainModule.FileName.Equals(app, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        });
    }

    static string Link(Environment.SpecialFolder folder)
    {
        return Path.Combine(Environment.GetFolderPath(folder), name + ".lnk");
    }

    static void Shortcut(string path, string target)
    {
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        object link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
        link.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { target });
        link.GetType().InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { Path.GetDirectoryName(target) });
        link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
    }

    static int Install(string dir)
    {
        if (!Ask("Install " + name + " to\n\n" + dir + "?")) return 0;
        Directory.CreateDirectory(dir);
        string app = Path.Combine(dir, "ScheduleBackup.exe");
        using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream("ScheduleBackup.exe"))
        using (var to = File.Create(app))
            from.CopyTo(to);
        string remover = Path.Combine(dir, "uninstall.exe");
        File.Copy(Application.ExecutablePath, remover, true);

        Shortcut(Link(Environment.SpecialFolder.Programs), app);
        Shortcut(Link(Environment.SpecialFolder.DesktopDirectory), app);

        using (var key = Registry.CurrentUser.CreateSubKey(UninstallKeys + name))
        {
            key.SetValue("DisplayName", name);
            key.SetValue("DisplayVersion", "1.0");
            key.SetValue("DisplayIcon", app);
            key.SetValue("InstallLocation", dir);
            key.SetValue("UninstallString", "\"" + remover + "\" /name=\"" + name + "\"");
            key.SetValue("NoModify", 1);
            key.SetValue("NoRepair", 1);
        }
        if (!quiet && Ask("Installed. Open " + name + " now?"))
            Process.Start(new ProcessStartInfo(app) { WorkingDirectory = dir });
        return 0;
    }

    static int Uninstall(string dir)
    {
        if (!Ask("Remove " + name + ", its jobs and its schedules?\n\nYour backup files are kept.")) return 0;
        string jobs = Path.Combine(dir, @"data\jobs.xml");
        if (File.Exists(jobs))
            foreach (var id in XDocument.Load(jobs).Descendants("Job").Select(j => (string)j.Element("Id")))
            {
                var info = new ProcessStartInfo("schtasks.exe", "/Delete /F /TN ScheduleBackup_" + id) { UseShellExecute = false, CreateNoWindow = true };
                using (var p = Process.Start(info)) p.WaitForExit();
            }
        File.Delete(Link(Environment.SpecialFolder.Programs));
        File.Delete(Link(Environment.SpecialFolder.DesktopDirectory));
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKeys + name, false);
        if (Directory.Exists(Path.Combine(dir, "data"))) Directory.Delete(Path.Combine(dir, "data"), true);
        File.Delete(Path.Combine(dir, "ScheduleBackup.exe"));
        Say(name + " was removed.");

        // A running program can't delete itself, so let cmd remove it a moment later.
        string self = Path.Combine(dir, "uninstall.exe");
        if (File.Exists(self))
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del \"" + self + "\" & rmdir \"" + dir + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
        return 0;
    }
}
