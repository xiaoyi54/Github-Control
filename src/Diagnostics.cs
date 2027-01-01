using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GitHubProxy
{
    public sealed class DiagnosticCheck
    {
        public string Name;
        public string State;
        public string Detail;

        public DiagnosticCheck() { }

        public DiagnosticCheck(string name, string state, string detail)
        {
            Name = name;
            State = state;
            Detail = detail ?? "";
        }
    }

    // Raw data captured by DiagnosticCollector. Evaluate/BuildText only read it,
    // so the checks and report can be unit-tested without touching the network.
    public sealed class DiagnosticSnapshot
    {
        public DateTimeOffset At;
        public string BaseDir = "";
        public string ExpectedPacUrl = "";
        public string PacUrl = "";
        public bool ManagerRunning;
        public bool WatchdogRunning;
        public bool PacActive;
        public bool SystemProxyEnabled;
        public string ProxyServer = "";
        public Dictionary<string, string> SystemProxyValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public bool LocalProxyOk;
        public double LocalProxyMs;
        public bool WarpOk;
        public double WarpMs;
        public bool GitHubOk;
        public double GitHubMs;
        public double GitHubSocksMs;
        public double GitHubTlsMs;
        public double GitHubHttpMs;
        public string WarpError = "";
        public string GitHubError = "";
        public string OsDescription = "";
        public string DotNetVersion = "";
        public string GitHubProxyHash = "";
        public string WarpHash = "";
        public List<LatencySample> History = new List<LatencySample>();
        public List<DiagnosticCheck> Checks = new List<DiagnosticCheck>();
        public string Summary = "";

        public string GetProxyValue(string name)
        {
            string value;
            if (SystemProxyValues != null && SystemProxyValues.TryGetValue(name, out value)) return value ?? "";
            return "";
        }
    }

    public sealed class DiagnosticExportResult
    {
        public DiagnosticSnapshot Snapshot;
        public string ZipPath;
    }

    public static class DiagnosticActions
    {
        // Blocking by design: call from a worker thread (Task.Run) in the tray/UI.
        public static DiagnosticExportResult RunOneClick(ProxyOptions options)
        {
            DiagnosticSnapshot snapshot = DiagnosticCollector.Collect(options, CancellationToken.None);
            string zip = DiagnosticExporter.Export(snapshot, AppPaths.BaseDir);
            DiagnosticExportResult result = new DiagnosticExportResult();
            result.Snapshot = snapshot;
            result.ZipPath = zip;
            return result;
        }

        public static void RevealInExplorer(string zipPath)
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo("explorer.exe", "/select,\"" + zipPath + "\"");
                info.UseShellExecute = true;
                Process process = Process.Start(info);
                if (process != null) process.Dispose();
            }
            catch { }
        }
    }

    public static class DiagnosticCollector
    {
        public static DiagnosticSnapshot Collect(ProxyOptions options, CancellationToken token)
        {
            if (options == null) options = new ProxyOptions();
            DiagnosticSnapshot s = new DiagnosticSnapshot();
            s.At = DateTimeOffset.Now;
            s.BaseDir = AppPaths.BaseDir;
            s.ExpectedPacUrl = "http://127.0.0.1:" + options.HttpPort.ToString(CultureInfo.InvariantCulture) + GitHubHosts.PacPath;
            s.ManagerRunning = IsManagerRunning();
            s.WatchdogRunning = IsProcessPresent("Watchdog");
            ReadProxySnapshot(s);
            s.PacUrl = s.GetProxyValue("AutoConfigURL");
            s.PacActive = string.Equals(s.PacUrl, s.ExpectedPacUrl, StringComparison.OrdinalIgnoreCase);
            s.SystemProxyEnabled = s.GetProxyValue("ProxyEnable") == "1";
            s.ProxyServer = s.GetProxyValue("ProxyServer");

            if (s.ManagerRunning)
            {
                token.ThrowIfCancellationRequested();
                LatencySample live = LatencyProbe.SampleAsync(options, true, s.PacActive, token).GetAwaiter().GetResult();
                s.LocalProxyOk = live.ProxyOk;
                s.LocalProxyMs = live.ProxyMs;
                s.WarpOk = live.WarpOk;
                s.WarpMs = live.WarpMs;
                s.GitHubOk = live.GitHubOk;
                s.GitHubMs = live.GitHubMs;
                s.GitHubSocksMs = live.GitHubSocksMs;
                s.GitHubTlsMs = live.GitHubTlsMs;
                s.GitHubHttpMs = live.GitHubHttpMs;
                s.WarpError = live.WarpError;
                s.GitHubError = live.GitHubError;
            }

            s.History = LatencyHistoryFile.Load(Path.Combine(s.BaseDir, "runtime", "latency-history.tsv"),
                DateTimeOffset.Now, TimeSpan.FromMinutes(30), LatencyMonitor.DefaultCapacity);
            s.OsDescription = DescribeOs();
            s.DotNetVersion = Environment.Version.ToString();
            s.GitHubProxyHash = TryHash(AppPaths.ManagerExe);
            s.WarpHash = TryHash(AppPaths.WarpExe);
            s.Checks = DiagnosticReportBuilder.Evaluate(s);
            s.Summary = DiagnosticReportBuilder.Summarize(s);
            return s;
        }

        static bool IsManagerRunning()
        {
            ProcessIdentityRecord record = ProcessIdentity.Read(AppPaths.ManagerPidFile);
            Process process;
            bool alive = ProcessIdentity.Matches(record, AppPaths.ManagerExe, out process);
            if (process != null) { try { process.Dispose(); } catch { } }
            return alive;
        }

        static bool IsProcessPresent(string processName)
        {
            try
            {
                Process[] list = Process.GetProcessesByName(processName);
                int count = list.Length;
                for (int i = 0; i < list.Length; i++) { try { list[i].Dispose(); } catch { } }
                return count > 0;
            }
            catch { return false; }
        }

        static void ReadProxySnapshot(DiagnosticSnapshot s)
        {
            try
            {
                ProxySnapshot proxy = new WinInetProxyRegistry().Capture();
                foreach (string name in ProxyBackup.Names)
                {
                    ProxyValue value = proxy.Get(name);
                    s.SystemProxyValues[name] = value.Exists ? (value.Value ?? "") : "";
                }
            }
            catch
            {
                // Report keeps an empty map and says the values could not be read.
            }
        }

        static string DescribeOs()
        {
            try
            {
                return Environment.OSVersion.VersionString + (Environment.Is64BitOperatingSystem ? " (64-bit)" : " (32-bit)");
            }
            catch { return Environment.OSVersion.VersionString; }
        }

        static string TryHash(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
                using (SHA256 sha = SHA256.Create())
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] hash = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }
    }

    public static class DiagnosticReportBuilder
    {
        public static string StateLabel(string state)
        {
            if (state == "ok") return "正常";
            if (state == "warn") return "警告";
            if (state == "fail") return "异常";
            return "提示";
        }

        public static List<DiagnosticCheck> Evaluate(DiagnosticSnapshot s)
        {
            List<DiagnosticCheck> checks = new List<DiagnosticCheck>();
            if (s == null) return checks;

            checks.Add(new DiagnosticCheck("主程序进程", s.ManagerRunning ? "ok" : "fail",
                s.ManagerRunning ? "运行中" : "未运行 — 在托盘菜单点“启动代理”"));
            checks.Add(new DiagnosticCheck("看门狗", s.WatchdogRunning ? "ok" : "info",
                s.WatchdogRunning ? "运行中（主程序异常退出时会自动拉起）" : "未运行（不影响代理，仅缺少自动拉起）"));

            if (s.PacActive)
            {
                checks.Add(new DiagnosticCheck("系统 PAC", "ok", "已指向本程序：" + s.ExpectedPacUrl));
            }
            else if (s.SystemProxyEnabled)
            {
                checks.Add(new DiagnosticCheck("系统 PAC", "fail", "系统启用了手动代理（" + AppLog.Redact(s.ProxyServer ?? "") + "），本程序未接管；请关闭手动代理后重试"));
            }
            else
            {
                string current = string.IsNullOrEmpty(s.PacUrl) ? "未配置" : AppLog.Redact(s.PacUrl);
                checks.Add(new DiagnosticCheck("系统 PAC", "warn", "未指向本程序（当前：" + current + "）"));
            }

            if (!s.ManagerRunning)
            {
                checks.Add(new DiagnosticCheck("本地代理", "info", "未测试（主程序未运行）"));
                checks.Add(new DiagnosticCheck("WARP 隧道", "info", "未测试（主程序未运行）"));
                checks.Add(new DiagnosticCheck("GitHub 访问", "info", "未测试（主程序未运行）"));
                return checks;
            }

            checks.Add(s.LocalProxyOk
                ? new DiagnosticCheck("本地代理", "ok", "健康检查通过（" + LatencyPresentation.FormatMs(s.LocalProxyMs) + "）")
                : new DiagnosticCheck("本地代理", "fail", "健康检查失败（" + LatencyPresentation.FormatMs(s.LocalProxyMs) + "）"));
            checks.Add(s.WarpOk
                ? new DiagnosticCheck("WARP 隧道", "ok", "TCP 握手成功（" + LatencyPresentation.FormatMs(s.WarpMs) + "）")
                : new DiagnosticCheck("WARP 隧道", "fail", "不可用：" + OneLine(s.WarpError, "未知错误")));
            if (s.WarpOk)
            {
                checks.Add(s.GitHubOk
                    ? new DiagnosticCheck("GitHub 访问", "ok", "可达（总计 " + LatencyPresentation.FormatMs(s.GitHubMs)
                        + "；SOCKS " + LatencyPresentation.FormatMs(s.GitHubSocksMs)
                        + " / TLS " + LatencyPresentation.FormatMs(s.GitHubTlsMs)
                        + " / HTTP " + LatencyPresentation.FormatMs(s.GitHubHttpMs) + "）")
                    : new DiagnosticCheck("GitHub 访问", "fail", "不可达：" + OneLine(s.GitHubError, "未知错误")));
            }
            else
            {
                checks.Add(new DiagnosticCheck("GitHub 访问", "info", "未测试（WARP 隧道不可用）"));
            }
            return checks;
        }

        public static string Summarize(DiagnosticSnapshot s)
        {
            if (s == null) return "";
            if (!s.ManagerRunning) return "主程序未运行：代理未启动。";
            if (!s.LocalProxyOk) return "主程序在运行，但本地代理健康检查失败。";
            if (!s.WarpOk) return "本地代理正常，但 WARP 隧道不可用。";
            if (!s.GitHubOk) return "WARP 隧道正常，但 GitHub 无法访问。";
            if (!s.PacActive) return "代理与 GitHub 正常，但系统 PAC 未指向本程序（浏览器可能不会走代理）。";
            if (!s.WatchdogRunning) return "代理正常，GitHub 可访问（看门狗未运行）。";
            return "一切正常：代理运行中，PAC 已启用，GitHub 可访问。";
        }

        public static string SystemProxyValueText(DiagnosticSnapshot s, string name)
        {
            if (s == null || s.SystemProxyValues == null || !s.SystemProxyValues.ContainsKey(name)) return "<未读取>";
            string value = s.GetProxyValue(name);
            if (value.Length == 0) return "(空)";
            return AppLog.Redact(value);
        }

        public static string BuildText(DiagnosticSnapshot s)
        {
            if (s == null) throw new ArgumentNullException("s");
            List<DiagnosticCheck> checks = (s.Checks != null && s.Checks.Count > 0) ? s.Checks : Evaluate(s);
            StringBuilder sb = new StringBuilder(3072);
            sb.AppendLine("GitHub-Control 诊断报告");
            sb.AppendLine("====================================");
            sb.AppendLine("生成时间：" + s.At.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            sb.AppendLine("结论：" + (string.IsNullOrEmpty(s.Summary) ? Summarize(s) : s.Summary));
            sb.AppendLine();
            sb.AppendLine("[检查结果]");
            for (int i = 0; i < checks.Count; i++)
            {
                DiagnosticCheck check = checks[i];
                sb.AppendLine("[" + StateLabel(check.State) + "] " + check.Name + "：" + AppLog.Redact(check.Detail ?? ""));
            }
            sb.AppendLine();
            sb.AppendLine("[实时探测明细]");
            if (!s.ManagerRunning)
            {
                sb.AppendLine("主程序未运行，未执行网络探针。");
            }
            else
            {
                sb.AppendLine("本地代理：" + (s.LocalProxyOk ? "成功，" + LatencyPresentation.FormatMs(s.LocalProxyMs) : "失败"));
                sb.AppendLine("WARP 隧道：" + (s.WarpOk
                    ? "成功，" + LatencyPresentation.FormatMs(s.WarpMs) + "（SOCKS TCP 握手）"
                    : "失败，" + OneLine(s.WarpError, "未知错误")));
                sb.AppendLine("GitHub：" + (s.GitHubOk
                    ? "成功，总计 " + LatencyPresentation.FormatMs(s.GitHubMs)
                        + "（SOCKS " + LatencyPresentation.FormatMs(s.GitHubSocksMs)
                        + " / TLS " + LatencyPresentation.FormatMs(s.GitHubTlsMs)
                        + " / HTTP " + LatencyPresentation.FormatMs(s.GitHubHttpMs) + "）"
                    : "失败，" + OneLine(s.GitHubError, "未知错误")));
            }
            sb.AppendLine();
            int sampleCount = s.History == null ? 0 : s.History.Count;
            sb.AppendLine("[延迟统计（最近 " + sampleCount.ToString(CultureInfo.InvariantCulture) + " 个样本）]");
            if (sampleCount == 0)
            {
                sb.AppendLine("暂无延迟采样。打开“实时延迟看板”后会自动记录。");
            }
            else
            {
                AppendStats(sb, "本地代理", s.History, LatencyMetric.Proxy);
                AppendStats(sb, "WARP 隧道", s.History, LatencyMetric.Warp);
                AppendStats(sb, "GitHub", s.History, LatencyMetric.GitHub);
            }
            sb.AppendLine();
            sb.AppendLine("[系统代理注册表当前值，HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings]");
            for (int i = 0; i < ProxyBackup.Names.Length; i++)
            {
                string name = ProxyBackup.Names[i];
                sb.AppendLine(name + " = " + SystemProxyValueText(s, name));
            }
            sb.AppendLine();
            sb.AppendLine("[运行环境]");
            sb.AppendLine("程序目录：" + s.BaseDir);
            sb.AppendLine("操作系统：" + s.OsDescription);
            sb.AppendLine(".NET 版本：" + s.DotNetVersion);
            sb.AppendLine("GitHubProxy.exe SHA-256：" + (string.IsNullOrEmpty(s.GitHubProxyHash) ? "不可用" : s.GitHubProxyHash));
            sb.AppendLine("warp-plus.exe SHA-256：" + (string.IsNullOrEmpty(s.WarpHash) ? "不可用" : s.WarpHash));
            sb.AppendLine();
            sb.AppendLine("[打包内容]");
            sb.AppendLine("- report.txt：本报告");
            sb.AppendLine("- latency-history.tsv：最近延迟采样（可能包含先前会话，最多 120 条）");
            sb.AppendLine("- logs/manager.log、logs/watchdog.log：当前日志（已有脱敏；文件不存在则不包含）");
            sb.AppendLine("- system-proxy.txt：系统代理注册表当前值（已脱敏）");
            sb.AppendLine("- runtime.txt：PID 文件、停止标记和相关进程");
            sb.AppendLine();
            sb.AppendLine("隐私提示：日志可能包含访问过的域名和本机路径；URL 查询串、凭据等已脱敏，分享前仍建议自行检查。");
            return sb.ToString();
        }

        static void AppendStats(StringBuilder sb, string label, List<LatencySample> history, LatencyMetric metric)
        {
            LatencyStats stats = LatencyStatsCalculator.Compute(history, metric);
            if (stats.Samples == 0)
            {
                sb.AppendLine(label + "：暂无有效样本");
                return;
            }
            sb.AppendLine(label + "：成功 " + LatencyPresentation.FormatPercent(stats.SuccessRatePercent)
                + " · 平均 " + LatencyPresentation.FormatMs(stats.AvgMs)
                + " · 最低 " + LatencyPresentation.FormatMs(stats.MinMs)
                + " · 最高 " + LatencyPresentation.FormatMs(stats.MaxMs)
                + "（" + stats.OkCount.ToString(CultureInfo.InvariantCulture) + "/" + stats.Samples.ToString(CultureInfo.InvariantCulture) + " 次成功）");
        }

        public static string OneLine(string text, string fallback)
        {
            string value = NormalizeOneLine(text);
            if (value.Length == 0) value = fallback ?? "";
            if (value.Length > 300) value = value.Substring(0, 300) + "…";
            return value;
        }

        static string NormalizeOneLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            return sb.ToString().Trim();
        }
    }

    public static class DiagnosticExporter
    {
        public const string ZipPrefix = "GitHub-Control-diagnostic-";

        public static string Export(DiagnosticSnapshot snapshot, string baseDir)
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            if (string.IsNullOrEmpty(baseDir)) baseDir = AppPaths.BaseDir;
            string exportsDir = Path.Combine(baseDir, "exports");
            Directory.CreateDirectory(exportsDir);
            string stamp = snapshot.At.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string zipPath = Path.Combine(exportsDir, ZipPrefix + stamp + ".zip");
            int suffix = 2;
            while (File.Exists(zipPath))
            {
                zipPath = Path.Combine(exportsDir, ZipPrefix + stamp + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ".zip");
                suffix++;
            }
            string stage = Path.Combine(Path.GetTempPath(), "GitHub-Control-diag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                Directory.CreateDirectory(Path.Combine(stage, "logs"));
                File.WriteAllText(Path.Combine(stage, "report.txt"), DiagnosticReportBuilder.BuildText(snapshot), new UTF8Encoding(true));
                CopyIfExists(Path.Combine(baseDir, "logs", "manager.log"), Path.Combine(stage, "logs", "manager.log"));
                CopyIfExists(Path.Combine(baseDir, "logs", "watchdog.log"), Path.Combine(stage, "logs", "watchdog.log"));
                string historySrc = Path.Combine(baseDir, "runtime", "latency-history.tsv");
                if (File.Exists(historySrc))
                {
                    CopyIfExists(historySrc, Path.Combine(stage, "latency-history.tsv"));
                }
                else if (snapshot.History != null && snapshot.History.Count > 0)
                {
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < snapshot.History.Count; i++)
                    {
                        if (snapshot.History[i] == null) continue;
                        sb.Append(LatencySampleCodec.Format(snapshot.History[i])).Append('\n');
                    }
                    File.WriteAllText(Path.Combine(stage, "latency-history.tsv"), sb.ToString(), new UTF8Encoding(false));
                }
                File.WriteAllText(Path.Combine(stage, "system-proxy.txt"), BuildSystemProxyText(snapshot), new UTF8Encoding(true));
                File.WriteAllText(Path.Combine(stage, "runtime.txt"), BuildRuntimeText(baseDir), new UTF8Encoding(true));
                ZipFile.CreateFromDirectory(stage, zipPath, CompressionLevel.Optimal, false);
            }
            catch
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                throw;
            }
            finally
            {
                try { Directory.Delete(stage, true); } catch { }
            }
            return zipPath;
        }

        static void CopyIfExists(string source, string destination)
        {
            try { if (File.Exists(source)) File.Copy(source, destination, true); }
            catch { }
        }

        static string BuildSystemProxyText(DiagnosticSnapshot s)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("系统代理注册表当前值");
            sb.AppendLine("HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings");
            sb.AppendLine("（导出时读取；值可能已脱敏）");
            sb.AppendLine();
            for (int i = 0; i < ProxyBackup.Names.Length; i++)
            {
                string name = ProxyBackup.Names[i];
                sb.AppendLine(name + " = " + DiagnosticReportBuilder.SystemProxyValueText(s, name));
            }
            return sb.ToString();
        }

        static string BuildRuntimeText(string baseDir)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("GitHub-Control 运行时信息");
            sb.AppendLine("生成时间：" + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            sb.AppendLine();
            sb.AppendLine("[PID 文件与状态标记]");
            string pidPath = Path.Combine(baseDir, "runtime", "manager.pid");
            try
            {
                string pid = File.Exists(pidPath) ? DiagnosticReportBuilder.OneLine(File.ReadAllText(pidPath), "") : "<不存在>";
                sb.AppendLine("runtime\\manager.pid：" + pid);
            }
            catch (Exception ex) { sb.AppendLine("runtime\\manager.pid：读取失败（" + ex.Message + "）"); }
            sb.AppendLine("runtime\\user-stopped.flag：" + (File.Exists(Path.Combine(baseDir, "runtime", "user-stopped.flag")) ? "存在（代理被主动停止）" : "不存在"));
            sb.AppendLine();
            sb.AppendLine("[相关进程]");
            AppendProcesses(sb, "GitHubProxy");
            AppendProcesses(sb, "Watchdog");
            AppendProcesses(sb, "warp-plus");
            return sb.ToString();
        }

        static void AppendProcesses(StringBuilder sb, string name)
        {
            Process[] list = null;
            try
            {
                list = Process.GetProcessesByName(name);
                if (list.Length == 0) { sb.AppendLine(name + "：未运行"); return; }
                for (int i = 0; i < list.Length; i++)
                {
                    string start = "";
                    try { start = list[i].StartTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture); } catch { }
                    sb.AppendLine(name + "：pid=" + list[i].Id.ToString(CultureInfo.InvariantCulture) + (start.Length > 0 ? "，启动于 " + start : ""));
                }
            }
            catch (Exception ex) { sb.AppendLine(name + "：枚举失败（" + ex.Message + "）"); }
            finally
            {
                if (list != null)
                {
                    for (int i = 0; i < list.Length; i++) { try { list[i].Dispose(); } catch { } }
                }
            }
        }
    }
}
