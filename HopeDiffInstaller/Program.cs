using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HopeDiffInstaller
{
    internal static class Program
    {
        private const string AppName = "HopeDiff";
        private const string AppVersion = "2.0.0";
        private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\HopeDiff";
        private const string PayloadResourceName = "HopeDiffPayload.zip";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args != null && args.Length > 0 &&
                (string.Equals(args[0], "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(args[0], "/uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                string targetDir = args.Length > 1 ? args[1] : AppDomain.CurrentDomain.BaseDirectory;
                RunUninstall(targetDir);
                return;
            }

            bool silent = args != null && Array.Exists(args, delegate(string a)
            {
                return string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase);
            });

            if (silent)
            {
                string defaultDir = GetDefaultInstallDir();
                InstallCore(defaultDir, true, true, null, null);
                return;
            }

            Application.Run(new SetupForm());
        }

        internal static string GetDefaultInstallDir()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppName);
        }

        internal static bool IsInsideLeagueFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string norm = path.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
            return norm.Contains(@"\riot games\league of legends");
        }

        internal static void StopRunningHopeDiff()
        {
            try
            {
                Process[] procs = Process.GetProcessesByName("HopeDiff");
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        if (!procs[i].HasExited)
                        {
                            procs[i].CloseMainWindow();
                            if (!procs[i].WaitForExit(1500))
                                procs[i].Kill();
                        }
                    }
                    catch { }
                    finally { procs[i].Dispose(); }
                }
            }
            catch { }
        }

        internal static void InstallCore(
            string installDir,
            bool createDesktopShortcut,
            bool createStartMenuShortcut,
            Action<int, string> onProgress,
            Action<string> onError)
        {
            try
            {
                if (onProgress != null) onProgress(5, "Closing running HopeDiff instances...");
                StopRunningHopeDiff();

                Directory.CreateDirectory(installDir);
                string cacheDir = Path.Combine(installDir, "data_cache");
                Directory.CreateDirectory(cacheDir);

                if (onProgress != null) onProgress(15, "Extracting HopeDiff files...");
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream res = asm.GetManifestResourceStream(PayloadResourceName))
                {
                    if (res == null)
                        throw new InvalidOperationException("Embedded installer payload not found.");

                    using (ZipArchive zip = new ZipArchive(res, ZipArchiveMode.Read))
                    {
                        int total = Math.Max(1, zip.Entries.Count);
                        int count = 0;
                        foreach (ZipArchiveEntry entry in zip.Entries)
                        {
                            count++;
                            string rel = entry.FullName.Replace('/', '\\').TrimStart('\\');
                            if (string.IsNullOrEmpty(rel)) continue;

                            string destPath = Path.GetFullPath(Path.Combine(installDir, rel));
                            string fullBase = Path.GetFullPath(installDir);
                            if (!destPath.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                            {
                                Directory.CreateDirectory(destPath);
                                continue;
                            }

                            // Preserve existing user settings and feedback logs during upgrades
                            if ((rel.Equals(@"data_cache\settings.json", StringComparison.OrdinalIgnoreCase) ||
                                 rel.Equals(@"data_cache\feedback_log.jsonl", StringComparison.OrdinalIgnoreCase)) &&
                                File.Exists(destPath))
                            {
                                continue;
                            }

                            string parent = Path.GetDirectoryName(destPath);
                            if (!string.IsNullOrEmpty(parent))
                                Directory.CreateDirectory(parent);

                            using (Stream src = entry.Open())
                            using (FileStream dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                src.CopyTo(dst);
                            }

                            if (onProgress != null && (count % 15 == 0 || count == total))
                            {
                                int pct = 15 + (int)(70.0 * count / total);
                                onProgress(pct, string.Format("Extracting ({0}/{1})...", count, total));
                            }
                        }
                    }
                }

                string exePath = Path.Combine(installDir, "HopeDiff.exe");
                if (!File.Exists(exePath))
                    throw new FileNotFoundException("HopeDiff.exe was not found after extraction.", exePath);

                if (onProgress != null) onProgress(90, "Creating shortcuts & registering uninstaller...");

                string uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
                try
                {
                    string selfExe = Assembly.GetExecutingAssembly().Location;
                    if (!string.Equals(selfExe, uninstallerPath, StringComparison.OrdinalIgnoreCase))
                        File.Copy(selfExe, uninstallerPath, true);
                }
                catch { }

                if (createDesktopShortcut)
                {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    CreateShortcut(
                        Path.Combine(desktop, "HopeDiff.lnk"),
                        exePath,
                        installDir,
                        "HopeDiff - League of Legends Draft, Meta & Coaching Overlay");
                }

                if (createStartMenuShortcut)
                {
                    string startDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                        AppName);
                    Directory.CreateDirectory(startDir);
                    CreateShortcut(
                        Path.Combine(startDir, "HopeDiff.lnk"),
                        exePath,
                        installDir,
                        "HopeDiff - League of Legends Draft, Meta & Coaching Overlay");
                }

                RegisterUninstaller(installDir, exePath, uninstallerPath);

                if (onProgress != null) onProgress(100, "Installation complete!");
            }
            catch (Exception ex)
            {
                if (onError != null) onError(ex.Message);
                else throw;
            }
        }

        private static void CreateShortcut(string lnkPath, string targetPath, string workingDir, string description)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { lnkPath });

                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath + ",0" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            catch { }
        }

        private static void RegisterUninstaller(string installDir, string exePath, string uninstallerPath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallRegKey))
                {
                    if (key == null) return;
                    key.SetValue("DisplayName", AppName);
                    key.SetValue("DisplayVersion", AppVersion);
                    key.SetValue("Publisher", "HopeDiff");
                    key.SetValue("InstallLocation", installDir);
                    key.SetValue("DisplayIcon", exePath);
                    key.SetValue("UninstallString", string.Format("\"{0}\" --uninstall \"{1}\"", uninstallerPath, installDir));
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        private static void RunUninstall(string installDir)
        {
            installDir = installDir.Trim().Trim('"');
            DialogResult res = MessageBox.Show(
                string.Format("Uninstall HopeDiff from:\n{0}?\n\nDesktop/Start Menu shortcuts and app files will be removed.", installDir),
                "Uninstall HopeDiff",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (res != DialogResult.Yes) return;

            StopRunningHopeDiff();

            try
            {
                string desktopLnk = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "HopeDiff.lnk");
                if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

                string startDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    AppName);
                if (Directory.Exists(startDir)) Directory.Delete(startDir, true);
            }
            catch { }

            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, false);
            }
            catch { }

            // Delete files except currently running Uninstall.exe, then self-delete via hidden cmd
            try
            {
                string selfExe = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
                if (Directory.Exists(installDir))
                {
                    foreach (string sub in Directory.GetDirectories(installDir))
                    {
                        try { Directory.Delete(sub, true); } catch { }
                    }
                    foreach (string file in Directory.GetFiles(installDir))
                    {
                        try
                        {
                            if (!string.Equals(Path.GetFullPath(file), selfExe, StringComparison.OrdinalIgnoreCase))
                                File.Delete(file);
                        }
                        catch { }
                    }
                }

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = string.Format("/c ping 127.0.0.1 -n 2 > nul & rmdir /s /q \"{0}\"", installDir),
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                Process.Start(psi);
            }
            catch { }

            MessageBox.Show("HopeDiff has been uninstalled.", "HopeDiff", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly TextBox _pathBox;
        private readonly Button _browseBtn;
        private readonly CheckBox _desktopChk;
        private readonly CheckBox _startMenuChk;
        private readonly CheckBox _launchChk;
        private readonly Label _warnLbl;
        private readonly Label _statusLbl;
        private readonly ProgressBar _progress;
        private readonly Button _installBtn;
        private readonly Button _closeBtn;
        private bool _installed;

        public SetupForm()
        {
            Text = "HopeDiff v2.0 Setup";
            ClientSize = new Size(560, 390);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(10, 20, 40);
            ForeColor = Color.FromArgb(240, 230, 210);
            Font = new Font("Segoe UI", 9.5f);

            Label titleLbl = new Label
            {
                Text = "◆ HOPEDIFF v2.0 SETUP",
                Location = new Point(24, 18),
                Size = new Size(512, 32),
                Font = new Font("Segoe UI", 16f, FontStyle.Bold),
                ForeColor = Color.FromArgb(200, 155, 60)
            };
            Controls.Add(titleLbl);

            Label subLbl = new Label
            {
                Text = "Real-time League of Legends Draft, OP.GG Master+ Builds & Coaching Overlay",
                Location = new Point(26, 52),
                Size = new Size(510, 22),
                ForeColor = Color.FromArgb(160, 155, 140)
            };
            Controls.Add(subLbl);

            Panel divider = new Panel
            {
                Location = new Point(24, 82),
                Size = new Size(512, 1),
                BackColor = Color.FromArgb(70, 55, 20)
            };
            Controls.Add(divider);

            Label destLbl = new Label
            {
                Text = "Install Folder (keep outside Riot Games\\League of Legends):",
                Location = new Point(24, 96),
                Size = new Size(512, 20),
                ForeColor = Color.FromArgb(205, 190, 145)
            };
            Controls.Add(destLbl);

            _pathBox = new TextBox
            {
                Text = Program.GetDefaultInstallDir(),
                Location = new Point(24, 120),
                Size = new Size(422, 26),
                BackColor = Color.FromArgb(15, 28, 52),
                ForeColor = Color.FromArgb(240, 230, 210),
                BorderStyle = BorderStyle.FixedSingle
            };
            _pathBox.TextChanged += delegate { ValidatePath(); };
            Controls.Add(_pathBox);

            _browseBtn = new Button
            {
                Text = "Browse...",
                Location = new Point(454, 119),
                Size = new Size(82, 27),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(22, 42, 74),
                ForeColor = Color.FromArgb(240, 230, 210)
            };
            _browseBtn.FlatAppearance.BorderColor = Color.FromArgb(120, 90, 40);
            _browseBtn.Click += OnBrowse;
            Controls.Add(_browseBtn);

            _warnLbl = new Label
            {
                Text = "⚠ Do not install inside League of Legends' folder — Riot Client deletes extra folders on updates.",
                Location = new Point(24, 150),
                Size = new Size(512, 20),
                ForeColor = Color.FromArgb(255, 110, 110),
                Visible = false
            };
            Controls.Add(_warnLbl);

            _desktopChk = new CheckBox
            {
                Text = "Create Desktop shortcut",
                Location = new Point(26, 178),
                Size = new Size(480, 24),
                Checked = true
            };
            Controls.Add(_desktopChk);

            _startMenuChk = new CheckBox
            {
                Text = "Create Start Menu shortcut",
                Location = new Point(26, 204),
                Size = new Size(480, 24),
                Checked = true
            };
            Controls.Add(_startMenuChk);

            _launchChk = new CheckBox
            {
                Text = "Launch HopeDiff after installation",
                Location = new Point(26, 230),
                Size = new Size(480, 24),
                Checked = true
            };
            Controls.Add(_launchChk);

            _statusLbl = new Label
            {
                Text = "Ready to install (includes .NET runtime & Patch 16.23.1 cache — no extra downloads needed).",
                Location = new Point(24, 274),
                Size = new Size(512, 20),
                ForeColor = Color.FromArgb(10, 200, 185)
            };
            Controls.Add(_statusLbl);

            _progress = new ProgressBar
            {
                Location = new Point(24, 300),
                Size = new Size(512, 18),
                Minimum = 0,
                Maximum = 100
            };
            Controls.Add(_progress);

            _installBtn = new Button
            {
                Text = "Install HopeDiff",
                Location = new Point(318, 336),
                Size = new Size(134, 34),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                BackColor = Color.FromArgb(10, 135, 125),
                ForeColor = Color.White
            };
            _installBtn.FlatAppearance.BorderColor = Color.FromArgb(10, 200, 185);
            _installBtn.Click += OnInstallClick;
            Controls.Add(_installBtn);

            _closeBtn = new Button
            {
                Text = "Cancel",
                Location = new Point(460, 336),
                Size = new Size(76, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(24, 36, 58),
                ForeColor = Color.FromArgb(210, 205, 195)
            };
            _closeBtn.FlatAppearance.BorderColor = Color.FromArgb(70, 85, 110);
            _closeBtn.Click += delegate { Close(); };
            Controls.Add(_closeBtn);
        }

        private void ValidatePath()
        {
            bool bad = Program.IsInsideLeagueFolder(_pathBox.Text);
            _warnLbl.Visible = bad;
            _installBtn.Enabled = !bad && !string.IsNullOrWhiteSpace(_pathBox.Text);
        }

        private void OnBrowse(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose where to install HopeDiff";
                dlg.SelectedPath = _pathBox.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    string picked = dlg.SelectedPath;
                    if (!picked.EndsWith("HopeDiff", StringComparison.OrdinalIgnoreCase))
                        picked = Path.Combine(picked, "HopeDiff");
                    _pathBox.Text = picked;
                }
            }
        }

        private void OnInstallClick(object sender, EventArgs e)
        {
            if (_installed)
            {
                Close();
                return;
            }

            string targetDir = _pathBox.Text.Trim();
            if (Program.IsInsideLeagueFolder(targetDir))
            {
                MessageBox.Show(
                    "Please choose a folder outside Riot Games\\League of Legends so Riot Client updates will not delete HopeDiff.",
                    "Invalid Folder",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            _installBtn.Enabled = false;
            _browseBtn.Enabled = false;
            _pathBox.Enabled = false;
            _desktopChk.Enabled = false;
            _startMenuChk.Enabled = false;
            _launchChk.Enabled = false;
            _closeBtn.Enabled = false;

            bool desktop = _desktopChk.Checked;
            bool startMenu = _startMenuChk.Checked;
            bool launch = _launchChk.Checked;

            Thread worker = new Thread(delegate()
            {
                string errMsg = null;
                Program.InstallCore(
                    targetDir,
                    desktop,
                    startMenu,
                    delegate(int pct, string msg)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _progress.Value = Math.Max(0, Math.Min(100, pct));
                            _statusLbl.Text = msg;
                        }));
                    },
                    delegate(string err) { errMsg = err; });

                BeginInvoke(new Action(delegate
                {
                    if (!string.IsNullOrEmpty(errMsg))
                    {
                        _statusLbl.ForeColor = Color.FromArgb(255, 110, 110);
                        _statusLbl.Text = "Error: " + errMsg;
                        _installBtn.Enabled = true;
                        _browseBtn.Enabled = true;
                        _pathBox.Enabled = true;
                        _closeBtn.Enabled = true;
                        MessageBox.Show("Installation failed:\n" + errMsg, "HopeDiff Setup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    _installed = true;
                    _progress.Value = 100;
                    _statusLbl.ForeColor = Color.FromArgb(46, 229, 138);
                    _statusLbl.Text = "HopeDiff installed successfully to " + targetDir;
                    _installBtn.Text = "Finish";
                    _installBtn.Enabled = true;
                    _closeBtn.Text = "Close";
                    _closeBtn.Enabled = true;

                    if (launch)
                    {
                        try
                        {
                            ProcessStartInfo psi = new ProcessStartInfo
                            {
                                FileName = Path.Combine(targetDir, "HopeDiff.exe"),
                                WorkingDirectory = targetDir,
                                UseShellExecute = true
                            };
                            Process.Start(psi);
                        }
                        catch { }
                        Close();
                    }
                }));
            });
            worker.IsBackground = true;
            worker.Start();
        }
    }
}
