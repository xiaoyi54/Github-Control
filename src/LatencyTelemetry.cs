using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubProxy
{
    public sealed class LatencySample
    {
        public DateTimeOffset At;
        public bool ManagerRunning;
        public bool PacActive;
        public bool Skipped;
        public bool ProxyOk;
        public double ProxyMs;
        public bool WarpOk;
        public double WarpMs;
        public bool GitHubOk;
        public double GitHubMs;
        public double GitHubSocksMs;
        public double GitHubTlsMs;
        public double GitHubHttpMs;
        public string WarpError = "";
        public string GitHubError = "";
    }

    public enum LatencyMetric
    {
        Proxy = 0,
        Warp = 1,
        GitHub = 2
    }

    public static class LatencyMetrics
    {
        public static void Read(LatencySample sample, LatencyMetric metric, out bool ok, out double ms)
        {
            if (sample == null) { ok = false; ms = 0; return; }
            switch (metric)
            {
                case LatencyMetric.Warp: ok = sample.WarpOk; ms = sample.WarpMs; break;
                case LatencyMetric.GitHub: ok = sample.GitHubOk; ms = sample.GitHubMs; break;
                default: ok = sample.ProxyOk; ms = sample.ProxyMs; break;
            }
        }
    }

    // One TSV line per sample: at=...<TAB>manager=1<TAB>... Keys make older/newer
    // files partially readable and ignore unknown fields instead of failing.
    public static class LatencySampleCodec
    {
        const int MaxErrorChars = 200;

        public static string Format(LatencySample s)
        {
            if (s == null) throw new ArgumentNullException("s");
            StringBuilder sb = new StringBuilder(256);
            Append(sb, "at", s.At.ToString("o", CultureInfo.InvariantCulture));
            AppendFlag(sb, "manager", s.ManagerRunning);
            AppendFlag(sb, "pac", s.PacActive);
            AppendFlag(sb, "skip", s.Skipped);
            AppendFlag(sb, "proxy_ok", s.ProxyOk);
            Append(sb, "proxy_ms", Number(s.ProxyMs));
            AppendFlag(sb, "warp_ok", s.WarpOk);
            Append(sb, "warp_ms", Number(s.WarpMs));
            AppendFlag(sb, "gh_ok", s.GitHubOk);
            Append(sb, "gh_ms", Number(s.GitHubMs));
            Append(sb, "gh_socks_ms", Number(s.GitHubSocksMs));
            Append(sb, "gh_tls_ms", Number(s.GitHubTlsMs));
            Append(sb, "gh_http_ms", Number(s.GitHubHttpMs));
            Append(sb, "warp_error", Sanitize(s.WarpError, MaxErrorChars));
            Append(sb, "gh_error", Sanitize(s.GitHubError, MaxErrorChars));
            return sb.ToString();
        }

        public static bool TryParse(string line, out LatencySample sample)
        {
            sample = null;
            if (string.IsNullOrWhiteSpace(line)) return false;
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            string[] parts = line.Split('\t');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                map[part.Substring(0, eq)] = part.Substring(eq + 1);
            }
            string atText;
            DateTimeOffset at;
            if (!map.TryGetValue("at", out atText)) return false;
            if (!DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.None, out at)) return false;
            LatencySample s = new LatencySample();
            s.At = at;
            s.ManagerRunning = Flag(map, "manager");
            s.PacActive = Flag(map, "pac");
            s.Skipped = Flag(map, "skip");
            s.ProxyOk = Flag(map, "proxy_ok");
            s.ProxyMs = Number(map, "proxy_ms");
            s.WarpOk = Flag(map, "warp_ok");
            s.WarpMs = Number(map, "warp_ms");
            s.GitHubOk = Flag(map, "gh_ok");
            s.GitHubMs = Number(map, "gh_ms");
            s.GitHubSocksMs = Number(map, "gh_socks_ms");
            s.GitHubTlsMs = Number(map, "gh_tls_ms");
            s.GitHubHttpMs = Number(map, "gh_http_ms");
            s.WarpError = Text(map, "warp_error");
            s.GitHubError = Text(map, "gh_error");
            sample = s;
            return true;
        }

        static void Append(StringBuilder sb, string key, string value)
        {
            if (sb.Length > 0) sb.Append('\t');
            sb.Append(key).Append('=').Append(value ?? "");
        }

        static void AppendFlag(StringBuilder sb, string key, bool value) { Append(sb, key, value ? "1" : "0"); }

        static string Number(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) value = 0;
            return Math.Round(value, 1).ToString("0.#", CultureInfo.InvariantCulture);
        }

        static string Sanitize(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value)) return "";
            StringBuilder sb = new StringBuilder(Math.Min(value.Length, maxChars));
            for (int i = 0; i < value.Length && sb.Length < maxChars; i++)
            {
                char c = value[i];
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            return sb.ToString();
        }

        static bool Flag(Dictionary<string, string> map, string key)
        {
            string value;
            return map.TryGetValue(key, out value) && (value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
        }

        static double Number(Dictionary<string, string> map, string key)
        {
            string value;
            double parsed;
            if (map.TryGetValue(key, out value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                && !double.IsNaN(parsed) && !double.IsInfinity(parsed) && parsed >= 0)
                return parsed;
            return 0;
        }

        static string Text(Dictionary<string, string> map, string key)
        {
            string value;
            return map.TryGetValue(key, out value) ? (value ?? "") : "";
        }
    }

    // Bounded ring buffer. Snapshot is a copy so UI paint never races the sampler.
    public sealed class LatencyHistory
    {
        readonly object gate = new object();
        readonly Queue<LatencySample> samples;
        readonly int capacity;

        public LatencyHistory(int capacity)
        {
            this.capacity = Math.Max(1, capacity);
            samples = new Queue<LatencySample>(this.capacity);
        }

        public int Capacity { get { return capacity; } }

        public int Count
        {
            get { lock (gate) return samples.Count; }
        }

        public void Add(LatencySample sample)
        {
            if (sample == null) return;
            lock (gate)
            {
                samples.Enqueue(sample);
                while (samples.Count > capacity) samples.Dequeue();
            }
        }

        public List<LatencySample> Snapshot()
        {
            lock (gate) return new List<LatencySample>(samples);
        }

        public LatencySample Latest
        {
            get
            {
                lock (gate)
                {
                    if (samples.Count == 0) return null;
                    return new List<LatencySample>(samples)[samples.Count - 1];
                }
            }
        }
    }

    public sealed class LatencyStats
    {
        public int Samples;
        public int OkCount;
        public double AvgMs;
        public double MinMs;
        public double MaxMs;
        public double LastMs;

        public double SuccessRatePercent
        {
            get { return Samples == 0 ? 0 : OkCount * 100.0 / Samples; }
        }
    }

    public static class LatencyStatsCalculator
    {
        // Samples taken while the manager was stopped are not probe failures:
        // they are skipped so a paused dashboard does not drag the success rate down.
        public static LatencyStats Compute(IList<LatencySample> samples, LatencyMetric metric)
        {
            LatencyStats stats = new LatencyStats();
            if (samples == null) return stats;
            double sum = 0, min = double.MaxValue, max = 0, last = 0;
            int attempted = 0, okCount = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                LatencySample s = samples[i];
                if (s == null || s.Skipped || !s.ManagerRunning) continue;
                attempted++;
                bool ok;
                double ms;
                LatencyMetrics.Read(s, metric, out ok, out ms);
                if (!ok) continue;
                okCount++;
                sum += ms;
                if (ms < min) min = ms;
                if (ms > max) max = ms;
                last = ms;
            }
            stats.Samples = attempted;
            stats.OkCount = okCount;
            if (okCount > 0)
            {
                stats.AvgMs = sum / okCount;
                stats.MinMs = min;
                stats.MaxMs = max;
                stats.LastMs = last;
            }
            return stats;
        }
    }

    public static class LatencyHistoryFile
    {
        public static List<LatencySample> Load(string path, DateTimeOffset now, TimeSpan maxAge, int maxSamples)
        {
            List<LatencySample> list = new List<LatencySample>();
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return list;
                string[] lines = File.ReadAllLines(path, new UTF8Encoding(false));
                for (int i = 0; i < lines.Length; i++)
                {
                    LatencySample sample;
                    if (!LatencySampleCodec.TryParse(lines[i], out sample)) continue;
                    if (maxAge > TimeSpan.Zero)
                    {
                        TimeSpan age = now - sample.At;
                        if (age > maxAge || age < TimeSpan.FromMinutes(-5)) continue;
                    }
                    list.Add(sample);
                }
            }
            catch
            {
                return new List<LatencySample>();
            }
            int cap = Math.Max(1, maxSamples);
            if (list.Count > cap) list = list.GetRange(list.Count - cap, cap);
            return list;
        }

        public static void Save(string path, IList<LatencySample> samples)
        {
            if (string.IsNullOrEmpty(path)) return;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            StringBuilder sb = new StringBuilder();
            if (samples != null)
            {
                for (int i = 0; i < samples.Count; i++)
                {
                    if (samples[i] == null) continue;
                    sb.Append(LatencySampleCodec.Format(samples[i])).Append('\n');
                }
            }
            string temp = path + ".tmp";
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch
            {
                File.Copy(temp, path, true);
                try { File.Delete(temp); } catch { }
            }
        }
    }

    public static class LatencyPresentation
    {
        public static string FormatMs(double ms)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0) return "—";
            if (ms < 1.0) return "<1 ms";
            if (ms < 10.0) return Math.Round(ms, 1).ToString("0.0", CultureInfo.InvariantCulture) + " ms";
            return Math.Round(ms, 0).ToString("0", CultureInfo.InvariantCulture) + " ms";
        }

        public static string ValueText(LatencySample sample, LatencyMetric metric)
        {
            if (sample == null || sample.Skipped || !sample.ManagerRunning) return "—";
            bool ok;
            double ms;
            LatencyMetrics.Read(sample, metric, out ok, out ms);
            return ok ? FormatMs(ms) : "失败";
        }

        public static string StatsText(LatencyStats stats)
        {
            if (stats == null || stats.Samples == 0) return "暂无样本";
            if (stats.OkCount == 0) return "成功率 0% · 最近 " + stats.Samples.ToString(CultureInfo.InvariantCulture) + " 次";
            return "平均 " + FormatMs(stats.AvgMs) + " · 最高 " + FormatMs(stats.MaxMs) + " · 成功 " + FormatPercent(stats.SuccessRatePercent);
        }

        public static string FormatPercent(double percent)
        {
            if (percent >= 99.95) return "100%";
            if (percent <= 0) return "0%";
            return percent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        }

        public static string Headline(bool managerRunning, bool pacActive, LatencySample latest, int intervalMs)
        {
            if (!managerRunning) return "代理未运行 · 在托盘菜单中启动代理后会自动继续采样";
            if (latest == null) return "正在等待首次采样…";
            string text = "实时采样中 · 每 " + Math.Max(1, (int)Math.Round(intervalMs / 1000.0)).ToString(CultureInfo.InvariantCulture) + " 秒刷新";
            if (pacActive) return text;
            return text + " · 系统 PAC 未启用";
        }
    }

    public static class LatencyProbe
    {
        public const int LocalProxyTimeoutMs = 1500;
        public const int WarpTimeoutMs = 5000;
        public const int GitHubTimeoutMs = 8000;

        public static async Task<LatencySample> SampleAsync(ProxyOptions options, bool managerRunning, bool pacActive, CancellationToken token)
        {
            LatencySample sample = new LatencySample();
            sample.At = DateTimeOffset.Now;
            sample.ManagerRunning = managerRunning;
            sample.PacActive = pacActive;
            if (!managerRunning)
            {
                sample.Skipped = true;
                return sample;
            }

            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                sample.ProxyOk = await LocalProxyProbe.CheckAsync(options.HttpPort, LocalProxyTimeoutMs, token);
            }
            catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; sample.ProxyOk = false; }
            catch { sample.ProxyOk = false; }
            watch.Stop();
            sample.ProxyMs = watch.Elapsed.TotalMilliseconds;

            ProbeResult warp = null;
            try { warp = await HealthProbe.CheckWarpAsync(options.SocksPort, WarpTimeoutMs, token); }
            catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; }
            if (warp != null)
            {
                sample.WarpOk = warp.Ok;
                sample.WarpMs = warp.TotalMs;
                if (!warp.Ok) sample.WarpError = JoinError(warp.Category, warp.Detail);
            }
            else
            {
                sample.WarpOk = false;
                sample.WarpError = "timeout: WARP probe was canceled";
            }

            if (!sample.WarpOk)
            {
                sample.GitHubOk = false;
                sample.GitHubError = "skipped: WARP probe failed";
                return sample;
            }

            ProbeResult github = null;
            try { github = await HealthProbe.CheckGitHubAsync(options.SocksPort, GitHubTimeoutMs, token); }
            catch (OperationCanceledException) { if (token.IsCancellationRequested) throw; }
            if (github != null)
            {
                sample.GitHubOk = github.Ok;
                sample.GitHubMs = github.TotalMs;
                sample.GitHubSocksMs = github.SocksMs;
                sample.GitHubTlsMs = github.TlsMs;
                sample.GitHubHttpMs = github.HttpMs;
                if (!github.Ok) sample.GitHubError = JoinError(github.Category, github.Detail);
            }
            else
            {
                sample.GitHubOk = false;
                sample.GitHubError = "timeout: GitHub probe was canceled";
            }
            return sample;
        }

        public static LatencySample ErrorSample(DateTimeOffset at, bool managerRunning, bool pacActive, string category, string detail)
        {
            LatencySample sample = new LatencySample();
            sample.At = at;
            sample.ManagerRunning = managerRunning;
            sample.PacActive = pacActive;
            if (!managerRunning) { sample.Skipped = true; return sample; }
            sample.WarpError = JoinError(category, detail);
            sample.GitHubError = "skipped: WARP probe failed";
            return sample;
        }

        static string JoinError(string category, string detail)
        {
            string c = category ?? "";
            string d = detail ?? "";
            if (c.Length == 0) return d;
            if (d.Length == 0) return c;
            return c + ": " + d;
        }
    }

    // Samples only while the dashboard is open. The tray keeps its light 2-second
    // local health check; this loop adds the real WARP/GitHub probes at 3 seconds.
    public sealed class LatencyMonitor : IDisposable
    {
        public const int DefaultIntervalMs = 3000;
        public const int DefaultCapacity = 120;
        public static readonly TimeSpan RestoreMaxAge = TimeSpan.FromMinutes(15);

        readonly ProxyOptions options;
        readonly Func<bool> managerRunning;
        readonly Func<bool> pacActive;
        readonly string historyFile;
        readonly int intervalMs;
        readonly LatencyHistory history;
        CancellationTokenSource lifetime;
        Task loop;
        bool disposed;

        public LatencyMonitor(ProxyOptions options, Func<bool> managerRunning, Func<bool> pacActive, string historyFile, int intervalMs, int capacity)
        {
            this.options = options ?? new ProxyOptions();
            this.managerRunning = managerRunning ?? delegate { return false; };
            this.pacActive = pacActive ?? delegate { return false; };
            this.historyFile = historyFile;
            this.intervalMs = Math.Max(500, intervalMs);
            history = new LatencyHistory(Math.Max(1, capacity));
            if (!string.IsNullOrEmpty(historyFile))
            {
                List<LatencySample> restored = LatencyHistoryFile.Load(historyFile, DateTimeOffset.Now, RestoreMaxAge, history.Capacity);
                for (int i = 0; i < restored.Count; i++) history.Add(restored[i]);
            }
        }

        public LatencyHistory History { get { return history; } }
        public int IntervalMs { get { return intervalMs; } }

        public void Start()
        {
            if (disposed) throw new ObjectDisposedException("LatencyMonitor");
            if (loop != null) return;
            lifetime = new CancellationTokenSource();
            CancellationToken token = lifetime.Token;
            loop = Task.Run(new Func<Task>(delegate { return RunAsync(token); }));
        }

        async Task RunAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                LatencySample sample = null;
                bool running = false;
                try
                {
                    running = managerRunning();
                    bool pac = pacActive();
                    sample = await LatencyProbe.SampleAsync(options, running, pac, token);
                }
                catch (OperationCanceledException) { if (token.IsCancellationRequested) break; }
                catch (Exception ex)
                {
                    sample = LatencyProbe.ErrorSample(DateTimeOffset.Now, running, false, "probe_error", ex.Message);
                }
                if (token.IsCancellationRequested) break;
                if (sample != null)
                {
                    history.Add(sample);
                    Persist();
                }
                try { await Task.Delay(intervalMs, token); }
                catch (OperationCanceledException) { break; }
            }
        }

        void Persist()
        {
            if (string.IsNullOrEmpty(historyFile)) return;
            try { LatencyHistoryFile.Save(historyFile, history.Snapshot()); }
            catch { }
        }

        public void Stop()
        {
            if (lifetime != null) { try { lifetime.Cancel(); } catch { } }
            if (loop != null) { try { loop.Wait(2000); } catch { } }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Stop();
            if (lifetime != null) { try { lifetime.Dispose(); } catch { } lifetime = null; }
            loop = null;
        }
    }
}
