using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Management;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace DriverBackupTool
{
    // =====================================================================
    //  命令行参数
    // =====================================================================
    internal sealed class Options
    {
        public string OutDir = null;
        public string DesktopDir = null;
        public bool DryRun = false;
        public bool NoOpen = false;
        public bool NoWaitUsb = false;
        public bool NoElevate = false;
        public bool AutoClose = false;
        public bool AutoTarget = false;
        public bool OutExact = false;
        public TargetOption SelectedTarget = null;

        public static Options Parse(string[] args)
        {
            Options o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i];
                if (key == null) continue;
                string lower = key.ToLowerInvariant();

                if (lower == "--out" && i + 1 < args.Length) o.OutDir = args[++i];
                else if (lower.StartsWith("--out=")) o.OutDir = key.Substring(6);
                else if (lower == "--out-exact" && i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    o.OutDir = args[++i];
                    o.OutExact = true;
                }
                else if (lower.StartsWith("--out-exact="))
                {
                    o.OutDir = key.Substring(12);
                    o.OutExact = true;
                }
                else if (lower == "--desktop" && i + 1 < args.Length) o.DesktopDir = args[++i];
                else if (lower.StartsWith("--desktop=")) o.DesktopDir = key.Substring(10);
                else if (lower == "--dry-run") o.DryRun = true;
                else if (lower == "--no-open") o.NoOpen = true;
                else if (lower == "--no-wait-usb") o.NoWaitUsb = true;
                else if (lower == "--no-elevate") o.NoElevate = true;
                else if (lower == "--auto-close") o.AutoClose = true;
                else if (lower == "--auto-target") o.AutoTarget = true;
                else if (lower == "--out-exact") o.OutExact = true;
            }
            return o;
        }

        public string ToArgumentString()
        {
            StringBuilder sb = new StringBuilder();
            if (!string.IsNullOrEmpty(OutDir)) sb.Append("--out \"").Append(OutDir).Append("\" ");
            if (!string.IsNullOrEmpty(DesktopDir)) sb.Append("--desktop \"").Append(DesktopDir).Append("\" ");
            if (DryRun) sb.Append("--dry-run ");
            if (NoOpen) sb.Append("--no-open ");
            if (NoWaitUsb) sb.Append("--no-wait-usb ");
            if (NoElevate) sb.Append("--no-elevate ");
            if (AutoClose) sb.Append("--auto-close ");
            if (AutoTarget) sb.Append("--auto-target ");
            if (OutExact) sb.Append("--out-exact ");
            return sb.ToString();
        }
    }

    // =====================================================================
    //  程序入口
    // =====================================================================
    internal static class Program
    {
        internal const string Version = "1.2.0";
        internal static volatile int LastExitCode = 0;

        [STAThread]
        internal static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Options opt = Options.Parse(args);
            bool admin = IsAdministrator();

            // 正常情况下 exe 内嵌的清单会强制以管理员启动；这里再兜底一次，
            // 以便在没有清单的测试版本上也能主动申请提升权限。
            if (!admin && !opt.DryRun && !opt.NoElevate)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, opt.ToArgumentString());
                    psi.Verb = "runas";
                    psi.UseShellExecute = true;
                    psi.WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath);
                    Process.Start(psi);
                    return 0;
                }
                catch (Exception)
                {
                    // 用户取消了 UAC 或提升失败：继续以当前权限运行，界面中会给出提示。
                }
            }

            Application.Run(new MainForm(opt, admin));
            return LastExitCode;
        }

        internal static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // =====================================================================
    //  主窗口
    // =====================================================================
    internal sealed class MainForm : Form
    {
        private static readonly Color PageColor = Color.FromArgb(247, 249, 252);
        private static readonly Color HeaderColor = Color.FromArgb(244, 247, 251);

        private readonly Options _opt;
        private readonly bool _isAdmin;

        private Label _destLabel;
        private Label _statusLabel;
        private ProgressBar _progress;
        private TextBox _logBox;
        private Button _openButton;
        private Button _cancelButton;
        private CheckBox _openCheck;
        private System.Windows.Forms.Timer _pollTimer;

        private readonly StringBuilder _logBuffer = new StringBuilder();
        private readonly object _logLock = new object();

        private Thread _workerThread;
        private Process _activeProcess;
        private string _lastDest;
        private string _pollFolder;

        private volatile bool _cancel;
        private volatile bool _skipWait;
        private volatile bool _waitingForUsb;
        private volatile bool _pollActive;
        private volatile bool _finished;
        private volatile bool _autoOpenWanted;

        internal MainForm(Options opt, bool isAdmin)
        {
            _opt = opt;
            _isAdmin = isAdmin;
            _autoOpenWanted = !opt.NoOpen;

            BuildUi();

            Shown += delegate { BeginStart(); };
            FormClosing += OnFormClosing;
        }

        // ---------------------------------------------------------------
        //  界面
        // ---------------------------------------------------------------
        private void BuildUi()
        {
            SuspendLayout();

            Font uiFont = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            Font titleFont = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold, GraphicsUnit.Point);

            Text = "驱动备份工具 v1.2";
            ClientSize = new Size(820, 560);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = PageColor;
            Font = uiFont;
            AutoScaleMode = AutoScaleMode.Font;

            // ---- 顶部信息区 ----
            Panel topPanel = new Panel();
            topPanel.Dock = DockStyle.Top;
            topPanel.Height = 106;
            topPanel.BackColor = HeaderColor;

            Label titleLabel = new Label();
            titleLabel.AutoSize = true;
            titleLabel.Text = "驱动备份工具";
            titleLabel.Font = titleFont;
            titleLabel.ForeColor = Color.FromArgb(28, 53, 92);
            titleLabel.Location = new Point(18, 12);
            titleLabel.UseMnemonic = false;
            topPanel.Controls.Add(titleLabel);

            Label tagline = new Label();
            tagline.AutoSize = true;
            tagline.Text = "v1.2  ·  可选择目标盘  ·  备份本机全部第三方驱动";
            tagline.ForeColor = Color.FromArgb(120, 132, 150);
            tagline.Location = new Point(182, 24);
            tagline.UseMnemonic = false;
            topPanel.Controls.Add(tagline);

            _destLabel = new Label();
            _destLabel.AutoSize = false;
            _destLabel.Bounds = new Rectangle(18, 50, 784, 22);
            _destLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _destLabel.Text = "目标位置：正在检测 U 盘…";
            _destLabel.AutoEllipsis = true;
            _destLabel.ForeColor = Color.FromArgb(60, 70, 85);
            _destLabel.UseMnemonic = false;
            topPanel.Controls.Add(_destLabel);

            _statusLabel = new Label();
            _statusLabel.AutoSize = false;
            _statusLabel.Bounds = new Rectangle(18, 76, 784, 22);
            _statusLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _statusLabel.Text = "准备中…";
            _statusLabel.AutoEllipsis = true;
            _statusLabel.ForeColor = Color.FromArgb(45, 108, 223);
            _statusLabel.UseMnemonic = false;
            topPanel.Controls.Add(_statusLabel);

            Panel separator = new Panel();
            separator.Dock = DockStyle.Bottom;
            separator.Height = 1;
            separator.BackColor = Color.FromArgb(220, 225, 233);
            topPanel.Controls.Add(separator);

            // ---- 进度条 ----
            Panel progressPanel = new Panel();
            progressPanel.Dock = DockStyle.Top;
            progressPanel.Height = 34;
            progressPanel.BackColor = PageColor;

            _progress = new ProgressBar();
            _progress.Bounds = new Rectangle(18, 8, 784, 18);
            _progress.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Minimum = 0;
            _progress.Maximum = 100;
            _progress.Value = 0;
            progressPanel.Controls.Add(_progress);

            // ---- 日志 ----
            Panel logPanel = new Panel();
            logPanel.Dock = DockStyle.Fill;
            logPanel.Padding = new Padding(14, 10, 14, 8);
            logPanel.BackColor = PageColor;

            _logBox = new TextBox();
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.Dock = DockStyle.Fill;
            _logBox.BackColor = Color.White;
            _logBox.ForeColor = Color.FromArgb(35, 42, 52);
            _logBox.BorderStyle = BorderStyle.FixedSingle;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.WordWrap = true;
            _logBox.HideSelection = false;
            _logBox.TabStop = false;
            _logBox.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            logPanel.Controls.Add(_logBox);

            // ---- 底部按钮 ----
            Panel bottomPanel = new Panel();
            bottomPanel.Dock = DockStyle.Bottom;
            bottomPanel.Height = 56;
            bottomPanel.BackColor = PageColor;

            Panel bottomLine = new Panel();
            bottomLine.Dock = DockStyle.Top;
            bottomLine.Height = 1;
            bottomLine.BackColor = Color.FromArgb(225, 229, 236);
            bottomPanel.Controls.Add(bottomLine);

            _openCheck = new CheckBox();
            _openCheck.AutoSize = true;
            _openCheck.Text = "完成后自动打开备份文件夹";
            _openCheck.Location = new Point(18, 18);
            _openCheck.Checked = !_opt.NoOpen;
            _openCheck.ForeColor = Color.FromArgb(60, 70, 85);
            _openCheck.UseMnemonic = false;
            _openCheck.CheckedChanged += delegate { _autoOpenWanted = _openCheck.Checked; };
            bottomPanel.Controls.Add(_openCheck);

            _openButton = new Button();
            _openButton.Text = "打开备份文件夹";
            _openButton.Size = new Size(140, 30);
            _openButton.Location = new Point(548, 13);
            _openButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _openButton.Enabled = false;
            _openButton.Click += delegate { OpenFolder(_lastDest); };
            bottomPanel.Controls.Add(_openButton);

            _cancelButton = new Button();
            _cancelButton.Text = "取消";
            _cancelButton.Size = new Size(104, 30);
            _cancelButton.Location = new Point(696, 13);
            _cancelButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _cancelButton.Click += OnCancelClick;
            bottomPanel.Controls.Add(_cancelButton);

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 900;
            _pollTimer.Tick += UpdateProgressTick;

            Controls.Add(logPanel);
            Controls.Add(bottomPanel);
            Controls.Add(progressPanel);
            Controls.Add(topPanel);

            ResumeLayout(false);
            PerformLayout();
        }

        // ---------------------------------------------------------------
        //  启动前选择目标盘
        // ---------------------------------------------------------------
        private void BeginStart()
        {
            // --out / --desktop / --auto-target 用于自动化和脚本，跳过交互式选盘。
            if (!string.IsNullOrEmpty(_opt.OutDir) || !string.IsNullOrEmpty(_opt.DesktopDir) || _opt.AutoTarget)
            {
                StartBackup();
                return;
            }

            using (TargetSelectForm dialog = new TargetSelectForm(_opt))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    Program.LastExitCode = 3;
                    Close();
                    return;
                }
                _opt.SelectedTarget = dialog.SelectedTarget;
            }
            StartBackup();
        }

        // ---------------------------------------------------------------
        //  后台任务启动
        // ---------------------------------------------------------------
        private void StartBackup()
        {
            _workerThread = new Thread(new ThreadStart(delegate
            {
                new BackupEngine(_opt, _isAdmin, this).Run();
            }));
            _workerThread.IsBackground = true;
            _workerThread.Start();
        }

        // ---------------------------------------------------------------
        //  供备份引擎调用的界面方法（可在任意线程调用）
        // ---------------------------------------------------------------
        internal bool IsCancelRequested
        {
            get { return _cancel; }
        }

        internal bool IsSkipWaitRequested
        {
            get { return _skipWait; }
        }

        internal void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message;
            lock (_logLock)
            {
                _logBuffer.AppendLine(line);
            }
            Post(delegate { AppendLogText(line); });
        }

        internal string GetLogText()
        {
            lock (_logLock)
            {
                return _logBuffer.ToString();
            }
        }

        internal void SetStatus(string text)
        {
            Post(delegate
            {
                _statusLabel.Text = text;
                _statusLabel.ForeColor = Color.FromArgb(45, 108, 223);
            });
        }

        internal void SetDestination(string text)
        {
            Post(delegate { _destLabel.Text = text; });
        }

        internal void SetProgressMarquee(bool on)
        {
            Post(delegate
            {
                if (on)
                {
                    _progress.Style = ProgressBarStyle.Marquee;
                    _progress.MarqueeAnimationSpeed = 30;
                }
                else
                {
                    _progress.Style = ProgressBarStyle.Continuous;
                    _progress.MarqueeAnimationSpeed = 0;
                    _progress.Value = 100;
                }
            });
        }

        internal void SetProgressValue(int percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            Post(delegate
            {
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.MarqueeAnimationSpeed = 0;
                _progress.Value = percent;
            });
        }

        internal void StartProgressPolling(string folder)
        {
            Post(delegate
            {
                _pollFolder = folder;
                _pollActive = true;
            });
        }

        internal void StopProgressPolling()
        {
            Post(delegate { _pollActive = false; });
        }

        internal void SetWaitingForUsb(bool waiting)
        {
            _waitingForUsb = waiting;
            Post(delegate
            {
                _cancelButton.Text = waiting ? "跳过等待" : "取消";
                _cancelButton.Enabled = true;
            });
        }

        internal void SetActiveProcess(Process process)
        {
            _activeProcess = process;
        }

        internal void ShowError(string message)
        {
            if (_opt.AutoClose) return;
            Post(delegate
            {
                if (IsDisposed) return;
                MessageBox.Show(this, message, "驱动备份工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
            });
        }

        internal void ShowWarning(string message)
        {
            if (_opt.AutoClose) return;
            Post(delegate
            {
                if (IsDisposed) return;
                MessageBox.Show(this, message, "驱动备份工具", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            });
        }

        internal void Finish(bool success, bool partial, string destination, bool canceled)
        {
            if (canceled) Program.LastExitCode = 3;
            else if (success) Program.LastExitCode = 0;
            else if (partial) Program.LastExitCode = 2;
            else Program.LastExitCode = 1;

            _finished = true;
            _lastDest = destination;
            _pollActive = false;

            Post(delegate
            {
                try
                {
                    _cancelButton.Text = "关闭";
                    _cancelButton.Enabled = true;
                    if (!string.IsNullOrEmpty(destination) && Directory.Exists(destination))
                    {
                        _openButton.Enabled = true;
                    }

                    if (canceled)
                    {
                        _statusLabel.Text = "已取消";
                        _statusLabel.ForeColor = Color.FromArgb(180, 120, 30);
                    }
                    else if (success)
                    {
                        _statusLabel.Text = "备份完成";
                        _statusLabel.ForeColor = Color.FromArgb(30, 130, 70);
                    }
                    else if (partial)
                    {
                        _statusLabel.Text = "备份不完整，请查看日志";
                        _statusLabel.ForeColor = Color.FromArgb(180, 120, 30);
                    }
                    else
                    {
                        _statusLabel.Text = "备份失败，请查看日志";
                        _statusLabel.ForeColor = Color.FromArgb(190, 40, 40);
                    }

                    if (success && !canceled && !string.IsNullOrEmpty(destination)
                        && Directory.Exists(destination) && _autoOpenWanted && !_opt.NoOpen)
                    {
                        OpenFolder(destination);
                    }

                    if (_opt.AutoClose)
                    {
                        BeginInvoke(new Action(delegate { Close(); }));
                    }
                }
                catch (Exception)
                {
                }
            });
        }

        internal void OpenFolder(string folder)
        {
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Log("无法打开文件夹：" + ex.Message);
            }
        }

        // ---------------------------------------------------------------
        //  内部事件
        // ---------------------------------------------------------------
        private void Post(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch (Exception)
            {
            }
        }

        private void AppendLogText(string line)
        {
            if (_logBox == null || _logBox.IsDisposed) return;
            try
            {
                _logBox.AppendText(line + Environment.NewLine);
                if (_logBox.TextLength > 400000)
                {
                    _logBox.Text = _logBox.Text.Substring(_logBox.TextLength - 300000);
                }
                _logBox.SelectionStart = _logBox.TextLength;
                _logBox.SelectionLength = 0;
                _logBox.ScrollToCaret();
            }
            catch (Exception)
            {
            }
        }

        private void UpdateProgressTick(object sender, EventArgs e)
        {
            if (!_pollActive || string.IsNullOrEmpty(_pollFolder)) return;
            try
            {
                int packages = 0;
                int files = 0;
                long bytes = 0;
                foreach (string file in Directory.EnumerateFiles(_pollFolder, "*", SearchOption.AllDirectories))
                {
                    files++;
                    if (file.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)) packages++;
                    try
                    {
                        bytes += new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                    }
                }
                SetStatus("正在导出驱动包… 已写入 " + packages + " 个驱动包 / "
                    + files + " 个文件（" + Util.FormatSize(bytes) + "）");
            }
            catch (Exception)
            {
                // U 盘被拔出或目录暂时不可读时忽略本次刷新。
            }
        }

        private void OnCancelClick(object sender, EventArgs e)
        {
            if (_finished)
            {
                Close();
                return;
            }

            if (_waitingForUsb)
            {
                _skipWait = true;
                _cancelButton.Enabled = false;
                SetStatus("已选择跳过等待，正在准备桌面备份…");
                return;
            }

            DialogResult result = MessageBox.Show(this,
                "备份正在进行，确定要取消吗？\r\n已导出的文件将不完整。",
                "确认取消", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (result == DialogResult.Yes)
            {
                _cancel = true;
                SetStatus("正在取消，请稍候…");
                KillActiveProcess();
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_finished || _workerThread == null || !_workerThread.IsAlive) return;
            if (_cancel) return;

            DialogResult result = MessageBox.Show(this,
                "备份仍在进行中。\r\n确定要停止备份并退出吗？",
                "退出确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (result != DialogResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            _cancel = true;
            KillActiveProcess();
        }

        private void KillActiveProcess()
        {
            try
            {
                Process process = _activeProcess;
                if (process != null && !process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (Exception)
            {
            }
        }
    }

    // =====================================================================
    //  选择备份目标
    // =====================================================================
    internal sealed class TargetSelectForm : Form
    {
        private readonly Options _opt;
        private readonly ListBox _list;
        private readonly Label _hint;
        private readonly Button _okButton;
        private readonly Button _cancelButton;
        private readonly Button _refreshButton;
        private readonly Button _browseButton;
        private readonly List<TargetOption> _options = new List<TargetOption>();
        private TargetOption _selectedTarget;

        internal TargetOption SelectedTarget
        {
            get { return _selectedTarget; }
        }

        internal TargetSelectForm(Options opt)
        {
            _opt = opt;

            Text = "选择备份目标";
            ClientSize = new Size(660, 480);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(247, 249, 252);
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.Font;

            Label title = new Label();
            title.AutoSize = true;
            title.Text = "选择备份目标";
            title.Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.FromArgb(28, 53, 92);
            title.Location = new Point(18, 14);
            title.UseMnemonic = false;
            Controls.Add(title);

            Label subtitle = new Label();
            subtitle.AutoSize = true;
            subtitle.Text = "U 盘优先；也可以指定固定磁盘、桌面或任意文件夹。";
            subtitle.ForeColor = Color.FromArgb(105, 117, 135);
            subtitle.Location = new Point(20, 45);
            subtitle.UseMnemonic = false;
            Controls.Add(subtitle);

            _list = new ListBox();
            _list.Bounds = new Rectangle(18, 76, 624, 264);
            _list.IntegralHeight = false;
            _list.BorderStyle = BorderStyle.FixedSingle;
            _list.BackColor = Color.White;
            _list.ForeColor = Color.FromArgb(35, 42, 52);
            _list.HorizontalScrollbar = true;
            _list.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            _list.SelectedIndexChanged += delegate { UpdateHint(); };
            _list.DoubleClick += delegate { AcceptSelection(); };
            Controls.Add(_list);

            _hint = new Label();
            _hint.AutoSize = false;
            _hint.Bounds = new Rectangle(18, 348, 624, 48);
            _hint.Text = "";
            _hint.ForeColor = Color.FromArgb(105, 117, 135);
            _hint.UseMnemonic = false;
            Controls.Add(_hint);

            _browseButton = new Button();
            _browseButton.Text = "浏览文件夹…";
            _browseButton.Bounds = new Rectangle(18, 410, 124, 30);
            _browseButton.Click += OnBrowseClick;
            Controls.Add(_browseButton);

            _refreshButton = new Button();
            _refreshButton.Text = "刷新";
            _refreshButton.Bounds = new Rectangle(150, 410, 72, 30);
            _refreshButton.Click += delegate { ReloadTargets(SelectedOptionRoot()); };
            Controls.Add(_refreshButton);

            _cancelButton = new Button();
            _cancelButton.Text = "取消";
            _cancelButton.Bounds = new Rectangle(540, 410, 102, 30);
            _cancelButton.DialogResult = DialogResult.Cancel;
            Controls.Add(_cancelButton);

            _okButton = new Button();
            _okButton.Text = "开始备份";
            _okButton.Bounds = new Rectangle(426, 410, 104, 30);
            _okButton.Click += delegate { AcceptSelection(); };
            Controls.Add(_okButton);

            AcceptButton = _okButton;
            CancelButton = _cancelButton;

            ReloadTargets(null);
        }

        private void ReloadTargets(string keepRoot)
        {
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                _options.Clear();

                List<TargetOption> built = BuildOptions();
                int selected = 0;
                for (int i = 0; i < built.Count; i++)
                {
                    TargetOption option = built[i];
                    _options.Add(option);
                    _list.Items.Add(option);
                    if (!string.IsNullOrEmpty(keepRoot) && option.Root != null
                        && string.Equals(option.Root, keepRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = i;
                    }
                }
                if (_list.Items.Count > 0) _list.SelectedIndex = selected;
            }
            finally
            {
                _list.EndUpdate();
            }
            UpdateHint();
        }

        private List<TargetOption> BuildOptions()
        {
            List<TargetOption> options = new List<TargetOption>();

            TargetOption auto = new TargetOption();
            auto.Kind = "auto";
            auto.Title = "自动（U 盘优先）";
            auto.Detail = "先检测 U 盘；没有 U 盘时等待 10 秒，然后备份到桌面";
            options.Add(auto);

            string systemRoot = null;
            try
            {
                systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            }
            catch (Exception)
            {
            }

            List<TargetOption> drives = new List<TargetOption>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady) continue;
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) continue;

                    string root = drive.Name;
                    string label = "";
                    try { label = drive.VolumeLabel; }
                    catch (Exception) { }

                    long total = 0;
                    long free = -1;
                    try { total = drive.TotalSize; }
                    catch (Exception) { }
                    try { free = drive.AvailableFreeSpace; }
                    catch (Exception) { }

                    TargetOption option = new TargetOption();
                    option.Kind = "drive";
                    option.Root = root;
                    option.IsUsb = drive.DriveType == DriveType.Removable;
                    option.IsSystem = !string.IsNullOrEmpty(systemRoot)
                        && string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase);
                    option.FreeBytes = free;
                    option.TotalBytes = total;
                    option.Title = root + "  " + (string.IsNullOrEmpty(label)
                        ? (option.IsUsb ? "U 盘" : "本地磁盘")
                        : label);

                    string type = option.IsUsb ? "U 盘" : "固定磁盘";
                    if (option.IsSystem) type += "（系统盘）";
                    option.Detail = type + " · 可用 " + (free >= 0 ? Util.FormatSize(free) : "未知")
                        + " / 共 " + (total > 0 ? Util.FormatSize(total) : "未知");
                    drives.Add(option);
                }
                catch (Exception)
                {
                }
            }

            drives.Sort(delegate(TargetOption a, TargetOption b)
            {
                if (a.IsUsb != b.IsUsb) return a.IsUsb ? -1 : 1;
                return b.FreeBytes.CompareTo(a.FreeBytes);
            });
            options.AddRange(drives);

            TargetOption desktop = new TargetOption();
            desktop.Kind = "desktop";
            desktop.Root = Util.GetDesktopPath(_opt.DesktopDir);
            desktop.FreeBytes = Util.GetFreeSpace(desktop.Root);
            desktop.Title = "桌面";
            desktop.Detail = "始终可用 · " + desktop.Root
                + (desktop.FreeBytes >= 0 ? " · 可用 " + Util.FormatSize(desktop.FreeBytes) : "");
            options.Add(desktop);

            return options;
        }

        private string SelectedOptionRoot()
        {
            TargetOption option = _list.SelectedItem as TargetOption;
            if (option == null || option.Kind == "auto" || option.Kind == "desktop") return null;
            return option.Root;
        }

        private void UpdateHint()
        {
            TargetOption option = _list.SelectedItem as TargetOption;
            if (option == null)
            {
                _hint.Text = "";
                _okButton.Enabled = false;
                return;
            }

            _okButton.Enabled = true;
            _hint.ForeColor = Color.FromArgb(105, 117, 135);

            if (option.Kind == "auto")
            {
                _hint.Text = "程序会自动选择剩余空间最大的 U 盘；如果没有 U 盘，等待 10 秒后改为备份到桌面。";
                return;
            }

            if (option.FreeBytes >= 0 && !_opt.DryRun && option.FreeBytes < Util.MinTargetFreeBytes)
            {
                _okButton.Enabled = false;
                _hint.ForeColor = Color.FromArgb(190, 40, 40);
                _hint.Text = "该位置可用空间只有 " + Util.FormatSize(option.FreeBytes)
                    + "，不足以开始备份。请换一个磁盘，或选择“桌面”。";
                return;
            }

            if (option.FreeBytes >= 0 && option.FreeBytes < Util.RecommendedTargetFreeBytes)
            {
                _hint.ForeColor = Color.FromArgb(180, 120, 30);
                _hint.Text = "该位置可用 " + Util.FormatSize(option.FreeBytes)
                    + "。完整备份通常需要 5～10 GB；空间不足时程序会停止导出并把备份标记为“不完整”。";
                return;
            }

            _hint.Text = (option.Kind == "folder" ? "备份文件夹：" : "备份位置：") + option.Root;
        }

        private void OnBrowseClick(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择备份根目录（程序会在其中创建带时间戳的备份文件夹）";
                dialog.ShowNewFolderButton = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                try
                {
                    string full = Path.GetFullPath(dialog.SelectedPath);
                    Directory.CreateDirectory(full);

                    for (int i = _list.Items.Count - 1; i >= 0; i--)
                    {
                        TargetOption old = _list.Items[i] as TargetOption;
                        if (old != null && old.Kind == "folder")
                        {
                            _list.Items.RemoveAt(i);
                            _options.Remove(old);
                        }
                    }

                    TargetOption option = new TargetOption();
                    option.Kind = "folder";
                    option.Root = full;
                    option.FreeBytes = Util.GetFreeSpace(full);
                    option.Title = "指定文件夹";
                    option.Detail = full + (option.FreeBytes >= 0
                        ? " · 可用 " + Util.FormatSize(option.FreeBytes) : "");
                    _options.Add(option);
                    _list.Items.Add(option);
                    _list.SelectedItem = option;
                    UpdateHint();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "无法使用该文件夹：\r\n" + ex.Message,
                        "选择备份目标", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void AcceptSelection()
        {
            if (!_okButton.Enabled) return;
            TargetOption option = _list.SelectedItem as TargetOption;
            if (option == null) return;
            _selectedTarget = option;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // =====================================================================
    //  备份引擎
    // =====================================================================
    internal sealed class BackupEngine
    {
        private const long MinUsbFreeBytes = 512L * 1024L * 1024L;
        private const string LogFileName = "备份日志.txt";

        private readonly Options _opt;
        private readonly bool _isAdmin;
        private readonly MainForm _ui;
        private bool _artifactsCriticalFailed;

        internal BackupEngine(Options opt, bool isAdmin, MainForm ui)
        {
            _opt = opt;
            _isAdmin = isAdmin;
            _ui = ui;
        }

        // ---------------------------------------------------------------
        //  主流程
        // ---------------------------------------------------------------
        internal void Run()
        {
            Stopwatch watch = Stopwatch.StartNew();
            DateTime startedAt = DateTime.Now;

            string dest = null;
            bool success = false;
            bool canceled = false;
            bool partial = false;

            try
            {
                _ui.Log("驱动备份工具 v" + Program.Version + " 启动");
                _ui.Log("当前用户：" + Environment.UserName + (_isAdmin ? "（管理员权限）" : "（非管理员权限）"));
                string osDescription = GetOsDescription();
                _ui.Log("操作系统：" + osDescription);
                _ui.Log("运行模式：" + (_opt.DryRun ? "演练（不导出驱动文件）" : "正常备份"));
                if (_opt.NoWaitUsb) _ui.Log("已禁用 U 盘等待（--no-wait-usb）。");
                if (!_isAdmin && !_opt.DryRun)
                {
                    _ui.Log("警告：当前不是管理员权限，驱动导出可能失败。建议右键程序选择“以管理员身份运行”。");
                }

                BackupTarget target = ResolveTarget();
                if (target == null)
                {
                    _ui.Log("备份已取消。");
                    canceled = true;
                    return;
                }

                dest = target.Folder;
                _ui.SetDestination("目标位置：" + dest + "（" + target.Kind + "）");
                _ui.Log("备份方式：" + target.Kind + (string.IsNullOrEmpty(target.Detail) ? "" : "（" + target.Detail + "）"));
                _ui.Log("备份文件夹：" + dest);

                if (!Directory.Exists(dest)) Directory.CreateDirectory(dest);
                CheckTargetSpace(dest);

                // 1) 记录当前驱动库中的驱动包列表
                _ui.SetStatus("正在读取本机已安装的驱动包列表…");
                ProcessResult enumResult = RunTool("pnputil.exe", "/enum-drivers", false);
                if (_ui.IsCancelRequested)
                {
                    _ui.Log("备份已取消。");
                    canceled = true;
                    WriteInterruptedNotice(dest, "用户取消");
                    return;
                }

                string enumText = enumResult.Output.ToString();
                List<PublishedPackage> packages = Util.ParsePublishedPackages(enumText);
                int enumPackages = packages.Count;
                if (enumPackages == 0) enumPackages = Util.CountPublishedPackages(enumText);
                bool enumerationFailed = enumResult.ExitCode != 0;
                string enumerationError = null;
                if (enumerationFailed)
                {
                    string details = enumResult.Errors.ToString().Trim();
                    if (details.Length > 600) details = details.Substring(0, 600) + "…";
                    enumerationError = "pnputil /enum-drivers 退出码 " + enumResult.ExitCode
                        + (string.IsNullOrEmpty(details) ? "" : "：" + details);
                    _ui.Log("读取驱动包列表失败：" + enumerationError);
                    if (enumPackages == 0)
                    {
                        throw new IOException("无法读取本机驱动库，不能确认是否已备份全部驱动。"
                            + "请检查 pnputil 是否可用、程序是否有管理员权限后重试。");
                    }
                    _ui.Log("警告：驱动包枚举结果可能不完整，本次备份将标记为不完整。");
                }
                _ui.Log("系统驱动库中已发布驱动包 " + enumPackages + " 个。");
                if (enumResult.Output.Length > 0)
                {
                    WriteTextFile(Path.Combine(dest, "驱动列表-原始.txt"), enumText, Util.Utf8Bom);
                }

                // 2) 逐个导出驱动包：某个包失败不会影响其余包，但会把备份标记为不完整。
                int exportedPackages = 0;
                int skippedPackages = 0;
                int failedPackages = 0;
                int notAttemptedPackages = 0;
                long totalBytes = 0;
                bool exportFailed = false;
                bool spaceAborted = false;
                List<ExportOutcome> outcomes = new List<ExportOutcome>();
                if (_opt.DryRun)
                {
                    _ui.Log("演练模式：跳过驱动导出，仅生成报告与恢复脚本。");
                }
                else
                {
                    ExportReport report = ExportDrivers(dest, packages);
                    exportedPackages = report.Exported;
                    skippedPackages = report.Skipped;
                    failedPackages = report.Failed;
                    notAttemptedPackages = report.NotAttempted;
                    spaceAborted = report.SpaceAborted;
                    outcomes = report.Outcomes;
                    if (report.Canceled || _ui.IsCancelRequested)
                    {
                        _ui.Log("备份已取消，导出未完成。");
                        canceled = true;
                        WriteInterruptedNotice(dest, "用户取消");
                        return;
                    }

                    totalBytes = Util.DirectorySize(dest);
                    _ui.Log("驱动包导出结束：成功 " + exportedPackages + "，跳过 " + skippedPackages
                        + "，失败 " + failedPackages + "，未尝试 " + notAttemptedPackages
                        + "；占用 " + Util.FormatSize(totalBytes) + "。");

                    if (exportedPackages == 0 && enumPackages > 0)
                    {
                        exportFailed = true;
                        _ui.Log("错误：系统驱动库中存在 " + enumPackages + " 个驱动包，但一个也没有导出成功。");
                        _ui.SetStatus("备份失败：未能导出驱动包");
                    }
                    else if (exportedPackages == 0)
                    {
                        _ui.Log("本机驱动库中没有第三方驱动包，无需导出。");
                    }

                    if (skippedPackages > 0)
                    {
                        _ui.Log("已跳过 " + skippedPackages + " 个系统内置或打印机类驱动包（pnputil 不支持导出），不影响其余驱动。");
                    }
                    if (enumerationFailed)
                    {
                        partial = true;
                        _ui.Log("警告：驱动包枚举不完整，无法确认是否覆盖本机全部驱动包。");
                        _ui.SetStatus("备份不完整，请查看日志");
                    }
                    if (failedPackages > 0 || notAttemptedPackages > 0 || spaceAborted)
                    {
                        partial = true;
                        _ui.Log("警告：本次备份不完整。失败 " + failedPackages + " 个，未尝试 "
                            + notAttemptedPackages + " 个"
                            + (spaceAborted ? "（目标盘空间不足，已提前停止）" : "") + "。");
                        _ui.SetStatus("备份不完整，请查看日志");
                    }
                }

                // 3) 读取全机设备与驱动清单
                _ui.SetStatus("正在读取全机设备驱动清单…");
                string deviceError = null;
                List<DeviceRow> devices = QueryDevices(out deviceError);
                _ui.Log("读取到 " + devices.Count + " 条设备/驱动记录。");
                if (!string.IsNullOrEmpty(deviceError))
                {
                    _ui.Log("读取设备清单失败：" + deviceError);
                }
                if (_ui.IsCancelRequested)
                {
                    _ui.Log("备份已取消。");
                    canceled = true;
                    return;
                }

                // 4) 生成报告、清单与恢复脚本
                _ui.SetStatus("正在生成报告、设备清单和恢复脚本…");
                if (exportFailed) partial = false; // 一个包都没导出时，“失败”优先于“不完整”。
                BackupSummary summary = new BackupSummary();
                summary.Destination = dest;
                summary.TargetKind = target.Kind;
                summary.TargetDetail = target.Detail;
                summary.ExportedPackages = exportedPackages;
                summary.EnumPackages = enumPackages;
                summary.SkippedPackages = skippedPackages;
                summary.FailedPackages = failedPackages;
                summary.NotAttemptedPackages = notAttemptedPackages;
                summary.Partial = partial;
                summary.SpaceAborted = spaceAborted;
                summary.Outcomes = outcomes;
                summary.TotalBytes = totalBytes;
                summary.DeviceCount = devices.Count;
                summary.ThirdPartyDevices = Util.CountThirdParty(devices);
                summary.DryRun = _opt.DryRun;
                summary.ExportFailed = exportFailed;
                summary.EnumerationOk = !enumerationFailed;
                summary.EnumerationError = enumerationError;
                summary.StartedAt = startedAt;
                summary.Elapsed = watch.Elapsed;
                summary.IsAdmin = _isAdmin;
                summary.ComputerName = Environment.MachineName;
                summary.OsDescription = osDescription;
                summary.DeviceError = deviceError;

                int written = WriteArtifacts(dest, summary, devices);
                _ui.Log("已生成报告、设备清单与恢复脚本（" + written + " 个文件）。");
                if (_artifactsCriticalFailed)
                {
                    partial = !exportFailed;
                    _ui.Log("错误：完整性状态文件或完整标记写入失败，本次备份不能视为完整。");
                    _ui.SetStatus("备份不完整：完整性标记写入失败");
                }

                watch.Stop();
                _ui.SetProgressMarquee(false);
                _ui.Log("");
                string finishText = _opt.DryRun ? "演练完成" : (exportFailed ? "备份失败" : (partial ? "备份不完整" : "备份完成"));
                _ui.Log(finishText + "，用时 " + Util.FormatDuration(watch.Elapsed) + "。");
                _ui.Log("备份位置：" + dest);
                if (!_opt.DryRun)
                {
                    _ui.Log("恢复方法：右键“恢复驱动.bat”，选择“以管理员身份运行”。");
                    if (partial || exportFailed)
                    {
                        _ui.Log("注意：此备份不完整，恢复脚本会先要求确认；建议换一个空间足够的磁盘重新备份。");
                    }
                }

                if (exportFailed)
                {
                    success = false;
                    _ui.SetStatus("备份失败：未能导出驱动包");
                    _ui.ShowError("未能导出任何驱动包。\r\n\r\n"
                        + "可能原因：\r\n"
                        + "• 程序没有获得管理员权限（请右键选择“以管理员身份运行”）；\r\n"
                        + "• 目标磁盘空间不足或 U 盘有写保护；\r\n"
                        + "• 系统驱动库无法读取。\r\n\r\n"
                        + "详细信息请查看窗口中的日志。");
                }
                else if (partial)
                {
                    success = false;
                    _ui.SetStatus("备份不完整，请查看日志");
                    _ui.ShowWarning("本次备份不完整：成功导出 " + exportedPackages + " 个，失败 "
                        + failedPackages + " 个，未尝试 " + notAttemptedPackages + " 个。"
                        + (spaceAborted ? "\r\n\r\n目标盘空间不足，程序已提前停止导出。" : "")
                        + "\r\n\r\n请查看备份目录中的“备份不完整.txt”和日志；建议换一个空间足够的磁盘重新备份。");
                }
                else
                {
                    success = true;
                }
            }
            catch (Exception ex)
            {
                _ui.Log("发生错误：" + ex.Message);
                _ui.Log(ex.ToString());
                _ui.SetStatus("备份失败，请查看日志");
                if (!_opt.DryRun && !string.IsNullOrEmpty(dest) && Directory.Exists(dest)
                    && !File.Exists(Path.Combine(dest, "backup-status.json")))
                {
                    try
                    {
                        WriteInterruptedNotice(dest, "程序异常：" + ex.Message);
                    }
                    catch (Exception)
                    {
                    }
                }
                _ui.ShowError("备份过程中发生错误：\r\n" + ex.Message + "\r\n\r\n详细信息请查看窗口中的日志。");
            }
            finally
            {
                watch.Stop();
                if (!string.IsNullOrEmpty(dest) && Directory.Exists(dest))
                {
                    try
                    {
                        File.WriteAllText(Path.Combine(dest, LogFileName), _ui.GetLogText(), Util.Utf8Bom);
                    }
                    catch (Exception)
                    {
                    }
                }
                _ui.Finish(success, partial, dest, canceled);
            }
        }

        private void CheckTargetSpace(string dest)
        {
            long free = Util.GetFreeSpace(dest);
            if (free < 0)
            {
                _ui.Log("无法读取目标盘可用空间，跳过容量预检。");
                return;
            }

            _ui.Log("目标盘可用空间：" + Util.FormatSize(free) + "。");
            long minFree = _opt.DryRun ? (64L * 1024L * 1024L) : Util.MinTargetFreeBytes;
            if (free < minFree)
            {
                throw new IOException("目标盘可用空间不足（" + Util.FormatSize(free)
                    + "），至少需要 " + Util.FormatSize(minFree) + "。请换一个磁盘或清理空间后重试。");
            }
            if (!_opt.DryRun && free < Util.RecommendedTargetFreeBytes)
            {
                _ui.Log("警告：目标盘可用空间不足 " + Util.FormatSize(Util.RecommendedTargetFreeBytes)
                    + "，完整备份可能因空间不足而中断。");
            }
        }

        private void WriteInterruptedNotice(string dest, string reason)
        {
            try
            {
                if (string.IsNullOrEmpty(dest) || !Directory.Exists(dest)) return;
                File.WriteAllText(Path.Combine(dest, "备份不完整.txt"),
                    "此备份未完成，请勿直接用于恢复。\r\n原因：" + reason
                    + "\r\n建议换一个空间足够的磁盘重新运行备份。\r\n", Util.Utf8Bom);
                string flag = Path.Combine(dest, "backup-complete.flag");
                if (File.Exists(flag)) File.Delete(flag);
            }
            catch (Exception)
            {
            }
        }

        // ---------------------------------------------------------------
        //  选择备份目标（U 盘 / 桌面 / 命令行指定）
        // ---------------------------------------------------------------
        private BackupTarget ResolveTarget()
        {
            if (_opt.SelectedTarget != null)
            {
                return ResolveSelectedTarget(_opt.SelectedTarget);
            }

            if (!string.IsNullOrEmpty(_opt.OutDir))
            {
                _ui.SetStatus("正在准备命令行指定的备份目录…");
                string full = Path.GetFullPath(_opt.OutDir);
                _ui.Log("使用命令行指定的备份目录：" + full);
                try
                {
                    Directory.CreateDirectory(full);
                }
                catch (Exception ex)
                {
                    throw new IOException("无法创建指定目录：" + full, ex);
                }

                if (_opt.OutExact)
                {
                    if (Directory.GetFileSystemEntries(full).Length > 0)
                    {
                        throw new IOException("--out-exact 要求目标目录为空，避免与旧备份混在一起：" + full);
                    }
                    ProbeWritable(full);
                    _ui.Log("使用精确输出目录（--out-exact）：" + full);
                    return new BackupTarget { Folder = full, Kind = "指定目录（精确）", Detail = full };
                }

                string folder = CreateBackupFolder(full);
                return new BackupTarget { Folder = folder, Kind = "指定目录", Detail = full };
            }

            return ResolveAutoTarget();
        }

        private BackupTarget ResolveSelectedTarget(TargetOption option)
        {
            _ui.Log("用户选择的目标：" + option.Title + (string.IsNullOrEmpty(option.Root) ? "" : "（" + option.Root + "）"));

            if (option.Kind == "auto")
            {
                return ResolveAutoTarget();
            }

            if (option.Kind == "drive")
            {
                string root = option.Root;
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    throw new IOException("目标磁盘不存在或未就绪：" + root);
                }

                _ui.Log("使用选择的磁盘：" + root);
                string folder = CreateBackupFolder(root);
                return new BackupTarget
                {
                    Folder = folder,
                    Kind = option.IsUsb ? "U 盘" : "固定磁盘",
                    Detail = option.Title
                };
            }

            if (option.Kind == "desktop")
            {
                string desktop = Util.GetDesktopPath(_opt.DesktopDir);
                _ui.Log("使用选择的桌面位置：" + desktop);
                string folder = CreateBackupFolder(desktop);
                return new BackupTarget { Folder = folder, Kind = "桌面", Detail = desktop };
            }

            if (option.Kind == "folder")
            {
                string full = Path.GetFullPath(option.Root);
                try
                {
                    Directory.CreateDirectory(full);
                }
                catch (Exception ex)
                {
                    throw new IOException("无法创建指定文件夹：" + full, ex);
                }
                _ui.Log("使用选择的文件夹：" + full);
                string folder = CreateBackupFolder(full);
                return new BackupTarget { Folder = folder, Kind = "指定文件夹", Detail = full };
            }

            throw new IOException("未知的目标类型：" + option.Kind);
        }

        private BackupTarget ResolveAutoTarget()
        {
            _ui.SetStatus("正在检测 U 盘…");
            UsbDrive usb = DetectUsb();

            if (usb == null && !_opt.NoWaitUsb)
            {
                _ui.SetWaitingForUsb(true);
                string[] baseline = Util.GetDriveRoots();
                bool skipped = false;

                for (int remaining = 10; remaining >= 1; remaining--)
                {
                    if (_ui.IsCancelRequested) return null;
                    if (_ui.IsSkipWaitRequested)
                    {
                        skipped = true;
                        _ui.Log("已跳过等待，将备份到桌面。");
                        break;
                    }

                    _ui.SetStatus("未检测到 U 盘，" + remaining + " 秒后自动备份到桌面（此时插入 U 盘会自动改用 U 盘）");
                    Thread.Sleep(1000);
                    if (_ui.IsCancelRequested) return null;

                    if (remaining > 1 && Util.HasNewDrive(baseline))
                    {
                        baseline = Util.GetDriveRoots();
                        UsbDrive newlyFound = DetectUsb();
                        if (newlyFound != null)
                        {
                            usb = newlyFound;
                            _ui.Log("检测到新接入的 U 盘：" + usb.Root);
                            break;
                        }
                    }
                }

                _ui.SetWaitingForUsb(false);
                if (!skipped && usb == null) usb = DetectUsb();
            }

            if (usb != null)
            {
                _ui.Log("检测到 U 盘：" + usb.Root + "（" + usb.Detail + "）");
                long usbFree = Util.GetFreeSpace(usb.Root);
                long minFree = _opt.DryRun ? (64L * 1024L * 1024L) : Util.MinTargetFreeBytes;
                if (usbFree >= 0 && usbFree < minFree)
                {
                    _ui.Log("U 盘可用空间不足（" + Util.FormatSize(usbFree) + "），改为备份到桌面。");
                }
                else
                {
                    try
                    {
                        string folder = CreateBackupFolder(usb.Root);
                        return new BackupTarget
                        {
                            Folder = folder,
                            Kind = "U 盘",
                            Detail = usb.Root + " " + usb.Detail
                        };
                    }
                    catch (Exception ex)
                    {
                        _ui.Log("U 盘无法写入（" + ex.Message + "），改为备份到桌面。");
                    }
                }
            }

            string desktop = Util.GetDesktopPath(_opt.DesktopDir);
            _ui.Log("未检测到可用 U 盘，改为备份到桌面：" + desktop);
            string desktopFolder = CreateBackupFolder(desktop);
            return new BackupTarget
            {
                Folder = desktopFolder,
                Kind = "桌面",
                Detail = desktop
            };
        }

        // ---------------------------------------------------------------
        //  U 盘检测
        // ---------------------------------------------------------------
        private UsbDrive DetectUsb()
        {
            List<UsbDrive> candidates = new List<UsbDrive>();

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID, Model, InterfaceType FROM Win32_DiskDrive WHERE InterfaceType='USB'"))
                {
                    foreach (ManagementObject disk in searcher.Get())
                    {
                        string model = "";
                        try
                        {
                            model = Util.SafeString(disk["Model"]);
                        }
                        catch (Exception)
                        {
                        }

                        using (disk)
                        {
                            try
                            {
                                foreach (ManagementObject part in disk.GetRelated("Win32_DiskPartition"))
                                {
                                    using (part)
                                    {
                                        foreach (ManagementObject logical in part.GetRelated("Win32_LogicalDisk"))
                                        {
                                            using (logical)
                                            {
                                                string deviceId = "";
                                                try
                                                {
                                                    deviceId = Util.SafeString(logical["DeviceID"]);
                                                }
                                                catch (Exception)
                                                {
                                                }

                                                if (!string.IsNullOrEmpty(deviceId))
                                                {
                                                    AddUsbCandidate(candidates, deviceId + "\\", model, "USB 接口");
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _ui.Log("检测 U 盘时出错：" + ex.Message);
            }

            // 某些读卡器 / U 盘没有 USB 接口的磁盘关联信息，退化为按“可移动磁盘”识别。
            if (candidates.Count == 0)
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType == DriveType.Removable)
                        {
                            AddUsbCandidate(candidates, drive.Name, "", "可移动磁盘");
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            UsbDrive best = null;
            foreach (UsbDrive candidate in candidates)
            {
                if (best == null || candidate.FreeBytes > best.FreeBytes) best = candidate;
            }
            return best;
        }

        private void AddUsbCandidate(List<UsbDrive> list, string root, string model, string source)
        {
            try
            {
                if (string.IsNullOrEmpty(root)) return;
                if (!root.EndsWith("\\")) root = root + "\\";

                string normalized = root.TrimEnd('\\').ToUpperInvariant();
                foreach (UsbDrive existing in list)
                {
                    if (existing.Root.TrimEnd('\\').ToUpperInvariant() == normalized) return;
                }

                // 不要把正在运行系统的盘当作备份目标。
                string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                if (!string.IsNullOrEmpty(systemRoot)
                    && normalized == systemRoot.TrimEnd('\\').ToUpperInvariant())
                {
                    return;
                }

                DriveInfo drive = new DriveInfo(root);
                if (!drive.IsReady) return;
                if (drive.DriveType == DriveType.Network || drive.DriveType == DriveType.CDRom) return;

                long free = drive.AvailableFreeSpace;
                if (free < MinUsbFreeBytes)
                {
                    _ui.Log("忽略 " + root + "：可用空间不足 " + Util.FormatSize(MinUsbFreeBytes)
                        + "（当前 " + Util.FormatSize(free) + "）。");
                    return;
                }

                string volume = "";
                try
                {
                    volume = drive.VolumeLabel;
                }
                catch (Exception)
                {
                }

                string detail = string.IsNullOrEmpty(model) ? source : model;
                if (!string.IsNullOrEmpty(volume) && volume != detail) detail += " / " + volume;
                detail += "，可用 " + Util.FormatSize(free);

                UsbDrive result = new UsbDrive();
                result.Root = root;
                result.FreeBytes = free;
                result.Detail = detail;
                list.Add(result);
            }
            catch (Exception)
            {
                // 无介质、无权限或正在弹出的驱动器直接忽略。
            }
        }

        // ---------------------------------------------------------------
        //  创建带时间戳的备份文件夹
        // ---------------------------------------------------------------
        private string CreateBackupFolder(string root)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                throw new DirectoryNotFoundException("备份根目录不存在：" + root);
            }

            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            string baseName = "驱动备份_" + stamp;
            string candidate = Path.Combine(root, baseName);
            int suffix = 2;
            while (Directory.Exists(candidate))
            {
                candidate = Path.Combine(root, baseName + "_" + suffix.ToString(CultureInfo.InvariantCulture));
                suffix++;
            }

            Directory.CreateDirectory(candidate);

            // 实际写入一个临时文件，确认目标目录可写（部分 U 盘有写保护）。
            try
            {
                ProbeWritable(candidate);
            }
            catch (Exception)
            {
                TryDeleteDirectory(candidate);
                throw;
            }
            return candidate;
        }

        private void ProbeWritable(string folder)
        {
            string probe = Path.Combine(folder, ".write-test");
            try
            {
                File.WriteAllText(probe, "ok");
            }
            catch (Exception ex)
            {
                throw new IOException("目标目录不可写：" + folder + "：" + ex.Message, ex);
            }
            finally
            {
                try
                {
                    if (File.Exists(probe)) File.Delete(probe);
                }
                catch (Exception)
                {
                }
            }
        }

        // ---------------------------------------------------------------
        //  导出驱动
        // ---------------------------------------------------------------
        private ExportReport ExportDrivers(string dest, List<PublishedPackage> packages)
        {
            ExportReport report = new ExportReport();
            report.Expected = packages.Count;

            _ui.SetProgressMarquee(false);
            _ui.SetProgressValue(0);
            _ui.SetStatus("正在逐个导出驱动包（共 " + packages.Count + " 个）…");
            _ui.Log("开始逐个导出驱动包，共 " + packages.Count + " 个。");

            int processed = 0;
            for (int i = 0; i < packages.Count; i++)
            {
                if (_ui.IsCancelRequested)
                {
                    report.Canceled = true;
                    break;
                }

                long free = Util.GetFreeSpace(dest);
                if (free >= 0 && free < Util.MinTargetFreeBytes)
                {
                    report.SpaceAborted = true;
                    _ui.Log("目标盘剩余空间不足 " + Util.FormatSize(Util.MinTargetFreeBytes)
                        + "（当前 " + Util.FormatSize(free) + "），停止导出。");
                    break;
                }

                PublishedPackage package = packages[i];
                _ui.SetStatus("正在导出 " + (i + 1) + "/" + packages.Count + "：" + PackageLabel(package));
                _ui.SetProgressValue(packages.Count == 0 ? 100 : (i * 100) / packages.Count);

                // pnputil 导出单个包时会把文件直接摊到目标目录，不会自动建包目录。
                // 因此每个包必须用独立子目录，避免同名 INF/文件互相覆盖。
                string packageDir = Path.Combine(dest, PackageFolderName(i, package));
                ExportOutcome outcome = new ExportOutcome();
                outcome.PublishedName = package.PublishedName;
                outcome.OriginalName = package.OriginalName;

                try
                {
                    Directory.CreateDirectory(packageDir);
                }
                catch (Exception ex)
                {
                    report.Failed++;
                    outcome.Status = "failed";
                    outcome.Message = "无法创建驱动包目录：" + ex.Message;
                    _ui.Log("失败 " + (i + 1) + "/" + packages.Count + "：" + PackageLabel(package)
                        + "（无法创建包目录：" + ex.Message + "）");
                    report.Outcomes.Add(outcome);
                    processed++;
                    continue;
                }

                ProcessResult pnp = RunTool("pnputil.exe",
                    "/export-driver \"" + package.PublishedName + "\" \"" + packageDir + "\"", false);
                bool exported = pnp.ExitCode == 0 && Util.CountFiles(packageDir, "*.inf", true) > 0;

                if (exported)
                {
                    report.Exported++;
                    outcome.Status = "exported";
                    outcome.Message = "已导出";
                    _ui.Log("已导出 " + (i + 1) + "/" + packages.Count + "：" + PackageLabel(package));
                }
                else if (IsKnownNonExportable(package))
                {
                    report.Skipped++;
                    outcome.Status = "skipped";
                    outcome.Message = "系统内置/打印机类驱动包，pnputil 不支持导出";
                    TryDeleteDirectory(packageDir);
                    _ui.Log("跳过 " + (i + 1) + "/" + packages.Count + "：" + PackageLabel(package)
                        + "（系统内置/打印机类，不影响恢复）");
                }
                else
                {
                    report.Failed++;
                    outcome.Status = "failed";
                    outcome.Message = "pnputil 退出码 " + pnp.ExitCode + "，未生成 INF";
                    TryDeleteDirectory(packageDir);
                    _ui.Log("失败 " + (i + 1) + "/" + packages.Count + "：" + PackageLabel(package)
                        + "（退出码 " + pnp.ExitCode + "）");
                    LogTail("pnputil", pnp.Output.ToString(), 4);
                    LogTail("pnputil 错误", pnp.Errors.ToString(), 2);
                }
                report.Outcomes.Add(outcome);
                processed++;

                if (_ui.IsCancelRequested)
                {
                    report.Canceled = true;
                    break;
                }
            }

            int remaining = packages.Count - processed;
            if (remaining > 0)
            {
                report.NotAttempted = remaining;
                string reason = report.SpaceAborted ? "目标盘空间不足，未尝试导出"
                    : (report.Canceled ? "用户取消，未尝试导出" : "未尝试导出");
                for (int i = processed; i < packages.Count; i++)
                {
                    ExportOutcome outcome = new ExportOutcome();
                    outcome.PublishedName = packages[i].PublishedName;
                    outcome.OriginalName = packages[i].OriginalName;
                    outcome.Status = "not-attempted";
                    outcome.Message = reason;
                    report.Outcomes.Add(outcome);
                }
            }

            report.Bytes = Util.DirectorySize(dest);
            _ui.SetProgressValue(100);
            _ui.SetProgressMarquee(false);
            return report;
        }

        private string PackageLabel(PublishedPackage package)
        {
            if (package == null) return "";
            if (string.IsNullOrEmpty(package.OriginalName)) return package.PublishedName;
            return package.PublishedName + "（" + package.OriginalName + "）";
        }

        private string PackageFolderName(int index, PublishedPackage package)
        {
            string name = package != null && !string.IsNullOrEmpty(package.PublishedName)
                ? package.PublishedName : "package";
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            return "pkg-" + (index + 1).ToString("D3", CultureInfo.InvariantCulture) + "-" + name;
        }

        private void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch (Exception)
            {
            }
        }

        private bool IsKnownNonExportable(PublishedPackage package)
        {
            if (package == null) return false;
            if (string.Equals(package.OriginalName, "ntprint.inf", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            bool microsoft = package.Provider != null
                && package.Provider.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0;
            bool printer = package.ClassName != null
                && (package.ClassName.IndexOf("Printer", StringComparison.OrdinalIgnoreCase) >= 0
                    || package.ClassName.IndexOf("打印", StringComparison.OrdinalIgnoreCase) >= 0);
            return microsoft && printer;
        }

        private void LogTail(string label, string text, int maxLines)
        {
            if (string.IsNullOrEmpty(text)) return;
            string[] lines = text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            int start = Math.Max(0, lines.Length - maxLines);
            _ui.Log(label + " 输出（末尾 " + (lines.Length - start) + " 行）：");
            for (int i = start; i < lines.Length; i++)
            {
                _ui.Log("    " + lines[i]);
            }
        }

        // ---------------------------------------------------------------
        //  运行外部命令（实时输出）
        // ---------------------------------------------------------------
        private ProcessResult RunTool(string exe, string arguments, bool echoOutput)
        {
            ProcessResult result = new ProcessResult();
            ProcessStartInfo psi = new ProcessStartInfo(exe, arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.Default;
            psi.StandardErrorEncoding = Encoding.Default;
            psi.WorkingDirectory = Path.GetTempPath();

            using (Process process = new Process())
            {
                process.StartInfo = psi;

                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (result)
                    {
                        result.Output.AppendLine(e.Data);
                    }
                    if (echoOutput) _ui.Log("    " + e.Data);
                };

                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (result)
                    {
                        result.Errors.AppendLine(e.Data);
                    }
                    if (echoOutput) _ui.Log("! " + e.Data);
                };

                try
                {
                    process.Start();
                    _ui.SetActiveProcess(process);
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    process.WaitForExit();
                    result.ExitCode = process.ExitCode;
                }
                catch (Exception ex)
                {
                    result.ExitCode = -1;
                    _ui.Log("无法启动 " + exe + "：" + ex.Message);
                }
                finally
                {
                    _ui.SetActiveProcess(null);
                }
            }

            return result;
        }

        // ---------------------------------------------------------------
        //  读取设备清单
        // ---------------------------------------------------------------
        private List<DeviceRow> QueryDevices(out string error)
        {
            error = null;
            List<DeviceRow> rows = new List<DeviceRow>();
            Dictionary<string, string> friendlyNames = QueryFriendlyNames();

            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceName, DeviceID, DriverVersion, DriverDate, DriverProviderName, "
                    + "InfName, DeviceClass, IsSigned, Signer FROM Win32_PnPSignedDriver"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        using (mo)
                        {
                            DeviceRow row = new DeviceRow();
                            row.Name = Util.SafeString(mo["DeviceName"]);
                            row.Class = Util.SafeString(mo["DeviceClass"]);
                            row.Provider = Util.SafeString(mo["DriverProviderName"]);
                            row.Version = Util.SafeString(mo["DriverVersion"]);
                            row.Date = Util.FormatWmiDate(mo["DriverDate"]);
                            row.InfName = Util.SafeString(mo["InfName"]);
                            row.Signed = Util.FormatBool(mo["IsSigned"]);
                            row.Signer = Util.SafeString(mo["Signer"]);
                            row.DeviceId = Util.SafeString(mo["DeviceID"]);
                            row.ThirdParty = row.InfName.StartsWith("oem", StringComparison.OrdinalIgnoreCase);
                            rows.Add(row);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            // Win32_PnPSignedDriver 对部分设备（打印队列、软件设备）没有 DeviceName，
            // 用 Win32_PnPEntity 的友好名称补齐，方便在清单中辨认。
            foreach (DeviceRow row in rows)
            {
                if (string.IsNullOrEmpty(row.Name))
                {
                    string friendly;
                    if (friendlyNames.TryGetValue(row.DeviceId, out friendly) && !string.IsNullOrEmpty(friendly))
                    {
                        row.Name = friendly;
                    }
                }
                if (string.IsNullOrEmpty(row.Name))
                {
                    row.Name = row.DeviceId;
                }
                if (string.IsNullOrEmpty(row.Name))
                {
                    row.Name = "未知设备";
                }
            }

            rows.Sort(delegate(DeviceRow a, DeviceRow b)
            {
                int result = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
                if (result != 0) return result;
                return string.Compare(a.DeviceId, b.DeviceId, StringComparison.CurrentCultureIgnoreCase);
            });
            return rows;
        }

        private Dictionary<string, string> QueryFriendlyNames()
        {
            Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID, Name FROM Win32_PnPEntity"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        using (mo)
                        {
                            string deviceId = Util.SafeString(mo["DeviceID"]);
                            string name = Util.SafeString(mo["Name"]);
                            if (!string.IsNullOrEmpty(deviceId) && !string.IsNullOrEmpty(name))
                            {
                                names[deviceId] = name;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return names;
        }

        private string GetOsDescription()
        {
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT Caption, Version FROM Win32_OperatingSystem"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        using (mo)
                        {
                            string caption = Util.SafeString(mo["Caption"]);
                            string version = Util.SafeString(mo["Version"]);
                            if (!string.IsNullOrEmpty(caption))
                            {
                                return caption + "（" + version + "，"
                                    + (Environment.Is64BitOperatingSystem ? "64 位" : "32 位") + "）";
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return Environment.OSVersion.VersionString + "（"
                + (Environment.Is64BitOperatingSystem ? "64 位" : "32 位") + "）";
        }

        // ---------------------------------------------------------------
        //  生成说明、CSV、HTML 与恢复脚本
        // ---------------------------------------------------------------
        private int WriteArtifacts(string dest, BackupSummary summary, List<DeviceRow> devices)
        {
            int written = 0;
            _artifactsCriticalFailed = false;

            if (WriteTextFile(Path.Combine(dest, "备份说明.txt"), BuildReadme(summary), Util.Utf8Bom)) written++;
            if (WriteTextFile(Path.Combine(dest, "设备驱动清单.csv"), BuildCsv(devices), Util.Utf8Bom)) written++;
            if (WriteTextFile(Path.Combine(dest, "驱动备份报告.html"), BuildHtml(summary, devices), Util.Utf8Bom)) written++;
            if (WriteTextFile(Path.Combine(dest, "恢复驱动.bat"), BuildRestoreBat(), Encoding.ASCII)) written++;
            if (WriteTextFile(Path.Combine(dest, "恢复驱动.ps1"), BuildRestorePs1(), Util.Utf8Bom)) written++;

            string statusPath = Path.Combine(dest, "backup-status.json");
            string flagPath = Path.Combine(dest, "backup-complete.flag");
            string noticePath = Path.Combine(dest, "备份不完整.txt");
            bool complete = !summary.DryRun && !summary.ExportFailed && !summary.Partial;

            if (complete)
            {
                // 先写标记，再写状态；任一失败都不能留下“完整”的假象。
                if (!WriteTextFile(flagPath, BuildCompleteMarker(summary), Util.Utf8Bom))
                {
                    _artifactsCriticalFailed = true;
                    WriteInterruptedNotice(dest, "无法写入完整备份标记");
                    return written;
                }
                written++;

                if (!WriteTextFile(statusPath, BuildStatusJson(summary), Util.Utf8Bom))
                {
                    _artifactsCriticalFailed = true;
                    TryDeleteFile(flagPath);
                    TryDeleteFile(statusPath);
                    WriteInterruptedNotice(dest, "无法写入 backup-status.json");
                    return written;
                }
                written++;

                TryDeleteFile(noticePath);
            }
            else
            {
                if (!WriteTextFile(statusPath, BuildStatusJson(summary), Util.Utf8Bom))
                {
                    _artifactsCriticalFailed = true;
                    TryDeleteFile(statusPath);
                }
                else
                {
                    written++;
                }

                if (!summary.DryRun)
                {
                    WriteInterruptedNotice(dest, summary.ExportFailed
                        ? "未能导出任何驱动包"
                        : (summary.SpaceAborted ? "目标盘空间不足，导出被提前停止"
                            : "部分驱动包导出失败或未尝试"));
                }
            }

            return written;
        }

        private void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
            }
        }

        private string BuildStatusJson(BackupSummary summary)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"tool\": \"驱动备份工具\",");
            sb.AppendLine("  \"version\": \"" + Util.JsonEscape(Program.Version) + "\",");
            sb.AppendLine("  \"createdAt\": \"" + summary.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\",");
            sb.AppendLine("  \"computerName\": \"" + Util.JsonEscape(summary.ComputerName) + "\",");
            sb.AppendLine("  \"os\": \"" + Util.JsonEscape(summary.OsDescription) + "\",");
            sb.AppendLine("  \"destination\": \"" + Util.JsonEscape(summary.Destination) + "\",");
            sb.AppendLine("  \"targetKind\": \"" + Util.JsonEscape(summary.TargetKind) + "\",");
            sb.AppendLine("  \"dryRun\": " + (summary.DryRun ? "true" : "false") + ",");
            sb.AppendLine("  \"isAdmin\": " + (summary.IsAdmin ? "true" : "false") + ",");
            sb.AppendLine("  \"enumPackages\": " + summary.EnumPackages.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"enumerationOk\": " + (summary.EnumerationOk ? "true" : "false") + ",");
            sb.AppendLine("  \"enumerationError\": \"" + Util.JsonEscape(summary.EnumerationError ?? "") + "\",");
            sb.AppendLine("  \"exportedPackages\": " + summary.ExportedPackages.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"skippedPackages\": " + summary.SkippedPackages.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"failedPackages\": " + summary.FailedPackages.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"notAttemptedPackages\": " + summary.NotAttemptedPackages.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"complete\": " + ((!summary.DryRun && !summary.ExportFailed && !summary.Partial) ? "true" : "false") + ",");
            sb.AppendLine("  \"partial\": " + (summary.Partial ? "true" : "false") + ",");
            sb.AppendLine("  \"exportFailed\": " + (summary.ExportFailed ? "true" : "false") + ",");
            sb.AppendLine("  \"spaceAborted\": " + (summary.SpaceAborted ? "true" : "false") + ",");
            sb.AppendLine("  \"totalBytes\": " + summary.TotalBytes.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"deviceCount\": " + summary.DeviceCount.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"thirdPartyDevices\": " + summary.ThirdPartyDevices.ToString(CultureInfo.InvariantCulture) + ",");
            sb.AppendLine("  \"packages\": [");
            for (int i = 0; i < summary.Outcomes.Count; i++)
            {
                ExportOutcome outcome = summary.Outcomes[i];
                sb.Append("    { \"publishedName\": \"" + Util.JsonEscape(outcome.PublishedName)
                    + "\", \"originalName\": \"" + Util.JsonEscape(outcome.OriginalName)
                    + "\", \"status\": \"" + Util.JsonEscape(outcome.Status)
                    + "\", \"message\": \"" + Util.JsonEscape(outcome.Message) + "\" }");
                if (i < summary.Outcomes.Count - 1) sb.Append(",");
                sb.AppendLine();
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private string BuildCompleteMarker(BackupSummary summary)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("驱动备份完整性标记");
            sb.AppendLine("generatedAt=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("version=" + Program.Version);
            sb.AppendLine("exportedPackages=" + summary.ExportedPackages.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("enumPackages=" + summary.EnumPackages.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("skippedPackages=" + summary.SkippedPackages.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("totalBytes=" + summary.TotalBytes.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private bool WriteTextFile(string path, string content, Encoding encoding)
        {
            try
            {
                File.WriteAllText(path, content, encoding);
                return true;
            }
            catch (Exception ex)
            {
                _ui.Log("写入文件失败：" + Path.GetFileName(path) + "：" + ex.Message);
                return false;
            }
        }

        private string BuildReadme(BackupSummary summary)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("驱动备份说明");
            sb.AppendLine("============================================================");
            sb.AppendLine("备份时间：" + summary.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("计算机名：" + summary.ComputerName);
            sb.AppendLine("操作系统：" + summary.OsDescription);
            sb.AppendLine("备份方式：" + summary.TargetKind + (string.IsNullOrEmpty(summary.TargetDetail) ? "" : "（" + summary.TargetDetail + "）"));
            sb.AppendLine("备份目录：" + summary.Destination);
            sb.AppendLine("导出驱动包：" + summary.ExportedPackages + " 个（系统驱动库记录 " + summary.EnumPackages
                + " 个；跳过 " + summary.SkippedPackages + " 个；失败 " + summary.FailedPackages
                + " 个；未尝试 " + summary.NotAttemptedPackages + " 个）");
            sb.AppendLine("备份结果：" + GetResultText(summary));
            sb.AppendLine("完整性：" + (summary.DryRun ? "演练，无完整备份标记"
                : (summary.Partial || summary.ExportFailed
                    ? "不完整（存在失败/未尝试/空间不足的驱动包）"
                    : "完整（已写入 backup-complete.flag）")));
            if (!summary.EnumerationOk)
            {
                sb.AppendLine("警告：读取驱动库时枚举失败，无法确认是否覆盖全部驱动包。"
                    + (string.IsNullOrEmpty(summary.EnumerationError) ? "" : "（" + summary.EnumerationError + "）"));
            }
            sb.AppendLine("占用空间：" + Util.FormatSize(summary.TotalBytes));
            sb.AppendLine("备份模式：" + (summary.DryRun ? "演练模式（未实际导出驱动）"
                : (summary.Partial || summary.ExportFailed ? "不完整备份" : "完整备份")));
            sb.AppendLine("管理员权限：" + (summary.IsAdmin ? "是" : "否（可能无法导出部分驱动）"));
            sb.AppendLine();
            sb.AppendLine("本目录内容");
            sb.AppendLine("------------------------------------------------------------");
            sb.AppendLine("*.inf / *.sys / *.cat   从本机驱动库导出的第三方驱动包（通常每个驱动一个子目录）");
            sb.AppendLine("驱动备份报告.html       可视化报告：导出结果与全机设备驱动清单");
            sb.AppendLine("设备驱动清单.csv        可用 Excel 打开的完整设备 / 驱动清单");
            sb.AppendLine("驱动列表-原始.txt       pnputil /enum-drivers 的原始输出");
            sb.AppendLine("恢复驱动.bat            右键“以管理员身份运行”，重新安装本目录内的全部驱动");
            sb.AppendLine("恢复驱动.ps1            PowerShell 版本的恢复脚本");
            sb.AppendLine("备份日志.txt            本次备份的完整运行日志");
            sb.AppendLine("backup-status.json      机器可读的备份结果（是否完整、每个包的导出状态）");
            sb.AppendLine("backup-complete.flag    完整备份标记；恢复脚本会检查它");
            sb.AppendLine("备份不完整.txt          仅在不完整/失败时出现，说明缺失原因");
            sb.AppendLine();
            sb.AppendLine("恢复驱动的方法");
            sb.AppendLine("------------------------------------------------------------");
            if (!summary.DryRun && (summary.Partial || summary.ExportFailed))
            {
                sb.AppendLine("警告：本备份不完整，恢复脚本会先要求确认。建议换一个空间足够的磁盘重新备份后再恢复。");
                sb.AppendLine();
            }
            sb.AppendLine("方法一（推荐）：右键“恢复驱动.bat”，选择“以管理员身份运行”，等待完成后重启计算机。");
            sb.AppendLine("方法二：打开“开始菜单 → Windows PowerShell（管理员）”，执行：");
            sb.AppendLine("    pnputil /add-driver \"" + summary.Destination + "\\*.inf\" /subdirs /install");
            sb.AppendLine("方法三：设备管理器 → 右键目标设备 → 更新驱动程序 → 浏览计算机查找 →");
            sb.AppendLine("    选择本目录，并勾选“包括子文件夹”。");
            sb.AppendLine();
            sb.AppendLine("说明与注意");
            sb.AppendLine("------------------------------------------------------------");
            sb.AppendLine("1. 本工具备份的是第三方（OEM）驱动包。Windows 自带的内置驱动不在备份范围内，");
            sb.AppendLine("   重装系统后系统会自动安装这些内置驱动，再用本目录恢复第三方驱动即可。");
            sb.AppendLine("2. 恢复驱动需要管理员权限；部分设备需要重启后才会生效。");
            sb.AppendLine("3. 如果某个设备恢复后仍工作不正常，可在设备管理器中手动指定本目录下的驱动。");
            sb.AppendLine("4. 建议将整个备份目录复制一份到其他位置保存，防止 U 盘损坏导致备份丢失。");
            sb.AppendLine("5. 目录名中的时间戳为备份开始时间，便于区分多次备份。");
            if (!string.IsNullOrEmpty(summary.DeviceError))
            {
                sb.AppendLine();
                sb.AppendLine("注意：读取设备清单时出现错误：" + summary.DeviceError);
            }
            sb.AppendLine();
            sb.AppendLine("由 驱动备份工具 v" + Program.Version + " 生成");
            return sb.ToString();
        }

        private string GetResultText(BackupSummary summary)
        {
            if (summary.ExportFailed) return "失败（未能导出任何驱动包）";
            if (summary.DryRun) return "演练（未实际导出）";
            if (summary.Partial)
            {
                return "不完整（成功 " + summary.ExportedPackages + "，失败 " + summary.FailedPackages
                    + "，未尝试 " + summary.NotAttemptedPackages + "）";
            }
            return "成功";
        }

        private string BuildCsv(List<DeviceRow> devices)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("序号,设备名称,设备类,驱动提供商,驱动版本,驱动日期,INF 文件名,第三方驱动,数字签名,签名者,设备 ID");
            int index = 0;
            foreach (DeviceRow device in devices)
            {
                index++;
                sb.AppendLine(Util.CsvLine(new string[]
                {
                    index.ToString(CultureInfo.InvariantCulture),
                    device.Name,
                    device.Class,
                    device.Provider,
                    device.Version,
                    device.Date,
                    device.InfName,
                    device.ThirdParty ? "是" : "否",
                    device.Signed,
                    device.Signer,
                    device.DeviceId
                }));
            }
            return sb.ToString();
        }

        private string BuildHtml(BackupSummary summary, List<DeviceRow> devices)
        {
            StringBuilder h = new StringBuilder();
            h.AppendLine("<!DOCTYPE html>");
            h.AppendLine("<html lang=\"zh-CN\">");
            h.AppendLine("<head>");
            h.AppendLine("<meta charset=\"utf-8\" />");
            h.AppendLine("<title>驱动备份报告 - " + Util.HtmlEscape(summary.ComputerName) + "</title>");
            h.AppendLine("<style>");
            h.AppendLine("body{margin:26px;font-family:\"Microsoft YaHei\",\"Segoe UI\",Arial,sans-serif;color:#1d2733;background:#fff;}");
            h.AppendLine("h1{font-size:22px;color:#1c355c;border-bottom:2px solid #2d6cdf;padding-bottom:10px;}");
            h.AppendLine("h2{font-size:16px;margin-top:28px;color:#1c355c;}");
            h.AppendLine("table{border-collapse:collapse;width:100%;font-size:12px;}");
            h.AppendLine("th,td{border:1px solid #d9dee8;padding:5px 8px;text-align:left;vertical-align:top;}");
            h.AppendLine("th{background:#f0f4fa;}");
            h.AppendLine("tr:nth-child(even) td{background:#fbfcfe;}");
            h.AppendLine(".meta td{border:none;padding:3px 8px;}");
            h.AppendLine(".badge{display:inline-block;padding:1px 6px;border-radius:3px;background:#e8f1ff;color:#24599c;font-size:11px;}");
            h.AppendLine(".note{background:#fff8e6;border-left:4px solid #f0ad4e;padding:8px 12px;margin:12px 0;font-size:12px;}");
            h.AppendLine(".foot{margin-top:30px;color:#8a94a6;font-size:11px;}");
            h.AppendLine("</style>");
            h.AppendLine("</head>");
            h.AppendLine("<body>");
            h.AppendLine("<h1>驱动备份报告</h1>");

            if (summary.DryRun)
            {
                h.AppendLine("<div class=\"note\">本次为演练模式（--dry-run），没有实际导出驱动文件，报告仅用于验证流程。</div>");
            }
            else if (summary.ExportFailed)
            {
                h.AppendLine("<div class=\"note\">本次备份失败：系统驱动库中存在驱动包，但一个也没有导出成功。"
                    + "请检查管理员权限、目标磁盘空间与写保护。</div>");
            }
            else if (summary.Partial)
            {
                h.AppendLine("<div class=\"note\">本次备份<strong>不完整</strong>：成功 " + summary.ExportedPackages
                    + " 个，失败 " + summary.FailedPackages + " 个，未尝试 " + summary.NotAttemptedPackages
                    + " 个" + (summary.SpaceAborted ? "（目标盘空间不足，已提前停止）" : "")
                    + "。请查看“备份不完整.txt”和日志，换一个空间足够的磁盘重新备份。</div>");
            }
            else if (summary.ExportedPackages == 0)
            {
                h.AppendLine("<div class=\"note\">本机驱动库中没有第三方驱动包，因此没有可导出的内容。</div>");
            }

            h.AppendLine("<table class=\"meta\">");
            AppendMetaRow(h, "备份时间", summary.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            AppendMetaRow(h, "计算机名", summary.ComputerName);
            AppendMetaRow(h, "操作系统", summary.OsDescription);
            AppendMetaRow(h, "备份方式", summary.TargetKind);
            AppendMetaRow(h, "备份目录", summary.Destination);
            AppendMetaRow(h, "导出驱动包", summary.ExportedPackages + " 个（记录 " + summary.EnumPackages
                + "；跳过 " + summary.SkippedPackages + "；失败 " + summary.FailedPackages
                + "；未尝试 " + summary.NotAttemptedPackages + "）");
            AppendMetaRow(h, "完整性", summary.DryRun ? "演练，无完整备份标记"
                : (summary.Partial || summary.ExportFailed ? "不完整" : "完整"));
            AppendMetaRow(h, "占用空间", Util.FormatSize(summary.TotalBytes));
            AppendMetaRow(h, "设备记录", summary.DeviceCount + " 条（其中第三方驱动设备 " + summary.ThirdPartyDevices + " 条）");
            AppendMetaRow(h, "管理员权限", summary.IsAdmin ? "是" : "否");
            AppendMetaRow(h, "备份用时", Util.FormatDuration(summary.Elapsed));
            h.AppendLine("</table>");

            if (!summary.EnumerationOk)
            {
                h.AppendLine("<div class=\"note\">读取驱动库时枚举失败，无法确认是否覆盖全部驱动包。"
                    + (string.IsNullOrEmpty(summary.EnumerationError) ? ""
                        : "详情：" + Util.HtmlEscape(summary.EnumerationError)) + "</div>");
            }
            if (!summary.DryRun && summary.SkippedPackages > 0)
            {
                h.AppendLine("<div class=\"note\">有 " + summary.SkippedPackages
                    + " 个系统内置或打印机类驱动包被 pnputil 跳过，不影响其余驱动的恢复。</div>");
            }
            if (!summary.DryRun && (summary.FailedPackages > 0 || summary.NotAttemptedPackages > 0))
            {
                h.AppendLine("<div class=\"note\">有 " + summary.FailedPackages + " 个包导出失败、"
                    + summary.NotAttemptedPackages + " 个包未尝试导出。可查看下方的失败列表，或重新运行备份。</div>");
            }

            if (!string.IsNullOrEmpty(summary.DeviceError))
            {
                h.AppendLine("<div class=\"note\">读取设备清单时出现错误：" + Util.HtmlEscape(summary.DeviceError) + "</div>");
            }

            if (!summary.DryRun)
            {
                bool hasProblem = false;
                foreach (ExportOutcome outcome in summary.Outcomes)
                {
                    if (outcome.Status == "failed" || outcome.Status == "not-attempted")
                    {
                        hasProblem = true;
                        break;
                    }
                }
                if (hasProblem)
                {
                    h.AppendLine("<h2>未导出的驱动包</h2>");
                    h.AppendLine("<table><thead><tr><th>发布名称</th><th>原始 INF</th><th>状态</th><th>说明</th></tr></thead><tbody>");
                    foreach (ExportOutcome outcome in summary.Outcomes)
                    {
                        if (outcome.Status != "failed" && outcome.Status != "not-attempted") continue;
                        h.AppendLine("<tr><td>" + Util.HtmlEscape(outcome.PublishedName) + "</td><td>"
                            + Util.HtmlEscape(outcome.OriginalName) + "</td><td>"
                            + Util.HtmlEscape(outcome.Status) + "</td><td>"
                            + Util.HtmlEscape(outcome.Message) + "</td></tr>");
                    }
                    h.AppendLine("</tbody></table>");
                }
            }

            h.AppendLine("<h2>已导出的驱动包</h2>");
            List<PackageInfo> packages = Util.GetPackages(summary.Destination);
            if (packages.Count == 0)
            {
                h.AppendLine("<p>无导出内容。</p>");
            }
            else
            {
                h.AppendLine("<table><thead><tr><th>#</th><th>驱动包目录</th><th>INF 文件</th><th>文件数</th><th>大小</th></tr></thead><tbody>");
                int i = 0;
                foreach (PackageInfo package in packages)
                {
                    i++;
                    h.AppendLine("<tr><td>" + i.ToString(CultureInfo.InvariantCulture) + "</td><td>"
                        + Util.HtmlEscape(package.Name) + "</td><td>"
                        + Util.HtmlEscape(package.InfName) + "</td><td>"
                        + package.FileCount.ToString(CultureInfo.InvariantCulture) + "</td><td>"
                        + Util.HtmlEscape(Util.FormatSize(package.Bytes)) + "</td></tr>");
                }
                h.AppendLine("</tbody></table>");
            }

            h.AppendLine("<h2>全机设备驱动清单</h2>");
            if (devices.Count == 0)
            {
                h.AppendLine("<p>没有读取到设备记录。</p>");
            }
            else
            {
                h.AppendLine("<table><thead><tr><th>#</th><th>设备名称</th><th>设备类</th><th>驱动提供商</th>"
                    + "<th>驱动版本</th><th>驱动日期</th><th>INF 文件</th><th>类型</th></tr></thead><tbody>");
                int i = 0;
                foreach (DeviceRow device in devices)
                {
                    i++;
                    h.AppendLine("<tr><td>" + i.ToString(CultureInfo.InvariantCulture) + "</td><td>"
                        + Util.HtmlEscape(device.Name) + "</td><td>"
                        + Util.HtmlEscape(device.Class) + "</td><td>"
                        + Util.HtmlEscape(device.Provider) + "</td><td>"
                        + Util.HtmlEscape(device.Version) + "</td><td>"
                        + Util.HtmlEscape(device.Date) + "</td><td>"
                        + Util.HtmlEscape(device.InfName) + "</td><td>"
                        + (device.ThirdParty ? "<span class=\"badge\">第三方</span>" : "内置")
                        + "</td></tr>");
                }
                h.AppendLine("</tbody></table>");
            }

            h.AppendLine("<div class=\"foot\">由 驱动备份工具 v" + Program.Version + " 生成 · "
                + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "</div>");
            h.AppendLine("</body>");
            h.AppendLine("</html>");
            return h.ToString();
        }

        private void AppendMetaRow(StringBuilder html, string key, string value)
        {
            html.AppendLine("<tr><td style=\"width:110px;color:#5d6b80;\">" + Util.HtmlEscape(key)
                + "</td><td>" + Util.HtmlEscape(value) + "</td></tr>");
        }

        private string BuildRestoreBat()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("setlocal");
            sb.AppendLine("title Restore Drivers");
            sb.AppendLine("fltmc >nul 2>&1");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("    echo Requesting administrator privileges...");
            sb.AppendLine("    powershell -NoProfile -ExecutionPolicy Bypass -Command \"Start-Process -FilePath '%~f0' -Verb RunAs\"");
            sb.AppendLine("    exit /b");
            sb.AppendLine(")");
            sb.AppendLine("cd /d \"%~dp0\"");
            sb.AppendLine("echo ============================================================");
            sb.AppendLine("echo  Restoring drivers from this folder. Please wait...");
            sb.AppendLine("echo ============================================================");
            sb.AppendLine("if not exist \"backup-status.json\" goto checkflag");
            sb.AppendLine("powershell -NoProfile -ExecutionPolicy Bypass -Command \"$s=Get-Content -Raw -LiteralPath 'backup-status.json' | ConvertFrom-Json; if ($s.complete -eq $true) { exit 0 } else { exit 1 }\"");
            sb.AppendLine("if errorlevel 1 goto warn");
            sb.AppendLine("goto ready");
            sb.AppendLine(":checkflag");
            sb.AppendLine("if not exist \"backup-complete.flag\" goto warn");
            sb.AppendLine("goto ready");
            sb.AppendLine(":warn");
            sb.AppendLine("echo WARNING: this backup is incomplete or has no completeness marker.");
            sb.AppendLine("echo Restoring may leave some devices without drivers.");
            sb.AppendLine("set /p ANSWER=Type YES to continue, or press Enter to cancel: ");
            sb.AppendLine("if /I not \"%ANSWER%\"==\"YES\" (");
            sb.AppendLine("    echo Canceled.");
            sb.AppendLine("    pause");
            sb.AppendLine("    exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine(":ready");
            sb.AppendLine("echo.");
            sb.AppendLine("where pnputil >nul 2>&1");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("    echo pnputil.exe was not found. This Windows version is not supported.");
            sb.AppendLine("    pause");
            sb.AppendLine("    exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine("pnputil /add-driver \"%~dp0*.inf\" /subdirs /install");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("    echo Some drivers could not be installed. Check the messages above.");
            sb.AppendLine("    pause");
            sb.AppendLine("    exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine("echo.");
            sb.AppendLine("echo Finished. Please restart your computer.");
            sb.AppendLine("pause");
            sb.AppendLine("exit /b 0");
            return sb.ToString();
        }

        private string BuildRestorePs1()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 驱动恢复脚本（由驱动备份工具生成）");
            sb.AppendLine("# 推荐用法：右键同目录下的“恢复驱动.bat”，选择“以管理员身份运行”。");
            sb.AppendLine();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine();
            sb.AppendLine("$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)");
            sb.AppendLine("if (-not $isAdmin) {");
            sb.AppendLine("    Write-Host '需要管理员权限，正在请求提升…' -ForegroundColor Yellow");
            sb.AppendLine("    try {");
            sb.AppendLine("        Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('\"' + $PSCommandPath + '\"'))");
            sb.AppendLine("    } catch {");
            sb.AppendLine("        Write-Host '未能获取管理员权限，脚本已退出。' -ForegroundColor Red");
            sb.AppendLine("        Read-Host '按回车退出'");
            sb.AppendLine("    }");
            sb.AppendLine("    exit");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("$complete = $false");
            sb.AppendLine("$reason = '缺少 backup-status.json 或 backup-complete.flag'");
            sb.AppendLine("$statusPath = Join-Path $PSScriptRoot 'backup-status.json'");
            sb.AppendLine("$flagPath = Join-Path $PSScriptRoot 'backup-complete.flag'");
            sb.AppendLine("if (Test-Path -LiteralPath $statusPath) {");
            sb.AppendLine("    try {");
            sb.AppendLine("        $status = Get-Content -Raw -LiteralPath $statusPath | ConvertFrom-Json");
            sb.AppendLine("        $complete = [bool]$status.complete");
            sb.AppendLine("        if (-not $complete) {");
            sb.AppendLine("            $reason = '备份不完整：成功 ' + $status.exportedPackages + ' 个，失败 ' + $status.failedPackages + ' 个，未尝试 ' + $status.notAttemptedPackages + ' 个'");
            sb.AppendLine("        }");
            sb.AppendLine("    } catch {");
            sb.AppendLine("        $reason = '无法读取 backup-status.json：' + $_.Exception.Message");
            sb.AppendLine("    }");
            sb.AppendLine("} elseif (Test-Path -LiteralPath $flagPath) {");
            sb.AppendLine("    $complete = $true");
            sb.AppendLine("}");
            sb.AppendLine("if (-not $complete) {");
            sb.AppendLine("    Write-Warning ('本次备份不完整：' + $reason)");
            sb.AppendLine("    Write-Warning '直接恢复可能导致部分设备缺少驱动。'");
            sb.AppendLine("    $answer = Read-Host '仍要继续吗？输入 YES 继续，直接回车取消'");
            sb.AppendLine("    if ($answer -ne 'YES') { Write-Host '已取消。' -ForegroundColor Yellow; exit 1 }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("Write-Host ''");
            sb.AppendLine("Write-Host '正在从本目录恢复驱动，请稍候……' -ForegroundColor Cyan");
            sb.AppendLine("Write-Host ''");
            sb.AppendLine("& pnputil.exe /add-driver (Join-Path $PSScriptRoot '*.inf') /subdirs /install");
            sb.AppendLine("if ($LASTEXITCODE -ne 0) {");
            sb.AppendLine("    Write-Host ('pnputil 返回退出码 ' + $LASTEXITCODE + '，部分驱动可能未安装。') -ForegroundColor Red");
            sb.AppendLine("    Read-Host '按回车退出'");
            sb.AppendLine("    exit $LASTEXITCODE");
            sb.AppendLine("}");
            sb.AppendLine("Write-Host ''");
            sb.AppendLine("Write-Host '操作结束。部分设备需要重启后才会生效。' -ForegroundColor Green");
            sb.AppendLine("Read-Host '按回车退出'");
            return sb.ToString();
        }
    }

    // =====================================================================
    //  工具函数
    // =====================================================================
    internal static class Util
    {
        internal const long MinTargetFreeBytes = 1024L * 1024L * 1024L;
        internal const long RecommendedTargetFreeBytes = 10L * 1024L * 1024L * 1024L;
        internal static readonly Encoding Utf8Bom = new UTF8Encoding(true);

        internal static string SafeString(object value)
        {
            if (value == null) return "";
            try
            {
                string text = Convert.ToString(value, CultureInfo.InvariantCulture);
                return text == null ? "" : text;
            }
            catch (Exception)
            {
                return "";
            }
        }

        internal static string FormatBool(object value)
        {
            if (value == null) return "";
            try
            {
                if (value is bool) return ((bool)value) ? "是" : "否";
                string text = SafeString(value).ToLowerInvariant();
                if (text == "true" || text == "1") return "是";
                if (text == "false" || text == "0") return "否";
                return text;
            }
            catch (Exception)
            {
                return "";
            }
        }

        internal static string FormatWmiDate(object value)
        {
            if (value == null) return "";
            try
            {
                if (value is DateTime)
                {
                    return ((DateTime)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                string text = SafeString(value);
                if (string.IsNullOrEmpty(text)) return "";
                try
                {
                    return ManagementDateTimeConverter.ToDateTime(text)
                        .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                catch (Exception)
                {
                    return text;
                }
            }
            catch (Exception)
            {
                return "";
            }
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            return (mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        }

        internal static string FormatDuration(TimeSpan span)
        {
            if (span.TotalSeconds < 60)
            {
                return ((int)span.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " 秒";
            }
            return ((int)span.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " 分 "
                + span.Seconds.ToString(CultureInfo.InvariantCulture) + " 秒";
        }

        internal static int CountFiles(string folder, string pattern, bool recursive)
        {
            try
            {
                SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                int count = 0;
                foreach (string file in Directory.EnumerateFiles(folder, pattern, option))
                {
                    count++;
                }
                return count;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        internal static long DirectorySize(string folder)
        {
            long total = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            return total;
        }

        internal static string[] GetDriveRoots()
        {
            List<string> roots = new List<string>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    roots.Add(drive.Name);
                }
                catch (Exception)
                {
                }
            }
            return roots.ToArray();
        }

        internal static bool HasNewDrive(string[] baseline)
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    bool known = false;
                    for (int i = 0; i < baseline.Length; i++)
                    {
                        if (string.Equals(baseline[i], drive.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            known = true;
                            break;
                        }
                    }
                    if (!known) return true;
                }
                catch (Exception)
                {
                }
            }
            return false;
        }

        internal static string GetDesktopPath(string overrideDir)
        {
            if (!string.IsNullOrEmpty(overrideDir))
            {
                string full = Path.GetFullPath(overrideDir);
                Directory.CreateDirectory(full);
                return full;
            }

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrEmpty(desktop) && Directory.Exists(desktop)) return desktop;

            string profile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (!string.IsNullOrEmpty(profile))
            {
                string profileDesktop = Path.Combine(profile, "Desktop");
                if (Directory.Exists(profileDesktop)) return profileDesktop;
                if (!string.IsNullOrEmpty(desktop))
                {
                    Directory.CreateDirectory(desktop);
                    return desktop;
                }
                Directory.CreateDirectory(profileDesktop);
                return profileDesktop;
            }

            return desktop;
        }

        internal static int CountPublishedPackages(string text)
        {
            return ParsePublishedPackages(text).Count;
        }

        internal static List<PublishedPackage> ParsePublishedPackages(string text)
        {
            List<PublishedPackage> list = new List<PublishedPackage>();
            if (string.IsNullOrEmpty(text)) return list;

            PublishedPackage current = null;
            string[] lines = text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                {
                    if (current != null)
                    {
                        list.Add(current);
                        current = null;
                    }
                    continue;
                }

                string published = ExtractPublishedName(line);
                bool isPublishedLine = line.IndexOf("发布名称", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Published Name", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isPublishedLine && published != null)
                {
                    // 兼容非中英文系统：字段名未知时，只接受“标签: oemNN.inf”这种行。
                    isPublishedLine = Regex.IsMatch(line, @"^[^:：]*[：:]\s*oem\d+\.inf\s*$",
                        RegexOptions.IgnoreCase);
                }

                if (isPublishedLine && published != null)
                {
                    if (current != null && !string.IsNullOrEmpty(current.PublishedName))
                    {
                        list.Add(current);
                    }
                    current = new PublishedPackage();
                    current.PublishedName = published;
                    continue;
                }

                if (current == null) continue;

                string value;
                if (TryGetField(line, out value, "原始名称", "Original Name"))
                {
                    current.OriginalName = value;
                }
                else if (TryGetField(line, out value, "驱动程序包提供程序", "Driver Package Provider", "Provider Name", "Provider"))
                {
                    current.Provider = value;
                }
                else if (TryGetField(line, out value, "类名称", "Class Name", "Class"))
                {
                    current.ClassName = value;
                }
                else if (TryGetField(line, out value, "驱动程序版本", "Driver Version", "Version"))
                {
                    current.Version = value;
                }
                else if (TryGetField(line, out value, "签名者姓名", "Signer Name", "Signer"))
                {
                    current.Signer = value;
                }
            }

            if (current != null && !string.IsNullOrEmpty(current.PublishedName))
            {
                list.Add(current);
            }

            // 去重，避免某些系统在原始名称中也出现 oemNN.inf。
            List<PublishedPackage> unique = new List<PublishedPackage>();
            Dictionary<string, bool> seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (PublishedPackage package in list)
            {
                if (string.IsNullOrEmpty(package.PublishedName) || seen.ContainsKey(package.PublishedName)) continue;
                seen[package.PublishedName] = true;
                unique.Add(package);
            }

            // 极端情况下字段解析失败，退化为只按发布名逐包导出。
            if (unique.Count == 0)
            {
                MatchCollection matches = Regex.Matches(text, @"\boem\d+\.inf\b", RegexOptions.IgnoreCase);
                foreach (Match match in matches)
                {
                    string name = match.Value;
                    if (seen.ContainsKey(name)) continue;
                    seen[name] = true;
                    PublishedPackage package = new PublishedPackage();
                    package.PublishedName = name;
                    unique.Add(package);
                }
            }

            return unique;
        }

        private static string ExtractPublishedName(string line)
        {
            Match match = Regex.Match(line, @"\boem\d+\.inf\b", RegexOptions.IgnoreCase);
            return match.Success ? match.Value : null;
        }

        private static bool TryGetField(string line, out string value, params string[] labels)
        {
            value = null;
            int colon = line.IndexOf(':');
            int fullColon = line.IndexOf('：');
            if (colon < 0) colon = fullColon;
            if (colon < 0) return false;
            if (fullColon >= 0 && fullColon < colon) colon = fullColon;

            string key = line.Substring(0, colon).Trim();
            foreach (string label in labels)
            {
                if (string.Equals(key, label, StringComparison.OrdinalIgnoreCase))
                {
                    value = line.Substring(colon + 1).Trim();
                    return true;
                }
            }
            return false;
        }

        internal static long GetFreeSpace(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return -1;
                DriveInfo drive = new DriveInfo(root);
                if (!drive.IsReady) return -1;
                return drive.AvailableFreeSpace;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        internal static string JsonEscape(string text)
        {
            if (text == null) return "";
            StringBuilder sb = new StringBuilder(text.Length + 8);
            foreach (char c in text)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            return sb.ToString();
        }

        internal static int CountOccurrences(string text, string token)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)) return 0;
            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                count++;
                index += token.Length;
            }
            return count;
        }

        internal static int CountThirdParty(List<DeviceRow> devices)
        {
            int count = 0;
            foreach (DeviceRow device in devices)
            {
                if (device.ThirdParty) count++;
            }
            return count;
        }

        internal static string RelativePath(string root, string fullPath)
        {
            try
            {
                string prefix = root.TrimEnd('\\') + "\\";
                if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return fullPath.Substring(prefix.Length);
                }
            }
            catch (Exception)
            {
            }
            return Path.GetFileName(fullPath);
        }

        internal static List<PackageInfo> GetPackages(string folder)
        {
            List<PackageInfo> list = new List<PackageInfo>();
            try
            {
                DirectoryInfo root = new DirectoryInfo(folder);
                foreach (DirectoryInfo dir in root.GetDirectories())
                {
                    int fileCount = 0;
                    long bytes = 0;
                    List<string> infFiles = new List<string>();

                    try
                    {
                        foreach (FileInfo file in dir.GetFiles("*", SearchOption.AllDirectories))
                        {
                            fileCount++;
                            bytes += file.Length;
                            if (string.Equals(file.Extension, ".inf", StringComparison.OrdinalIgnoreCase))
                            {
                                infFiles.Add(file.FullName);
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }

                    PackageInfo package = new PackageInfo();
                    package.Name = dir.Name;
                    package.InfName = infFiles.Count > 0 ? Path.GetFileName(infFiles[0]) : "";
                    package.FileCount = fileCount;
                    package.Bytes = bytes;
                    list.Add(package);
                }

                // 兼容导出结果为“平铺结构”的情况（旧版 pnputil / DISM）。
                foreach (FileInfo file in root.GetFiles("*.inf", SearchOption.TopDirectoryOnly))
                {
                    PackageInfo package = new PackageInfo();
                    package.Name = file.Name;
                    package.InfName = file.Name;
                    package.FileCount = 1;
                    package.Bytes = file.Length;
                    list.Add(package);
                }
            }
            catch (Exception)
            {
            }

            list.Sort(delegate(PackageInfo a, PackageInfo b)
            {
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        internal static string CsvLine(string[] fields)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"');
                string value = fields[i] == null ? "" : fields[i];
                sb.Append(value.Replace("\"", "\"\""));
                sb.Append('"');
            }
            return sb.ToString();
        }

        internal static string HtmlEscape(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;");
        }
    }

    // =====================================================================
    //  数据结构
    // =====================================================================
    internal sealed class TargetOption
    {
        public string Kind;
        public string Root;
        public string Title;
        public string Detail;
        public bool IsUsb;
        public bool IsSystem;
        public long FreeBytes;
        public long TotalBytes;

        public override string ToString()
        {
            return Title + "    " + Detail;
        }
    }

    internal sealed class BackupTarget
    {
        public string Folder;
        public string Kind;
        public string Detail;
    }

    internal sealed class UsbDrive
    {
        public string Root;
        public long FreeBytes;
        public string Detail;
    }

    internal sealed class DeviceRow
    {
        public string Name;
        public string Class;
        public string Provider;
        public string Version;
        public string Date;
        public string InfName;
        public string Signed;
        public string Signer;
        public string DeviceId;
        public bool ThirdParty;
    }

    internal sealed class PackageInfo
    {
        public string Name;
        public string InfName;
        public int FileCount;
        public long Bytes;
    }

    internal sealed class PublishedPackage
    {
        public string PublishedName;
        public string OriginalName;
        public string Provider;
        public string ClassName;
        public string Version;
        public string Signer;
    }

    internal sealed class ExportOutcome
    {
        public string PublishedName;
        public string OriginalName;
        public string Status;
        public string Message;
    }

    internal sealed class ExportReport
    {
        public int Expected;
        public int Exported;
        public int Skipped;
        public int Failed;
        public int NotAttempted;
        public bool SpaceAborted;
        public bool Canceled;
        public long Bytes;
        public List<ExportOutcome> Outcomes = new List<ExportOutcome>();
    }

    internal sealed class BackupSummary
    {
        public string Destination;
        public string TargetKind;
        public string TargetDetail;
        public int ExportedPackages;
        public int EnumPackages;
        public int SkippedPackages;
        public int FailedPackages;
        public int NotAttemptedPackages;
        public bool Partial;
        public bool SpaceAborted;
        public bool EnumerationOk = true;
        public string EnumerationError;
        public List<ExportOutcome> Outcomes = new List<ExportOutcome>();
        public long TotalBytes;
        public int DeviceCount;
        public int ThirdPartyDevices;
        public bool DryRun;
        public bool ExportFailed;
        public DateTime StartedAt;
        public TimeSpan Elapsed;
        public bool IsAdmin;
        public string ComputerName;
        public string OsDescription;
        public string DeviceError;
    }

    internal sealed class ProcessResult
    {
        public int ExitCode;
        public readonly StringBuilder Output = new StringBuilder();
        public readonly StringBuilder Errors = new StringBuilder();
    }
}
