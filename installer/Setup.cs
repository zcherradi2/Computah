// Computah's installer and uninstaller: one small program for .NET Framework 4.x, which every Windows 10 and 11 has,
// compiled by beta.ps1 with Windows' own C# compiler (C# 5: no string interpolation, no ?. operator). No installer
// tool to install, nothing to download.
//
//   Computah-Setup-<version>.exe   carries the app (resource "payload.zip", the beta zip) and the uninstaller
//                                  (resource "uninstall.exe": this same program built without the payload).
//   Uninstall Computah.exe         in the install folder; Windows' "Installed apps" runs it.
//
// Per user, no administrator rights: the app goes to %LOCALAPPDATA%\Programs\Computah, a Start menu shortcut and an
// entry in Installed apps (HKCU). The person's data (%LOCALAPPDATA%\Computah: conversations, settings, saved keys) is
// never in the install folder; the uninstaller only deletes it when they tick the box.
//
// Switches (for tests and scripted installs): /silent  /dir=<folder>  /nolaunch  /desktop (desktop shortcut)
//   uninstall: /uninstall  /silent  /deletedata

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Computah Setup")]
[assembly: AssemblyProduct("Computah")]
[assembly: AssemblyDescription("Installs Computah for the current Windows user")]

static class Setup
{
    const string AppName = "Computah";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Computah";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string UninstallerName = "Uninstall Computah.exe";

    static readonly Color Bg = Color.FromArgb(0x1C, 0x1C, 0x21), Fg = Color.FromArgb(0xEC, 0xEC, 0xEE),
        Muted = Color.FromArgb(0x9A, 0x9C, 0xA8), Accent = Color.FromArgb(0x5C, 0xE1, 0xFF), Field = Color.FromArgb(0x12, 0x13, 0x18);

    static Dictionary<string, string> opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    [STAThread]
    static int Main(string[] args)
    {
        foreach (var a in args)
        {
            var t = a.TrimStart('/', '-');
            int eq = t.IndexOf('=');
            if (eq > 0) opts[t.Substring(0, eq)] = t.Substring(eq + 1).Trim('"');
            else opts[t] = "";
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            bool hasPayload = Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") != null;
            if (opts.ContainsKey("uninstall") || !hasPayload) return Uninstall();
            return Install();
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            return 1;
        }
    }

    static bool Silent { get { return opts.ContainsKey("silent"); } }

    static void Fail(string message)
    {
        if (Silent) Console.Error.WriteLine(message);
        else MessageBox.Show(message, AppName + " Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    static string DefaultDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName); }
    }

    static string StartMenuLink
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk"); }
    }

