using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GitHubProxy
{
    // Kept separate from the Windows Forms code so the status wording and button
    // decisions can be covered without creating a real tray icon.
    public sealed class TrayStatusSnapshot
    {
        public bool ManagerRunning;
        public bool Healthy;
        public bool PacActive;
    }

    public static class TrayPresentation
    {
        public static string Describe(TrayStatusSnapshot status)
        {
            if (status == null) return "状态：正在检查…";
            if (status.ManagerRunning && status.Healthy && status.PacActive)
                return "运行中 · 代理正常，PAC 已启用";
            if (status.ManagerRunning && status.Healthy)
                return "运行中 · 代理正常，系统 PAC 未启用";
            if (status.ManagerRunning && status.PacActive)
                return "运行中 · 代理尚未就绪（PAC 已启用）";
            if (status.ManagerRunning)
                return "运行中 · 代理尚未就绪";
            if (status.PacActive)
                return "已停止 · 系统 PAC 仍指向本程序，请点“恢复系统代理”";
            return "已停止";
        }

        public static string Tooltip(TrayStatusSnapshot status)
        {
            string text;
            if (status == null) text = "GitHub-Control：检查中";
            else if (status.ManagerRunning && status.Healthy) text = "GitHub-Control：运行中";
            else if (status.ManagerRunning) text = "GitHub-Control：启动中";
            else text = "GitHub-Control：已停止";
            // NotifyIcon.Text is limited to 63 characters on supported Windows versions.
            return text.Length > 63 ? text.Substring(0, 63) : text;
        }

        public static bool CanStart(TrayStatusSnapshot status, bool busy)
        {
            return !busy && (status == null || !status.ManagerRunning);
        }

        public static bool CanStop(TrayStatusSnapshot status, bool busy)
        {
            return !busy && status != null && status.ManagerRunning;
        }
    }

    // --tray is deliberately a thin UI shell: the proxy, PAC ownership and
    // watchdog all remain in their existing processes and code paths.
    public static class TrayProgram
    {
        [DllImport("kernel32.dll")]
        static extern bool FreeConsole();

        public static int Run()
        {
            bool createdNew;
            Mutex mutex = new Mutex(true, AppPaths.TrayMutexName, out createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return 0;
            }
            try
            {
                try { FreeConsole(); } catch { }
                AppLog.Info("event=tray_started pid=" + Process.GetCurrentProcess().Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (TrayContext context = new TrayContext())
                {
                    Application.Run(context);
                }
                AppLog.Info("event=tray_exited");
                return 0;
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
        }
    }

    sealed class TrayContext : ApplicationContext
    {
        const int HealthTimeoutMs = 1500;
        const int PollIntervalMs = 2000;
        const int RestoreTimeoutMs = 15000;

        readonly ProxyOptions options = new ProxyOptions();
        readonly string expectedPacUrl;
        readonly NotifyIcon notifyIcon;
        readonly ContextMenuStrip menu;
        readonly ToolStripMenuItem statusItem;
        readonly ToolStripMenuItem startItem;
        readonly ToolStripMenuItem stopItem;
        readonly ToolStripMenuItem restoreItem;
        readonly ToolStripMenuItem dashboardItem;
        readonly ToolStripMenuItem openLogItem;
        readonly ToolStripMenuItem exitItem;
        readonly System.Windows.Forms.Timer pollTimer;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly Icon icon;

        TrayStatusSnapshot snapshot;
        DashboardForm dashboard;
        bool checking;
        bool busy;

        public TrayContext()
        {
            expectedPacUrl = "http://127.0.0.1:" + options.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture) + GitHubHosts.PacPath;
            icon = (Icon)SystemIcons.Application.Clone();

            statusItem = new ToolStripMenuItem(TrayPresentation.Describe(null));
            statusItem.Enabled = false;
            startItem = new ToolStripMenuItem("启动代理", null, OnStartClick);
            stopItem = new ToolStripMenuItem("停止代理并恢复系统代理", null, OnStopClick);
            restoreItem = new ToolStripMenuItem("恢复系统代理", null, OnRestoreClick);
            dashboardItem = new ToolStripMenuItem("查看实时延迟看板", null, OnDashboardClick);
            openLogItem = new ToolStripMenuItem("打开日志目录", null, OnOpenLogClick);
            exitItem = new ToolStripMenuItem("退出（恢复系统代理后退出）", null, OnExitClick);

            menu = new ContextMenuStrip();
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(startItem);
            menu.Items.Add(stopItem);
            menu.Items.Add(restoreItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(dashboardItem);
            menu.Items.Add(openLogItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            notifyIcon = new NotifyIcon();
            notifyIcon.Icon = icon;
            notifyIcon.Text = TrayPresentation.Tooltip(null);
            notifyIcon.ContextMenuStrip = menu;
            notifyIcon.Visible = true;
            notifyIcon.DoubleClick += OnDoubleClick;

            pollTimer = new System.Windows.Forms.Timer();
            pollTimer.Interval = PollIntervalMs;
            pollTimer.Tick += RefreshStatusFromEvent;
            pollTimer.Start();
            UpdateControls();
            RefreshStatusFromEvent(null, EventArgs.Empty);
        }

        async void RefreshStatusFromEvent(object sender, EventArgs e)
        {
            await RefreshStatusAsync();
        }

        void OnDoubleClick(object sender, EventArgs e)
        {
            ShowDashboard();
        }

        void OnDashboardClick(object sender, EventArgs e)
        {
            ShowDashboard();
        }

        void ShowDashboard()
        {
            if (dashboard == null || dashboard.IsDisposed)
            {
                dashboard = new DashboardForm(options, IsManagerRunning, IsOurPacActive, icon);
                dashboard.FormClosed += delegate { dashboard = null; };
            }
            if (dashboard.WindowState == FormWindowState.Minimized) dashboard.WindowState = FormWindowState.Normal;
            dashboard.Show();
            dashboard.BringToFront();
            dashboard.Activate();
        }

        async void OnStartClick(object sender, EventArgs e)
        {
            if (busy) return;
            if (snapshot != null && snapshot.ManagerRunning)
            {
                await RefreshStatusAsync();
                return;
            }
            busy = true;
            statusItem.Text = "状态：正在启动代理…";
            UpdateControls();
            string error = null;
            bool started = await Task.Run(delegate { return StartManagerProcess(out error); });
            busy = false;
            if (!started)
            {
                await RefreshStatusAsync();
                ShowBalloon("GitHub-Control 启动失败", error ?? "无法启动 GitHubProxy.exe，请查看 logs\\manager.log。", ToolTipIcon.Error);
                return;
            }
            // Give the new manager a moment to acquire its mutex and write its identity.
            await Task.Delay(700);
            await RefreshStatusAsync();
            TrayStatusSnapshot current = snapshot;
            if (current != null && current.ManagerRunning)
            {
                ShowBalloon("GitHub-Control", "代理进程已启动，正在建立连接。", ToolTipIcon.Info);
            }
            else
            {
                ShowBalloon("GitHub-Control", "已发送启动命令，但主程序没有保持运行，请查看 logs\\manager.log。", ToolTipIcon.Warning);
            }
        }

        async void OnStopClick(object sender, EventArgs e)
        {
            await StopAndRestoreAsync();
        }

        async void OnRestoreClick(object sender, EventArgs e)
        {
            await StopAndRestoreAsync();
        }

        async Task StopAndRestoreAsync()
        {
            if (busy) return;
            busy = true;
            statusItem.Text = "状态：正在停止并恢复系统代理…";
            UpdateControls();
            int exitCode = 0;
            string error = null;
            bool completed = await Task.Run(delegate { return RunRestoreProcess(out exitCode, out error); });
            busy = false;
            await RefreshStatusAsync();
            if (completed && exitCode == 0)
            {
                ShowBalloon("GitHub-Control", "代理已停止，本程序写入的系统代理已恢复。", ToolTipIcon.Info);
            }
            else if (!completed)
            {
                ShowBalloon("GitHub-Control 恢复未完成", error ?? "恢复超时，请稍后重试并查看 logs\\manager.log。", ToolTipIcon.Error);
            }
            else
            {
                ShowBalloon("GitHub-Control 恢复未完成", "恢复命令返回退出码 " + exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "，请查看 logs\\manager.log。", ToolTipIcon.Error);
            }
        }

        async void OnExitClick(object sender, EventArgs e)
        {
            if (busy) return;
            // Always run the restore path: on a fresh tray the first status check
            // may not have completed yet, so snapshot is not proof of a clean state.
            await StopAndRestoreAsync();
            if (snapshot != null && (snapshot.ManagerRunning || snapshot.PacActive))
            {
                // Never remove the only visible control while our PAC may still be active.
                ShowBalloon("GitHub-Control 退出已取消", "主程序或本程序写入的系统 PAC 尚未恢复，请查看 logs\\manager.log。", ToolTipIcon.Warning);
                return;
            }
            try { if (dashboard != null && !dashboard.IsDisposed) dashboard.Close(); } catch { }
            ExitThread();
        }

        void OnOpenLogClick(object sender, EventArgs e)
        {
            try
            {
                AppPaths.EnsureDirectories();
                ProcessStartInfo psi = new ProcessStartInfo("explorer.exe", "\"" + AppPaths.LogsDir + "\"");
                psi.UseShellExecute = true;
                Process process = Process.Start(psi);
                if (process != null) process.Dispose();
            }
            catch (Exception ex)
            {
                ShowBalloon("GitHub-Control", "无法打开日志目录：" + ex.Message, ToolTipIcon.Warning);
            }
        }

        async Task RefreshStatusAsync()
        {
            if (checking || busy) return;
            checking = true;
            try
            {
                bool managerAlive = IsManagerRunning();
                bool healthy = false;
                if (managerAlive)
                {
                    try
                    {
                        healthy = await LocalProxyProbe.CheckAsync(options.HttpPort, HealthTimeoutMs, lifetime.Token);
                    }
                    catch (OperationCanceledException) { return; }
                    catch { healthy = false; }
                }
                if (busy) return;
                TrayStatusSnapshot next = new TrayStatusSnapshot();
                next.ManagerRunning = managerAlive;
                next.Healthy = healthy;
                next.PacActive = IsOurPacActive();
                ApplyStatus(next);
            }
            finally
            {
                checking = false;
            }
        }

        void ApplyStatus(TrayStatusSnapshot next)
        {
            snapshot = next;
            statusItem.Text = TrayPresentation.Describe(next);
            notifyIcon.Text = TrayPresentation.Tooltip(next);
            UpdateControls();
        }

        void UpdateControls()
        {
            startItem.Enabled = TrayPresentation.CanStart(snapshot, busy);
            stopItem.Enabled = TrayPresentation.CanStop(snapshot, busy);
            restoreItem.Enabled = !busy;
            exitItem.Enabled = !busy;
            openLogItem.Enabled = !busy;
            dashboardItem.Enabled = !busy;
        }

        bool IsManagerRunning()
        {
            try
            {
                ProcessIdentityRecord record = ProcessIdentity.Read(AppPaths.ManagerPidFile);
                Process process;
                bool alive = ProcessIdentity.Matches(record, AppPaths.ManagerExe, out process);
                if (process != null) process.Dispose();
                return alive;
            }
            catch { return false; }
        }

        bool IsOurPacActive()
        {
            try
            {
                string current = new WinInetProxyRegistry().GetAutoConfigUrl();
                return string.Equals((current ?? "").Trim(), expectedPacUrl, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        bool StartManagerProcess(out string error)
        {
            error = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(AppPaths.ManagerExe);
                psi.WorkingDirectory = AppPaths.BaseDir;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.CreateNoWindow = true;
                Process process = Process.Start(psi);
                if (process == null)
                {
                    error = "GitHubProxy.exe 没有返回进程句柄。";
                    return false;
                }
                process.Dispose();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        bool RunRestoreProcess(out int exitCode, out string error)
        {
            exitCode = -1;
            error = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(AppPaths.ManagerExe, "--restore");
                psi.WorkingDirectory = AppPaths.BaseDir;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.CreateNoWindow = true;
                using (Process process = Process.Start(psi))
                {
                    if (process == null)
                    {
                        error = "恢复命令没有返回进程句柄。";
                        return false;
                    }
                    if (!process.WaitForExit(RestoreTimeoutMs))
                    {
                        try { process.Kill(); } catch { }
                        error = "恢复命令超过 15 秒未结束。";
                        return false;
                    }
                    exitCode = process.ExitCode;
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        void ShowBalloon(string title, string text, ToolTipIcon iconKind)
        {
            try
            {
                notifyIcon.BalloonTipTitle = title;
                notifyIcon.BalloonTipText = text;
                notifyIcon.BalloonTipIcon = iconKind;
                notifyIcon.ShowBalloonTip(3000);
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { lifetime.Cancel(); } catch { }
                try { pollTimer.Stop(); } catch { }
                try { pollTimer.Dispose(); } catch { }
                try { notifyIcon.Visible = false; } catch { }
                try { notifyIcon.Dispose(); } catch { }
                try { menu.Dispose(); } catch { }
                try { icon.Dispose(); } catch { }
                try { if (dashboard != null && !dashboard.IsDisposed) dashboard.Dispose(); } catch { }
                try { lifetime.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
