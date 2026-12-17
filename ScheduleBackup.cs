using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;

namespace ScheduleBackup
{
    public enum ScheduleKind { Daily, EveryFewHours, Weekly }
    public enum CopyMode { NewAndChanged, Mirror, DatedFolder, MirrorKeepDeleted }

    public class Job
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string Name = "";
        public bool Network;
        public string Source = "";
        public string Destination = "";
        public ScheduleKind Schedule = ScheduleKind.Daily;
        public DateTime Time = DateTime.Today.AddHours(18);
        public int Hours = 2;
        public DayOfWeek Day = DayOfWeek.Friday;
        public CopyMode Mode = CopyMode.NewAndChanged;

        public string ScheduleText()
        {
            if (Schedule == ScheduleKind.Daily) return "Daily " + Time.ToString("h:mm tt");
            if (Schedule == ScheduleKind.Weekly) return Day + " " + Time.ToString("h:mm tt");
            return "Every " + Hours + " hour(s)";
        }
    }

    // Settings and logs are kept in a "data" folder next to the program.
    static class Store
    {
        public static readonly string Dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
        static string JobsFile { get { return Path.Combine(Dir, "jobs.xml"); } }
        public static string LogFile(Job j) { return Path.Combine(Dir, j.Id + ".log"); }
        public static string StatusFile(Job j) { return Path.Combine(Dir, j.Id + ".status"); }

        public static List<Job> Load()
        {
            if (!File.Exists(JobsFile)) return new List<Job>();
            using (var s = File.OpenRead(JobsFile))
                return (List<Job>)new XmlSerializer(typeof(List<Job>)).Deserialize(s);
        }

        public static void Save(List<Job> jobs)
        {
            Directory.CreateDirectory(Dir);
            string tmp = JobsFile + ".tmp";
            using (var s = File.Create(tmp)) new XmlSerializer(typeof(List<Job>)).Serialize(s, jobs);
            if (File.Exists(JobsFile)) File.Replace(tmp, JobsFile, null);
            else File.Move(tmp, JobsFile);
        }

        // RunFile is robocopy's log while a backup runs; TotalFile holds the number of files to copy.
        public static string RunFile(Job j) { return Path.Combine(Dir, j.Id + ".run"); }
        public static string TotalFile(Job j) { return Path.Combine(Dir, j.Id + ".total"); }

        class Counter { public long Position; public long Files; }
        static readonly Dictionary<string, Counter> counters = new Dictionary<string, Counter>();

        // Counts the files listed in the run log so far, reading only what was added since last time.
        static long FilesCopied(Job j)
        {
            Counter c;
            if (!counters.TryGetValue(j.Id, out c)) counters[j.Id] = c = new Counter();
            if (!File.Exists(RunFile(j))) { c.Position = 0; c.Files = 0; return 0; }
            using (var s = new FileStream(RunFile(j), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (s.Length < c.Position) { c.Position = 0; c.Files = 0; }
                var buffer = new byte[1024 * 1024];
                while (true)
                {
                    s.Position = c.Position;
                    int read = s.Read(buffer, 0, buffer.Length);
                    // Stop after the last complete line (UTF-16 newline), the rest is read next time.
                    int end = read - read % 2;
                    while (end >= 2 && !(buffer[end - 2] == 10 && buffer[end - 1] == 0)) end -= 2;
                    if (end < 2) break;
                    string text = Encoding.Unicode.GetString(buffer, 0, end);
                    c.Files += Regex.Matches(text, @"^[ \t]*(New File|Newer|Older|Changed|Modified)[ \t]", RegexOptions.Multiline).Count;
                    c.Position += end;
                }
            }
            return c.Files;
        }

        static string Progress(Job j)
        {
            long done = FilesCopied(j), total = 0;
            if (File.Exists(TotalFile(j))) long.TryParse(File.ReadAllText(TotalFile(j)).Trim(), out total);
            if (total > 0)
                return "Running " + Math.Min(99, done * 100 / total) + "%  (" + done.ToString("N0") + " of " + total.ToString("N0") + " files)";
            if (done > 0) return "Running, " + done.ToString("N0") + " files copied";
            return "Running, counting files...";
        }

        public static void SetStatus(Job j, string text)
        {
            Directory.CreateDirectory(Dir);
            // The window or tray icon may be reading the file at this moment, so try again.
            for (int attempt = 0; ; attempt++)
            {
                try { File.WriteAllText(StatusFile(j), text); return; }
                catch (IOException) { if (attempt >= 20) throw; Thread.Sleep(100); }
            }
        }

        public static string Status(Job j)
        {
            try
            {
                if (!File.Exists(StatusFile(j))) return "Not run yet";
                string s = File.ReadAllText(StatusFile(j));
                if (s.StartsWith("Running")) return Backup.IsRunning(j) ? Progress(j) : "Stopped before finishing";
                return s;
            }
            catch (IOException) { return "..."; }
        }
    }

    static class Backup
    {
        static string MutexName(Job j) { return "ScheduleBackup_" + j.Id; }

        public static bool IsRunning(Job j)
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(MutexName(j), out m)) return false;
            m.Close();
            return true;
        }

        static string Full(string p)
        {
            return Path.GetFullPath(p).TrimEnd('\\') + "\\";
        }

        // Returns null when the folders are safe to use.
        public static string CheckFolders(string source, string dest)
        {
            if (source.Trim().Length == 0 || dest.Trim().Length == 0) return "Choose a source and a destination folder.";
            if (!Path.IsPathRooted(source) || !Path.IsPathRooted(dest)) return "Use full folder paths, such as D:\\Work or \\\\PC2\\Backup.";
            if (source.Contains("\"") || dest.Contains("\"")) return "Folder paths can't contain quote marks.";
            string s = Full(source), d = Full(dest);
            if (s.StartsWith(d, StringComparison.OrdinalIgnoreCase) || d.StartsWith(s, StringComparison.OrdinalIgnoreCase))
                return "Source and destination can't be the same folder or inside each other.";
            return null;
        }

        static string Quote(string p)
        {
            // A backslash before the closing quote would escape it, so double it.
            return "\"" + (p.EndsWith("\\") ? p + "\\" : p) + "\"";
        }

        // Moves whatever is in the backup but no longer in the source to "<destination>_deleted\date".
        static string MoveDeleted(Job j, string dest, out int moved, out int failed)
        {
            moved = 0;
            failed = 0;
            string root = dest.TrimEnd('\\');
            if (Path.GetPathRoot(dest).TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase))
                return "Failed: destination must be a folder, not a whole drive or share";

            // List only: robocopy marks items that exist only in the destination as *EXTRA.
            string list = Path.Combine(Store.Dir, j.Id + ".extra");
            int code = Robocopy(Quote(j.Source) + " " + Quote(root) + " /MIR /L /FP /XJ /FFT /NP /NJH /NJS /R:1 /W:2"
                + " /XD \"System Volume Information\" \"$RECYCLE.BIN\" /UNILOG:" + Quote(list));
            if (code >= 8 || !File.Exists(list)) return "Failed: could not compare the folders, nothing was changed";
            string report = File.ReadAllText(list);
            File.Delete(list);

            string keep = root + "_deleted\\" + DateTime.Now.ToString("yyyy-MM-dd");
            var log = new StringBuilder();
            var movedFolders = new List<string>();
            foreach (Match m in Regex.Matches(report, @"^\s*\*EXTRA (?:File|Dir)\s+-?[\d.]+(?: [kmgt])?\t+([^\r\n]+)", RegexOptions.Multiline))
            {
                string path = m.Groups[1].Value.TrimEnd('\\', ' ');
                if (!path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                // Already gone if the folder around it was moved.
                if (movedFolders.Any(d => path.StartsWith(d, StringComparison.OrdinalIgnoreCase))) continue;
                string target = keep + path.Substring(root.Length);
                MakeFolders(Path_Parent(target));
                if (MoveFile(Long(path), Long(target)) || MoveFile(Long(path), Long(target + DateTime.Now.ToString(" (HHmmss)"))))
                {
                    moved++;
                    movedFolders.Add(path + "\\");
                    log.AppendLine("Moved to deleted folder: " + path);
                }
                else
                {
                    failed++;
                    log.AppendLine("Could not move: " + path);
                }
            }
            File.AppendAllText(Store.LogFile(j), log.ToString(), Encoding.Unicode);
            return null;
        }

        // The Windows calls below also work with paths longer than 260 characters, which .NET here does not.
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool MoveFile(string from, string to);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern bool CreateDirectory(string path, IntPtr security);

        static string Long(string path)
        {
            return path.StartsWith("\\\\") ? "\\\\?\\UNC\\" + path.Substring(2) : "\\\\?\\" + path;
        }

        static string Path_Parent(string path) { return path.Substring(0, path.LastIndexOf('\\')); }

        static void MakeFolders(string path)
        {
            for (int i = path.IndexOf('\\', 3); i > 0; i = path.IndexOf('\\', i + 1))
                CreateDirectory(Long(path.Substring(0, i)), IntPtr.Zero);
            CreateDirectory(Long(path), IntPtr.Zero);
        }

        static int Robocopy(string args)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "robocopy.exe"), args);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            using (var p = Process.Start(info))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static void Run(Job j)
        {
            bool first;
            using (var m = new Mutex(true, MutexName(j), out first))
            {
                if (!first) return; // this job is already running
                Store.SetStatus(j, "Running...");
                string result;
                try { result = Copy(j); }
                catch (Exception ex) { result = "Failed: " + ex.Message; }
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "  " + result;
                File.AppendAllText(Store.LogFile(j), line + Environment.NewLine, Encoding.Unicode);
                Store.SetStatus(j, result + "  (" + DateTime.Now.ToString("dd MMM h:mm tt") + ")");
            }
        }

        static string Copy(Job j)
        {
            string problem = CheckFolders(j.Source, j.Destination);
            if (problem != null) return "Failed: " + problem;
            if (!Directory.Exists(j.Source)) return "Failed: source folder not found";

            string dest = j.Destination;
            if (j.Mode == CopyMode.DatedFolder) dest = Path.Combine(dest, DateTime.Now.ToString("yyyy-MM-dd_HHmm"));
            try { Directory.CreateDirectory(dest); }
            catch (Exception) { return "Failed: destination not reachable"; }

            // An empty source would make mirror mode delete the whole backup.
            if ((j.Mode == CopyMode.Mirror || j.Mode == CopyMode.MirrorKeepDeleted) && !Directory.EnumerateFileSystemEntries(j.Source).Any()
                && Directory.EnumerateFileSystemEntries(dest).Any())
                return "Failed: source is empty, so the mirror was not run";

            string runLog = Store.RunFile(j);
            string args = Quote(j.Source) + " " + Quote(dest)
                + (j.Mode == CopyMode.Mirror ? " /MIR" : " /E")
                + " /R:1 /W:2 /XJ /FFT /NP /NDL /XD \"System Volume Information\" \"$RECYCLE.BIN\"";

            // First a list-only pass, to know how many files there are to copy.
            File.Delete(runLog);
            File.Delete(Store.TotalFile(j));
            string scanLog = Path.Combine(Store.Dir, j.Id + ".scan");
            Robocopy(args + " /L /NFL /NJH /UNILOG:" + Quote(scanLog));
            if (File.Exists(scanLog))
            {
                var scan = Regex.Match(File.ReadAllText(scanLog), @"Files\s*:\s+(\d+)\s+(\d+)");
                if (scan.Success) File.WriteAllText(Store.TotalFile(j), scan.Groups[2].Value);
                File.Delete(scanLog);
            }

            int moved = 0, notMoved = 0;
            if (j.Mode == CopyMode.MirrorKeepDeleted)
            {
                string error = MoveDeleted(j, dest, out moved, out notMoved);
                if (error != null) return error;
            }

            int code = Robocopy(args + " /UNILOG:" + Quote(runLog));

            string report = File.Exists(runLog) ? File.ReadAllText(runLog) : "";
            var log = new FileInfo(Store.LogFile(j));
            if (log.Exists && log.Length > 5 * 1024 * 1024) log.Delete();
            File.AppendAllText(Store.LogFile(j), report, Encoding.Unicode);
            File.Delete(runLog);
            File.Delete(Store.TotalFile(j));

            // Summary line: Files : total copied skipped mismatch failed extras
            var sum = Regex.Match(report, @"Files\s*:\s+(\d+)\s+(\d+)\s+(\d+)\s+(\d+)\s+(\d+)");
            string copied = sum.Success ? sum.Groups[2].Value + " file(s) copied" : "done";
            if (code >= 16) return "Failed: copy could not run, see log";
            if (code >= 8) return "Warning: " + (sum.Success ? sum.Groups[5].Value : "some") + " file(s) skipped, " + copied;
            if (moved > 0) copied += ", " + moved + " deleted item(s) moved";
            if (notMoved > 0) return "Warning: " + notMoved + " deleted item(s) could not be moved, " + copied;
            return "OK, " + copied;
        }
    }

    // Each job gets its own task in Windows Task Scheduler.
    static class Scheduler
    {
        static string TaskName(Job j) { return "ScheduleBackup_" + j.Id; }

        static string Schtasks(string args, out int code)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardError = true;
            using (var p = Process.Start(info))
            {
                string err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                code = p.ExitCode;
                return err.Trim();
            }
        }

        public static void Register(Job j)
        {
            string start = DateTime.Today.Add(j.Time.TimeOfDay).ToString("yyyy-MM-dd'T'HH:mm:00");
            string repeat = "", by = "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>";
            if (j.Schedule == ScheduleKind.Weekly)
                by = "<ScheduleByWeek><DaysOfWeek><" + j.Day + "/></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>";
            if (j.Schedule == ScheduleKind.EveryFewHours)
            {
                start = DateTime.Today.ToString("yyyy-MM-dd'T'00:00:00");
                repeat = "<Repetition><Interval>PT" + j.Hours + "H</Interval><Duration>P1D</Duration></Repetition>";
            }
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<Triggers><CalendarTrigger>" + repeat + "<StartBoundary>" + start + "</StartBoundary>" + by + "</CalendarTrigger></Triggers>" +
                "<Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(WindowsIdentity.GetCurrent().Name) + "</UserId>" +
                "<LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(Application.ExecutablePath) + "</Command>" +
                "<Arguments>--run " + j.Id + "</Arguments></Exec></Actions></Task>";

            Directory.CreateDirectory(Store.Dir);
            string file = Path.Combine(Store.Dir, j.Id + ".task.xml");
            File.WriteAllText(file, xml, Encoding.Unicode);
            int code;
            string err = Schtasks("/Create /F /TN " + TaskName(j) + " /XML \"" + file + "\"", out code);
            File.Delete(file);
            if (code != 0) throw new Exception(err);
        }

        public static void Remove(Job j)
        {
            int code;
            Schtasks("/Delete /F /TN " + TaskName(j), out code);
        }
    }

    class JobForm : Form
    {
        readonly Job job;
        TextBox name = new TextBox(), source = new TextBox(), dest = new TextBox();
        RadioButton local = new RadioButton(), network = new RadioButton();
        ComboBox schedule = new ComboBox(), day = new ComboBox(), mode = new ComboBox();
        DateTimePicker time = new DateTimePicker();
        NumericUpDown hours = new NumericUpDown();
        Button test = new Button();

        public JobForm(Job j, bool isNew)
        {
            job = j;
            Text = isNew ? "New backup job" : "Edit backup job";
            Font = new Font("Segoe UI", 9F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(560, 300);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            Label("Job name", 18);
            name.SetBounds(120, 15, 340, 23);
            Label("Backup type", 53);
            local.Text = "Folder to folder";
            local.SetBounds(120, 50, 130, 23);
            network.Text = "PC to PC (network)";
            network.SetBounds(260, 50, 180, 23);
            Label("Source folder", 88);
            source.SetBounds(120, 85, 340, 23);
            var browseSource = Btn("Browse", 470, 84, delegate { Browse(source); });
            Label("Destination", 123);
            dest.SetBounds(120, 120, 340, 23);
            var browseDest = Btn("Browse", 470, 119, delegate { Browse(dest); });
            test = Btn("Test destination", 120, 148, delegate { TestDestination(); });
            test.Width = 120;

            Label("Schedule", 188);
            Combo(schedule, 120, 185, 140, "Daily", "Every few hours", "Weekly");
            Combo(day, 270, 185, 110, Enum.GetNames(typeof(DayOfWeek)));
            time.Format = DateTimePickerFormat.Custom;
            time.CustomFormat = "h:mm tt";
            time.ShowUpDown = true;
            time.SetBounds(390, 185, 90, 23);
            hours.Minimum = 1;
            hours.Maximum = 23;
            hours.SetBounds(270, 185, 60, 23);
            schedule.SelectedIndexChanged += delegate
            {
                var k = (ScheduleKind)schedule.SelectedIndex;
                day.Visible = k == ScheduleKind.Weekly;
                time.Visible = k != ScheduleKind.EveryFewHours;
                hours.Visible = k == ScheduleKind.EveryFewHours;
            };

            Label("Copy mode", 223);
            Combo(mode, 120, 220, 340, "New and changed files only (never delete)",
                "Exact mirror (deletes extra files)", "New dated folder each run", "Mirror, keep deleted files separately");

            var save = Btn("Save job", 375, 260, delegate { SaveJob(); });
            var cancel = Btn("Cancel", 470, 260, null);
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = save;
            CancelButton = cancel;

            Controls.AddRange(new Control[] { name, local, network, source, browseSource, dest, browseDest, test,
                schedule, day, time, hours, mode, save, cancel });

            name.Text = j.Name;
            local.Checked = !j.Network;
            network.Checked = j.Network;
            source.Text = j.Source;
            dest.Text = j.Destination;
            day.SelectedIndex = (int)j.Day;
            time.Value = DateTime.Today.Add(j.Time.TimeOfDay);
            hours.Value = j.Hours;
            mode.SelectedIndex = (int)j.Mode;
            schedule.SelectedIndex = (int)j.Schedule;
        }

        void Label(string text, int y)
        {
            var l = new Label();
            l.Text = text;
            l.SetBounds(15, y, 100, 20);
            Controls.Add(l);
        }

        static Button Btn(string text, int x, int y, EventHandler click)
        {
            var b = new Button();
            b.Text = text;
            b.SetBounds(x, y, 75, 26);
            if (click != null) b.Click += click;
            return b;
        }

        static void Combo(ComboBox c, int x, int y, int width, params string[] items)
        {
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Items.AddRange(items);
            c.SetBounds(x, y, width, 23);
        }

        void Browse(TextBox box)
        {
            using (var d = new FolderBrowserDialog())
            {
                if (Directory.Exists(box.Text)) d.SelectedPath = box.Text;
                if (d.ShowDialog(this) == DialogResult.OK) box.Text = d.SelectedPath;
            }
        }

        void TestDestination()
        {
            string path = dest.Text.Trim();
            if (!Path.IsPathRooted(path)) { Warn("Enter a full folder path first."); return; }
            test.Enabled = false;
            test.Text = "Testing...";
            // An offline PC can take a long time to answer, so test in the background.
            ThreadPool.QueueUserWorkItem(delegate
            {
                string message;
                try
                {
                    if (!Directory.Exists(path))
                        message = Directory.Exists(Path.GetPathRoot(path))
                            ? "The drive or share is reachable. The folder will be created on the first backup."
                            : "Can't reach it. Check that the PC or drive is on and the folder is shared.";
                    else
                    {
                        string probe = Path.Combine(path, "test-" + Guid.NewGuid().ToString("N") + ".tmp");
                        File.WriteAllText(probe, "test");
                        File.Delete(probe);
                        message = "Connected. Files can be written here.";
                    }
                }
                catch (Exception ex) { message = "Can't write there: " + ex.Message; }
                if (IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate
                {
                    test.Enabled = true;
                    test.Text = "Test destination";
                    MessageBox.Show(this, message, "Test destination");
                });
            });
        }

        void Warn(string text)
        {
            MessageBox.Show(this, text, "Schedule Backup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        void SaveJob()
        {
            if (name.Text.Trim().Length == 0) { Warn("Enter a job name."); return; }
            string problem;
            try { problem = Backup.CheckFolders(source.Text.Trim(), dest.Text.Trim()); }
            catch (Exception ex) { problem = ex.Message; }
            if (problem != null) { Warn(problem); return; }
            if (mode.SelectedIndex == (int)CopyMode.MirrorKeepDeleted)
            {
                string folder = dest.Text.Trim().TrimEnd('\\');
                if (Path.GetPathRoot(dest.Text.Trim()).TrimEnd('\\').Equals(folder, StringComparison.OrdinalIgnoreCase))
                { Warn("For this mode, choose a folder as destination, not a whole drive or share."); return; }
                if (MessageBox.Show(this, "Files in\n\n" + folder + "\n\nthat are not in the source folder will be moved to\n\n" +
                        folder + "_deleted\n\nSave this job?", "Mirror mode", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
            }
            if (mode.SelectedIndex == (int)CopyMode.Mirror &&
                MessageBox.Show(this, "Exact mirror DELETES every file in\n\n" + dest.Text.Trim() +
                    "\n\nthat is not in the source folder. Save this job?", "Mirror mode",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            job.Name = name.Text.Trim();
            job.Network = network.Checked;
            job.Source = source.Text.Trim();
            job.Destination = dest.Text.Trim();
            job.Schedule = (ScheduleKind)schedule.SelectedIndex;
            job.Day = (DayOfWeek)day.SelectedIndex;
            job.Time = time.Value;
            job.Hours = (int)hours.Value;
            job.Mode = (CopyMode)mode.SelectedIndex;
            DialogResult = DialogResult.OK;
        }
    }

    class MainForm : Form
    {
        List<Job> jobs = Store.Load();
        ListView list = new ListView();
        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        public MainForm()
        {
            Text = "Schedule Backup";
            Font = new Font("Segoe UI", 9F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(820, 360);
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;

            var bar = new FlowLayoutPanel();
            bar.Dock = DockStyle.Top;
            bar.Height = 40;
            bar.Padding = new Padding(4);
            AddButton(bar, "New job", NewJob);
            AddButton(bar, "Run now", RunNow);
            AddButton(bar, "Edit", EditJob);
            AddButton(bar, "Delete", DeleteJob);
            AddButton(bar, "Log", ShowLog);

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = false;
            list.HideSelection = false;
            list.ShowItemToolTips = true;
            list.Columns.Add("Job", 130);
            list.Columns.Add("From -> to", 260);
            list.Columns.Add("Schedule", 120);
            list.Columns.Add("Last result", 300);
            list.DoubleClick += delegate { EditJob(); };

            Controls.Add(list);
            Controls.Add(bar);

            timer.Interval = 2000;
            timer.Tick += delegate { RefreshStatus(); };
            timer.Start();
            Fill();
            // Re-create the tasks so they still work if the program folder was moved.
            Shown += delegate { foreach (var j in jobs) Schedule(j); };
        }

        void AddButton(Control bar, string text, Action action)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(85, 28);
            b.Click += delegate { action(); };
            bar.Controls.Add(b);
        }

        void Fill()
        {
            list.Items.Clear();
            foreach (var j in jobs)
            {
                var item = new ListViewItem(new[] { j.Name, j.Source + " -> " + j.Destination, j.ScheduleText(), "" });
                item.Tag = j;
                item.ToolTipText = item.SubItems[1].Text;
                list.Items.Add(item);
            }
            RefreshStatus();
        }

        void RefreshStatus()
        {
            foreach (ListViewItem item in list.Items)
            {
                string s = Store.Status((Job)item.Tag);
                if (item.SubItems[3].Text != s) item.SubItems[3].Text = s;
            }
        }

        Job Selected()
        {
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "Select a job first.", Text);
                return null;
            }
            return (Job)list.SelectedItems[0].Tag;
        }

        void Schedule(Job j)
        {
            try { Scheduler.Register(j); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Couldn't schedule \"" + j.Name + "\". Run now still works.\n\n" + ex.Message,
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void NewJob()
        {
            var j = new Job();
            using (var f = new JobForm(j, true))
                if (f.ShowDialog(this) != DialogResult.OK) return;
            jobs.Add(j);
            Store.Save(jobs);
            Schedule(j);
            Fill();
        }

        void EditJob()
        {
            var j = Selected();
            if (j == null) return;
            using (var f = new JobForm(j, false))
                if (f.ShowDialog(this) != DialogResult.OK) return;
            Store.Save(jobs);
            Schedule(j);
            Fill();
        }

        void DeleteJob()
        {
            var j = Selected();
            if (j == null) return;
            if (Backup.IsRunning(j)) { MessageBox.Show(this, "This job is running. Delete it after it finishes.", Text); return; }
            if (MessageBox.Show(this, "Delete the job \"" + j.Name + "\"?\n\nBackup files already copied are kept.", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Scheduler.Remove(j);
            jobs.Remove(j);
            Store.Save(jobs);
            File.Delete(Store.StatusFile(j));
            File.Delete(Store.LogFile(j));
            Fill();
        }

        void RunNow()
        {
            var j = Selected();
            if (j == null) return;
            Process.Start(Application.ExecutablePath, "--run " + j.Id);
        }

        void ShowLog()
        {
            var j = Selected();
            if (j == null) return;
            if (!File.Exists(Store.LogFile(j))) MessageBox.Show(this, "No log yet. Run the job first.", Text);
            else Process.Start("notepad.exe", "\"" + Store.LogFile(j) + "\"");
        }
    }

    // Icon near the clock while a backup runs. It shows the percentage, even when the app is closed.
    class Tray : ApplicationContext
    {
        readonly Job job;
        readonly NotifyIcon icon = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Func<bool> working;
        string shown = null;
        int ticksAfterEnd = 0;

        public Tray(Job j, Func<bool> stillWorking)
        {
            job = j;
            working = stillWorking;
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Schedule Backup", null, delegate { Program.OpenWindow(); });
            menu.Items.Add("Hide this icon", null, delegate { icon.Visible = false; });
            icon.ContextMenuStrip = menu;
            icon.DoubleClick += delegate { Program.OpenWindow(); };
            Update("");
            icon.Visible = true;
            timer.Interval = 2000;
            timer.Tick += delegate { Tick(); };
            timer.Start();
        }

        void Tick()
        {
            if (working())
            {
                Update(Store.Status(job));
                return;
            }
            if (ticksAfterEnd == 0)
            {
                string result = Store.Status(job);
                Update(result);
                if (icon.Visible)
                    icon.ShowBalloonTip(8000, job.Name, result, result.StartsWith("OK") ? ToolTipIcon.Info : ToolTipIcon.Warning);
            }
            if (++ticksAfterEnd < 6) return; // leave the result on screen for a few seconds
            timer.Stop();
            icon.Visible = false;
            icon.Dispose();
            ExitThread();
        }

        void Update(string status)
        {
            var match = Regex.Match(status, @"(\d+)%");
            int percent = match.Success ? int.Parse(match.Groups[1].Value) : 0;
            Color color = Color.FromArgb(34, 197, 94); // green
            if (status.StartsWith("OK")) percent = 100;
            else if (status.Length > 0 && !status.StartsWith("Running"))
            {
                percent = 100;
                color = Color.FromArgb(239, 68, 68); // red: warning or failed
            }
            string tip = job.Name + ": " + status;
            icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            string key = percent + " " + color.Name;
            if (key == shown) return;
            shown = key;
            var old = icon.Icon;
            using (var picture = Picture(percent, color, 32)) icon.Icon = Icon.FromHandle(picture.GetHicon());
            if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
        }

        // Progress ring on a dark circle.
        public static Bitmap Picture(int percent, Color color, int size)
        {
            var bitmap = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bitmap))
            using (var back = new SolidBrush(Color.FromArgb(31, 41, 55)))
            using (var track = new Pen(Color.FromArgb(107, 114, 128), size * 0.18F))
            using (var arc = new Pen(color, size * 0.18F))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.FillEllipse(back, 0, 0, size - 1, size - 1);
                var ring = new RectangleF(size * 0.14F, size * 0.14F, size * 0.72F - 1, size * 0.72F - 1);
                g.DrawEllipse(track, ring);
                if (percent > 0) g.DrawArc(arc, ring, -90, percent * 3.6F);
            }
            return bitmap;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);
    }

    static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr window);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr window, int command);

        // Brings the open window to the front, or opens one.
        public static void OpenWindow()
        {
            foreach (var p in Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName))
                if (p.MainWindowTitle == "Schedule Backup")
                {
                    ShowWindow(p.MainWindowHandle, 9); // restore if minimised
                    SetForegroundWindow(p.MainWindowHandle);
                    return;
                }
            Process.Start(Application.ExecutablePath);
        }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // --run copies one job with only a tray icon. --watch only shows the icon for a running job.
            if (args.Length == 2 && (args[0] == "--run" || args[0] == "--watch"))
            {
                var job = Store.Load().FirstOrDefault(j => j.Id == args[1]);
                if (job == null) return;
                if (args[0] == "--watch")
                {
                    if (Backup.IsRunning(job)) Application.Run(new Tray(job, () => Backup.IsRunning(job)));
                    return;
                }
                if (Backup.IsRunning(job)) return;
                var copy = new Thread(() => Backup.Run(job));
                copy.Start();
                Application.Run(new Tray(job, () => copy.IsAlive));
                return;
            }
            Application.Run(new MainForm());
        }
    }
}