    static string DesktopLink
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"); }
    }

    static string DataDir
    {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName); }
    }

    // ------------------------------------------------------------------ install

    static int Install()
    {
        string dir = opts.ContainsKey("dir") ? opts["dir"] : (InstalledDir() ?? DefaultDir);
        if (Silent)
        {
            string error = DoInstall(dir, opts.ContainsKey("desktop"), delegate(int p, string s) { }, true);
            if (error != null) { Console.Error.WriteLine(error); return 1; }
            if (!opts.ContainsKey("nolaunch")) Launch(Path.Combine(FinalDir(dir), AppName + ".exe"));
            return 0;
        }
        var form = new InstallForm(dir);
        Application.Run(form);
        return form.Succeeded ? 0 : 1;
    }

    /// Where an earlier version was installed (an update goes to the same folder).
    static string InstalledDir()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(UninstallKey))
        {
            var d = k == null ? null : k.GetValue("InstallLocation") as string;
            return d != null && File.Exists(Path.Combine(d, AppName + ".exe")) ? d : null;
        }
    }

    /// A folder that already has other things in it (and isn't Computah) gets a Computah folder inside it: an install
    /// or an uninstall must never empty a folder of the person's own files.
    static string FinalDir(string dir)
    {
        dir = Path.GetFullPath(dir).TrimEnd('\\');
        bool ours = File.Exists(Path.Combine(dir, AppName + ".exe"))
                    || string.Equals(dir, Path.GetFullPath(DefaultDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (!ours && Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) return Path.Combine(dir, AppName);
        return dir;
    }

    /// Returns null when it worked, else what went wrong.
    internal static string DoInstall(string chosen, bool desktop, Action<int, string> progress, bool closeRunning)
    {
        string dir = FinalDir(chosen);
        progress(0, "Closing Computah…");
        if (!CloseRunning(dir, closeRunning)) return "Computah is still running. Close it from its tray icon and try again.";

        progress(2, "Removing the old version…");
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.GetFiles(dir)) TryDelete(f);
            foreach (var d in Directory.GetDirectories(dir)) TryDeleteDir(d);
        }
        Directory.CreateDirectory(dir);
        string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";

        long total = 0;
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            var entries = zip.Entries.Where(e => e.Length > 0 || !e.FullName.EndsWith("/")).ToList();
            int i = 0;
            foreach (var e in entries)
            {
                i++;
                // the beta zip has one top folder ("Computah\..."); PowerShell 5 writes "\" separators, others "/"
                string name = e.FullName.Replace('\\', '/');
                int slash = name.IndexOf('/');
                if (slash >= 0) name = name.Substring(slash + 1);
                if (name.Length == 0 || name.EndsWith("/")) continue;
                string target = Path.GetFullPath(Path.Combine(dir, name.Replace('/', '\\')));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // never outside the folder
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                e.ExtractToFile(target, true);
                total += e.Length;
                if (i % 10 == 0 || i == entries.Count) progress(5 + (int)(85L * i / entries.Count), "Copying files…  " + i + " of " + entries.Count);
            }
        }
        if (!File.Exists(Path.Combine(dir, AppName + ".exe"))) return "The package is damaged: Computah.exe is missing from it.";

        progress(92, "Adding the uninstaller…");
        string uninstaller = Path.Combine(dir, UninstallerName);
        using (var u = Assembly.GetExecutingAssembly().GetManifestResourceStream("uninstall.exe"))
        using (var f = File.Create(uninstaller)) u.CopyTo(f);

        progress(95, "Adding Computah to the Start menu…");
        string exe = Path.Combine(dir, AppName + ".exe");
        Shortcut(StartMenuLink, exe, dir, "Your desktop assistant: Alt+A in any app");
        if (desktop) Shortcut(DesktopLink, exe, dir, "Your desktop assistant: Alt+A in any app");
        else if (File.Exists(DesktopLink) && LinkPointsInto(DesktopLink, dir)) { } // an earlier one stays
        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version.Text);
            k.SetValue("Publisher", AppName);
            k.SetValue("DisplayIcon", exe + ",0");
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", "\"" + uninstaller + "\"");
            k.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /silent");
            k.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, total / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        }
        // "Start with Windows" of an earlier copy in another folder would start the old one: point it here
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            var old = run == null ? null : run.GetValue(AppName) as string;
            if (old != null && old.IndexOf(exe, StringComparison.OrdinalIgnoreCase) < 0) run.SetValue(AppName, "\"" + exe + "\"");
        }
        progress(100, "Done.");
        return null;
    }

    static void Launch(string exe)
    {
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }); }
        catch (Exception ex) { Fail("Computah is installed but didn't start: " + ex.Message); }
    }

    /// Ends Computah processes started from this folder (the files can't be replaced while it runs).
    static bool CloseRunning(string dir, bool kill)
    {
        var running = RunningIn(dir);
        if (running.Count == 0) return true;
        if (!kill) return false;
        foreach (var p in running) { try { p.Kill(); p.WaitForExit(8000); } catch { } }
        Thread.Sleep(300);
        return RunningIn(dir).Count == 0;
    }

    static List<Process> RunningIn(string dir)
    {
        string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        var list = new List<Process>();
        foreach (var p in Process.GetProcessesByName(AppName))
        {
            try { if (p.MainModule.FileName.StartsWith(root, StringComparison.OrdinalIgnoreCase)) list.Add(p); }
            catch { }
        }
        return list;
    }

    static void Shortcut(string link, string target, string workDir, string description)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(type);
        object sc = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
        var st = sc.GetType();
        st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
        st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
        st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { description });
        st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
        st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
    }

    static bool LinkPointsInto(string link, string dir)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(type);
            object sc = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
            var target = sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
            return target != null && target.StartsWith(Path.GetFullPath(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static void TryDelete(string f) { try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch { } }

    static void TryDeleteDir(string d)
    {
        for (int i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(d)) Directory.Delete(d, true); return; }
            catch { Thread.Sleep(300); }
        }
    }

    // ------------------------------------------------------------------ uninstall

    static int Uninstall()
    {
        string self = Assembly.GetExecutingAssembly().Location;
        string dir = opts.ContainsKey("dir") ? opts["dir"] : Path.GetDirectoryName(self);
        if (!File.Exists(Path.Combine(dir, AppName + ".exe")) && InstalledDir() != null) dir = InstalledDir();
        if (!File.Exists(Path.Combine(dir, AppName + ".exe")) && !opts.ContainsKey("fromtemp"))
        {
            Fail("Computah isn't installed in " + dir + ".");
            return 1;
        }

        // A program can't delete the folder it runs from: run a copy from %TEMP%, which deletes itself afterwards.
        if (!opts.ContainsKey("fromtemp"))
        {
            string copy = Path.Combine(Path.GetTempPath(), "Computah-uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
            File.Copy(self, copy, true);
            var args = "/uninstall /fromtemp \"/dir=" + dir + "\" /parent=" + Process.GetCurrentProcess().Id
                       + (Silent ? " /silent" : "") + (opts.ContainsKey("deletedata") ? " /deletedata" : "");
            Process.Start(new ProcessStartInfo(copy, args) { UseShellExecute = false });
            return 0; // at once: this file is in the folder the copy deletes
        }
        int parent;
        if (opts.ContainsKey("parent") && int.TryParse(opts["parent"], out parent))
        {
            try { Process.GetProcessById(parent).WaitForExit(15000); } catch { } // already gone
        }

        bool deleteData = opts.ContainsKey("deletedata");
        if (!Silent)
        {
            var ask = new UninstallForm();
            Application.Run(ask);
            if (!ask.Confirmed) { SelfDelete(); return 1; }
            deleteData = ask.DeleteData;
        }
        string error = DoUninstall(dir, deleteData);
        if (error != null) Fail(error);
        else if (!Silent)
            MessageBox.Show("Computah was removed." + (deleteData ? "" : "\n\nYour conversations and settings are still in " + DataDir + "."),
                            AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        SelfDelete();
        return error == null ? 0 : 1;
    }

    internal static string DoUninstall(string dir, bool deleteData)
    {
        if (!CloseRunning(dir, true)) return "Computah is still running. Close it from its tray icon and try again.";
        string exe = Path.Combine(dir, AppName + ".exe");
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
        {
            var v = run == null ? null : run.GetValue(AppName) as string;
            if (v != null && v.IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0) run.DeleteValue(AppName, false);
        }
        foreach (var link in new[] { StartMenuLink, DesktopLink })
            if (File.Exists(link) && LinkPointsInto(link, dir)) TryDelete(link);
        // only a folder that is Computah's: its exe is there (FinalDir never installs into a folder of other files)
        if (File.Exists(exe)) TryDeleteDir(dir);
        using (var k = Registry.CurrentUser.OpenSubKey(UninstallKey))
        {
            var loc = k == null ? null : k.GetValue("InstallLocation") as string;
            if (k != null && (loc == null || string.Equals(Path.GetFullPath(loc).TrimEnd('\\'), Path.GetFullPath(dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                k.Close();
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
            }
        }
        if (deleteData) TryDeleteDir(DataDir);
        if (Directory.Exists(dir) && File.Exists(exe)) return "Some files in " + dir + " couldn't be removed. Restart Windows and delete that folder.";
        return null;
    }

    static void SelfDelete()
    {
        if (!opts.ContainsKey("fromtemp")) return;
        try
        {
            var me = Assembly.GetExecutingAssembly().Location;
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & del /f /q \"" + me + "\"")
                { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch { }
    }

    // ------------------------------------------------------------------ windows

    internal static Label Text(string text, float size, Color color, FontStyle style)
    {
        return new Label { Text = text, AutoSize = false, ForeColor = color, BackColor = Color.Transparent, Font = new Font("Segoe UI", size, style) };
    }

    internal static Button Btn(string text, bool primary)
    {
        var b = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Bg, ForeColor = primary ? Color.FromArgb(0x10, 0x12, 0x18) : Fg, Height = 36,
        };
        b.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(0x55, 0x57, 0x62);
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    internal static void Style(Form f, string title)
    {
        f.Text = title;
        f.BackColor = Bg; f.ForeColor = Fg;
        f.FormBorderStyle = FormBorderStyle.FixedSingle; f.MaximizeBox = false; f.MinimizeBox = true;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.AutoScaleMode = AutoScaleMode.Dpi; f.AutoScaleDimensions = new SizeF(96f, 96f);
        f.Font = new Font("Segoe UI", 10f);
        try { f.Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }
    }

    sealed class InstallForm : Form
    {
        public bool Succeeded;
        readonly TextBox folder;
        readonly CheckBox desktop, launch;
        readonly ProgressBar bar;
        readonly Label status, sub;
        readonly Button go, cancel, change;
        bool done;

        public InstallForm(string dir)
        {
            Style(this, AppName + " Setup");
            ClientSize = new Size(520, 330);

            var title = Text(AppName + " " + Version.Text, 18f, Fg, FontStyle.Bold);
            title.SetBounds(26, 20, 470, 40);
            sub = Text("Your desktop assistant: press Alt+A in any app. It installs for your Windows account only, with no administrator rights.", 10f, Muted, FontStyle.Regular);
            sub.SetBounds(28, 62, 470, 44);
            var where = Text("Install to", 10f, Fg, FontStyle.Regular);
            where.SetBounds(28, 116, 200, 22);
            folder = new TextBox { Text = dir, BackColor = Field, ForeColor = Fg, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10f) };
            folder.SetBounds(30, 140, 360, 28);
            change = Btn("Change…", false);
            change.SetBounds(400, 137, 92, 32);
            change.Click += delegate
            {
                using (var pick = new FolderBrowserDialog { Description = "Where should Computah go?", SelectedPath = folder.Text })
                    if (pick.ShowDialog(this) == DialogResult.OK) folder.Text = pick.SelectedPath;
            };
            desktop = new CheckBox { Text = "Also put a shortcut on the desktop", ForeColor = Fg, BackColor = Bg, AutoSize = true };
            desktop.Location = new Point(30, 180);
            launch = new CheckBox { Text = "Start Computah now", ForeColor = Fg, BackColor = Bg, AutoSize = true, Checked = true, Visible = false };
            launch.Location = new Point(30, 180);
            bar = new ProgressBar { Visible = false, Style = ProgressBarStyle.Continuous };
            bar.SetBounds(30, 214, 462, 12);
            status = Text("", 9.5f, Muted, FontStyle.Regular);
            status.SetBounds(28, 230, 464, 40);
            go = Btn("Install", true);
            go.SetBounds(372, 278, 120, 36);
            cancel = Btn("Cancel", false);
            cancel.SetBounds(242, 278, 120, 36);
            cancel.Click += delegate { Close(); };
            go.Click += delegate { if (done) Finish(); else Start(); };
            AcceptButton = go; CancelButton = cancel;
            Controls.AddRange(new Control[] { title, sub, where, folder, change, desktop, launch, bar, status, go, cancel });
        }

        void Start()
        {
            string dir = folder.Text.Trim();
            if (dir.Length == 0) return;
            if (RunningIn(FinalDir(dir)).Count > 0 &&
                MessageBox.Show(this, "Computah is running. Close it and install this version?", AppName + " Setup",
                                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            go.Enabled = cancel.Enabled = change.Enabled = folder.Enabled = desktop.Enabled = false;
            bar.Visible = true;
            bool wantDesktop = desktop.Checked;
            var t = new Thread(delegate()
            {
                string error;
                try { error = DoInstall(dir, wantDesktop, Report, true); }
                catch (Exception ex) { error = ex.Message; }
                BeginInvoke(new Action(delegate { Finished(error, FinalDir(dir)); }));
            });
            t.IsBackground = true;
            t.Start();
        }

        void Report(int percent, string text)
        {
            BeginInvoke(new Action(delegate { bar.Value = Math.Max(0, Math.Min(100, percent)); status.Text = text; }));
        }

        string installedExe;

        void Finished(string error, string dir)
        {
            if (error != null)
            {
                status.ForeColor = Color.FromArgb(0xFF, 0x8A, 0x80);
                status.Text = error;
                go.Enabled = cancel.Enabled = change.Enabled = folder.Enabled = desktop.Enabled = true;
                return;
            }
            Succeeded = done = true;
            installedExe = Path.Combine(dir, AppName + ".exe");
            sub.Text = "Computah is installed. It lives in the tray, near the clock. Find it again in the Start menu.";
            status.Text = "Installed in " + dir;
            desktop.Visible = false; launch.Visible = true;
            go.Text = "Finish"; go.Enabled = true;
            cancel.Visible = false;
        }

        void Finish()
        {
            if (launch.Checked) Launch(installedExe);
            Close();
        }
    }

    sealed class UninstallForm : Form
    {
        public bool Confirmed, DeleteData;

        public UninstallForm()
        {
            Style(this, "Uninstall " + AppName);
            ClientSize = new Size(500, 250);
            var title = Text("Remove Computah from this PC?", 15f, Fg, FontStyle.Bold);
            title.SetBounds(24, 20, 460, 36);
            var sub = Text("This removes the app, its Start menu shortcut and \"Start with Windows\".", 10f, Muted, FontStyle.Regular);
            sub.SetBounds(26, 60, 450, 40);
            var data = new CheckBox { Text = "Also delete my conversations, settings and saved API keys", ForeColor = Fg, BackColor = Bg, AutoSize = true };
            data.Location = new Point(28, 108);
            var where = Text(DataDir, 9f, Muted, FontStyle.Regular);
            where.SetBounds(46, 134, 430, 36);
            var remove = Btn("Remove", true);
            remove.SetBounds(356, 192, 120, 36);
            var cancel = Btn("Cancel", false);
            cancel.SetBounds(226, 192, 120, 36);
            remove.Click += delegate { Confirmed = true; DeleteData = data.Checked; Close(); };
            cancel.Click += delegate { Close(); };
            AcceptButton = remove; CancelButton = cancel;
            Controls.AddRange(new Control[] { title, sub, data, where, remove, cancel });
        }
    }
}
