using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GitHubProxy;

namespace GitHubProxyTests
{
    static class SelfTest
    {
        static int checks;
        static int failures;
        static string tempRoot;

        static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--write-pac")
            {
                File.WriteAllText(args[1], GitHubHosts.BuildPac(18086), new UTF8Encoding(false));
                return 0;
            }
            if (args.Length == 3 && args[0] == "--verify-warp")
            {
                string error;
                bool ok = WarpInstaller.EnsureInstalled(args[1], args[2], out error);
                Console.WriteLine(ok ? "warp_verify=ok" : "warp_verify=fail " + error);
                return ok ? 0 : 1;
            }
            if (args.Length == 5 && args[0] == "--live-warp")
            {
                int livePort;
                if (!int.TryParse(args[4], out livePort)) return 2;
                return LiveWarp(args[1], args[2], args[3], livePort);
            }

            tempRoot = Path.Combine(AppPaths.BaseDir, "selftest-tmp");
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            Directory.CreateDirectory(tempRoot);
            AppLog.Initialize(Path.Combine(tempRoot, "selftest.log"), 0, 1, LogLevel.Warn);
            try
            {
                TestRoutingAndPac();
                TestBufferPool();
                TestRestartPolicy();
                TestLogging();
                TestProxyBackup();
                TestSystemProxyManager();
                TestProcessIdentity();
                TestProxyServerDirectAndLimits();
                TestProxyServerSocksRoute();
                TestProxyServerFailurePath();
                TestWarpPin();
                TestTrayPresentation();
                TestLatencyTelemetry();
                TestDiagnostics();
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("EXCEPTION " + ex);
            }
            finally
            {
                AppLog.Current.Close();
                try { Directory.Delete(tempRoot, true); } catch { }
            }
            Console.WriteLine("SUMMARY checks=" + checks + " failures=" + failures);
            return failures == 0 ? 0 : 1;
        }

        static void Check(bool condition, string name)
        {
            checks++;
            if (!condition)
            {
                failures++;
                Console.WriteLine("FAIL " + name);
            }
            else
            {
                Console.WriteLine("PASS " + name);
            }
        }

        static string NewDir(string name)
        {
            string dir = Path.Combine(tempRoot, name);
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void TestRoutingAndPac()
        {
            Check(GitHubHosts.IsGitHubHost("github.com"), "route github.com");
            Check(GitHubHosts.IsGitHubHost("api.github.com"), "route api.github.com");
            Check(GitHubHosts.IsGitHubHost("API.GitHub.COM."), "route uppercase/trailing dot");
            Check(GitHubHosts.IsGitHubHost("raw.githubusercontent.com"), "route raw.githubusercontent.com");
            Check(!GitHubHosts.IsGitHubHost("notgithub.com"), "do not route notgithub.com");
            Check(!GitHubHosts.IsGitHubHost("github.com.evil.test"), "do not route github.com.evil.test");
            Check(!GitHubHosts.IsGitHubHost("example.com"), "do not route example.com");
            string pac = GitHubHosts.BuildPac(18086);
            Check(pac.Contains("function FindProxyForURL(url, host)"), "PAC defines FindProxyForURL");
            Check(pac.Contains("return \"DIRECT\";"), "PAC defaults to DIRECT");
            Check(pac.Contains("\"ghcr.io\""), "PAC includes ghcr.io");
            Check(pac.Contains("PROXY 127.0.0.1:18086; DIRECT"), "PAC uses configured local proxy with direct fallback");
        }

        // Opt-in live check: starts the pinned warp-plus on a test SOCKS port only.
        // It never changes the registry or system proxy settings.
        static int LiveWarp(string warpExe, string pinFile, string workDir, int socksPort)
        {
            Directory.CreateDirectory(workDir);
            AppLog.Initialize(Path.Combine(workDir, "live-warp.log"), 0, 1, LogLevel.Info);
            WarpManager warp = null;
            ProxyServer proxy = null;
            try
            {
                string installError;
                if (!WarpInstaller.EnsureInstalled(warpExe, pinFile, out installError))
                {
                    Console.WriteLine("warp_install=fail " + installError);
                    return 1;
                }
                ProxyOptions options = new ProxyOptions();
                options.HttpPort = 0;
                options.SocksPort = socksPort;
                options.ConnectBudgetMs = 15000;
                options.ConnectAttemptTimeoutMs = 8000;
                warp = new WarpManager(workDir, Path.Combine(workDir, "runtime"), Path.Combine(workDir, "cache"), warpExe, options, 25000);
                bool started = warp.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine("warp_start=" + started);
                if (!started) return 1;

                ProbeResult warpProbe = null;
                for (int i = 0; i < 3; i++)
                {
                    warpProbe = HealthProbe.CheckWarpAsync(socksPort, 8000, CancellationToken.None).GetAwaiter().GetResult();
                    if (warpProbe.Ok) break;
                    Thread.Sleep(1000);
                }
                Console.WriteLine("warp_probe=" + (warpProbe.Ok ? "ok" : "fail") + " category=" + warpProbe.Category + " elapsed_ms=" + warpProbe.TotalMs + (warpProbe.Ok ? "" : " detail=" + warpProbe.Detail));
                Check(warpProbe.Ok, "live WARP tunnel probe");

                ProbeResult githubProbe = HealthProbe.CheckGitHubAsync(socksPort, 15000, CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine("github_probe=" + (githubProbe.Ok ? "ok" : "fail") + " category=" + githubProbe.Category + " elapsed_ms=" + githubProbe.TotalMs + " socks_ms=" + githubProbe.SocksMs + " tls_ms=" + githubProbe.TlsMs + " http_ms=" + githubProbe.HttpMs + " detail=" + githubProbe.Detail);
                Check(githubProbe.Ok, "live GitHub reachability probe over WARP");

                proxy = new ProxyServer(options);
                proxy.Start();
                string response = SendThroughProxy(proxy.Port, "GET http://github.com/ HTTP/1.1\r\nHost: github.com\r\nUser-Agent: GitHub-Control-Test\r\nConnection: close\r\n\r\n");
                string firstLine = response.Split(new string[] { "\r\n" }, StringSplitOptions.None)[0];
                Console.WriteLine("proxy_github_status=" + firstLine);
                bool proxyOk = firstLine.Contains(" 200 ") || firstLine.Contains(" 301 ") || firstLine.Contains(" 302 ");
                Check(proxyOk, "real proxy routes github.com through the live WARP tunnel");
                Check(proxy.WarpSucceeded >= 1, "live WARP success counter increments");
                return (warpProbe.Ok && githubProbe.Ok && proxyOk) ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine("LIVE ERROR " + ex);
                return 1;
            }
            finally
            {
                if (proxy != null) { try { proxy.Stop(); } catch { } }
                if (warp != null) { try { warp.KillOwned(); } catch { } }
                AppLog.Current.Close();
            }
        }

        static void TestBufferPool()
        {
            BufferPool pool = new BufferPool(64, 2);
            byte[] first = pool.Rent();
            first[0] = 42;
            pool.Return(first);
            byte[] second = pool.Rent();
            Check(ReferenceEquals(first, second), "buffer pool reuses returned buffer");
            Check(second[0] == 0, "buffer pool clears sensitive bytes");
            Check(pool.ReusedCount == 1 && pool.RentedCount == 2, "buffer pool counters");
            pool.Return(second);
            pool.Return(pool.Rent());
            pool.Return(pool.Rent());
            Check(pool.RetainedCount <= 2, "buffer pool retention cap");
        }

        static void TestRestartPolicy()
        {
            RestartPolicy policy = new RestartPolicy(TimeSpan.FromSeconds(10), 3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(30));
            DateTime t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            int wait;
            Check(policy.TryTake(t0, out wait), "restart first attempt allowed");
            Check(!policy.TryTake(t0, out wait) && wait == 1000, "restart cooldown after first attempt");
            Check(policy.TryTake(t0.AddSeconds(1), out wait), "restart second attempt after cooldown");
            Check(!policy.TryTake(t0.AddMilliseconds(1500), out wait) && wait == 1500, "exponential cooldown after second attempt");
            Check(policy.TryTake(t0.AddSeconds(3), out wait), "restart third attempt");
            Check(!policy.TryTake(t0.AddSeconds(7), out wait) && wait == 30000, "restart limit enters long pause");
            Check(!policy.TryTake(t0.AddSeconds(20), out wait) && wait > 0, "restart stays paused");
            Check(policy.TryTake(t0.AddSeconds(37), out wait), "restart allowed after pause");
        }

        static void TestLogging()
        {
            string dir = NewDir("log");
            string path = Path.Combine(dir, "test.log");
            AppLog log = new AppLog(path, 600, 2, LogLevel.Debug);
            for (int i = 0; i < 150; i++) log.Write(LogLevel.Info, "line " + i + " 0123456789abcdefghij");
            log.Close();
            Check(File.Exists(path), "log base file exists");
            Check(File.Exists(path + ".1"), "log rotated file 1 exists");
            Check(File.Exists(path + ".2"), "log rotated file 2 exists");
            Check(!File.Exists(path + ".3"), "log retention removes older file");
            Check(new FileInfo(path).Length <= 600, "active log bounded by max bytes");
            Check(new FileInfo(path + ".1").Length <= 600, "rotated log bounded by max bytes");
            string dirty = "url=https://alice:hunter2@example.com/a?token=abc123&x=1 password=hunter2 Bearer eyJabc.def.ghi key=mykey";
            string clean = AppLog.Redact(dirty);
            Check(clean.Contains("[redacted]"), "log redaction marker present");
            Check(!clean.Contains("hunter2") && !clean.Contains("abc123") && !clean.Contains("eyJabc") && !clean.Contains("mykey"), "log redaction removes credentials");
            AppLog silent = new AppLog(Path.Combine(dir, "silent.log"), 1000, 1, LogLevel.Error);
            silent.Write(LogLevel.Info, "should not be written");
            silent.Close();
            Check(!File.Exists(Path.Combine(dir, "silent.log")), "log level filters info messages");
        }

        static void TestProxyBackup()
        {
            ProxySnapshot snapshot = new ProxySnapshot();
            snapshot.Set("ProxyEnable", new ProxyValue(ProxyValueKind.DWord, "0"));
            snapshot.Set("ProxyServer", new ProxyValue(ProxyValueKind.String, "corp-proxy:8080"));
            snapshot.Set("ProxyOverride", new ProxyValue(ProxyValueKind.String, "<local>;*.corp"));
            snapshot.Set("AutoConfigURL", new ProxyValue(ProxyValueKind.Missing, null));
            snapshot.Set("AutoDetect", new ProxyValue(ProxyValueKind.DWord, "1"));
            string serialized = ProxyBackup.Serialize(snapshot);
            ProxySnapshot parsed;
            bool legacy;
            Check(ProxyBackup.TryParse(serialized, out parsed, out legacy) == ProxyBackupLoadStatus.Loaded && !legacy, "v2 backup roundtrip");
            Check(parsed.GetString("ProxyServer") == "corp-proxy:8080", "backup preserves ProxyServer");
            Check(parsed.Get("AutoConfigURL").Kind == ProxyValueKind.Missing, "backup preserves missing AutoConfigURL");
            Check(parsed.GetString("AutoDetect") == "1", "backup preserves AutoDetect");

            Check(ProxyBackup.TryParse("not a backup", out parsed, out legacy) == ProxyBackupLoadStatus.Invalid, "invalid backup rejected");
            Check(ProxyBackup.TryParse(serialized.Replace("ProxyEnable|D|0|", "ProxyEnable|D|x|"), out parsed, out legacy) == ProxyBackupLoadStatus.Invalid, "bad DWORD backup rejected");
            Check(ProxyBackup.TryParse(serialized + "ProxyEnable|D|0|\n", out parsed, out legacy) == ProxyBackupLoadStatus.Invalid, "duplicate backup key rejected");

            string old = "ProxyEnable=0\nProxyServer=10.0.0.1:8080\nProxyOverride=\nAutoConfigURL=\n";
            Check(ProxyBackup.TryParse(old, out parsed, out legacy) == ProxyBackupLoadStatus.Loaded && legacy, "v1 legacy backup parsed");
            Check(parsed.GetString("ProxyServer") == "10.0.0.1:8080", "legacy backup ProxyServer");
            Check(parsed.Get("AutoConfigURL").Kind == ProxyValueKind.Missing, "legacy empty value maps to missing");
            Check(parsed.Get("AutoDetect").Kind == ProxyValueKind.Missing, "legacy backup leaves AutoDetect untouched");
        }

        static void TestSystemProxyManager()
        {
            string dir = NewDir("sysproxy1");
            FakeRegistry registry = new FakeRegistry();
            SystemProxyManager manager = CreateManager(dir, registry);
            string originalServer = registry.GetString("ProxyServer");
            ProxyApplyResult applied = manager.Apply();
            Check(applied == ProxyApplyResult.Applied, "apply PAC succeeds");
            Check(registry.GetAutoConfigUrl() == manager.ExpectedPacUrl, "AutoConfigURL points to our PAC");
            Check(manager.ExpectedPacUrl == "http://127.0.0.1:18086/github-control.pac", "PAC is served from local HTTP URL (not file://)");
            Check(registry.GetString("ProxyServer") == originalServer && registry.GetString("ProxyEnable") == "0", "apply does not alter static proxy fields");
            Check(File.Exists(Path.Combine(dir, "proxy-backup.txt")), "backup file written");
            registry.SetProxyServer("user-changed:9999");
            ProxyRestoreResult restored = manager.Restore();
            Check(restored == ProxyRestoreResult.Restored, "restore succeeds");
            Check(registry.GetAutoConfigUrl() == null, "restore removes our AutoConfigURL");
            Check(registry.GetString("ProxyServer") == "user-changed:9999", "restore preserves user static proxy change");
            Check(!File.Exists(Path.Combine(dir, "proxy-backup.txt")), "backup removed after restore");

            // WPAD auto-detect must be paused while our PAC is active, then restored.
            string autoDir = NewDir("sysproxy-autodetect");
            FakeRegistry autoRegistry = new FakeRegistry();
            autoRegistry.SetAutoDetect("1");
            SystemProxyManager autoManager = CreateManager(autoDir, autoRegistry);
            Check(autoManager.Apply() == ProxyApplyResult.Applied, "apply with auto-detect enabled");
            Check(autoRegistry.GetAutoConfigUrl() == autoManager.ExpectedPacUrl, "PAC active with original auto-detect");
            Check(autoRegistry.GetString("AutoDetect") == "0", "auto-detect temporarily disabled while PAC active");
            ProxySnapshot autoBackup;
            bool autoLegacy;
            Check(ProxyBackup.TryLoad(Path.Combine(autoDir, "proxy-backup.txt"), out autoBackup, out autoLegacy) == ProxyBackupLoadStatus.Loaded && autoBackup.GetString("AutoDetect") == "1", "backup keeps original auto-detect");
            Check(autoManager.Restore() == ProxyRestoreResult.Restored, "restore after auto-detect pause");
            Check(autoRegistry.GetAutoConfigUrl() == null, "PAC removed after auto-detect pause");
            Check(autoRegistry.GetString("AutoDetect") == "1", "original auto-detect restored after exit");

            // Same restore path as a separate --restore process (no in-memory Apply state).
            string freshDir = NewDir("sysproxy-autodetect-restore");
            FakeRegistry freshRegistry = new FakeRegistry();
            freshRegistry.SetAutoDetect("1");
            SystemProxyManager freshApply = CreateManager(freshDir, freshRegistry);
            Check(freshApply.Apply() == ProxyApplyResult.Applied, "apply before fresh-process restore");
            SystemProxyManager freshRestore = CreateManager(freshDir, freshRegistry);
            Check(freshRestore.Restore() == ProxyRestoreResult.Restored, "fresh-process restore succeeds");
            Check(freshRegistry.GetAutoConfigUrl() == null && freshRegistry.GetString("AutoDetect") == "1", "fresh-process restore also restores auto-detect");

            // Turning auto-detect back on while active yields control, like any other manual proxy change.
            string autoTakeoverDir = NewDir("sysproxy-autodetect-takeover");
            FakeRegistry autoTakeoverRegistry = new FakeRegistry();
            autoTakeoverRegistry.SetAutoDetect("1");
            SystemProxyManager autoTakeover = CreateManager(autoTakeoverDir, autoTakeoverRegistry);
            Check(autoTakeover.Apply() == ProxyApplyResult.Applied, "apply before auto-detect takeover");
            autoTakeoverRegistry.SetAutoDetect("1");
            Check(autoTakeover.PollDetached(), "auto-detect takeover is detected");
            Check(autoTakeoverRegistry.GetAutoConfigUrl() == null && autoTakeoverRegistry.GetString("AutoDetect") == "1", "takeover leaves auto-detect on and our PAC removed");

            // Turning on a manual proxy while active: yield immediately, do not override it.
            string yieldDir = NewDir("sysproxy1b");
            FakeRegistry yieldRegistry = new FakeRegistry();
            SystemProxyManager yieldManager = CreateManager(yieldDir, yieldRegistry);
            Check(yieldManager.Apply() == ProxyApplyResult.Applied, "apply before manual proxy takeover");
            yieldRegistry.SetProxyServer("manual-proxy:7777");
            yieldRegistry.SetProxyEnable("1");
            Check(yieldManager.PollDetached(), "manual proxy takeover is detected");
            Check(yieldRegistry.GetAutoConfigUrl() == null, "takeover releases our PAC");
            Check(yieldRegistry.GetString("ProxyEnable") == "1" && yieldRegistry.GetString("ProxyServer") == "manual-proxy:7777", "takeover keeps the user's manual proxy");
            Check(yieldManager.Restore() == ProxyRestoreResult.UserModified, "restore after takeover leaves user settings alone");
            Check(yieldRegistry.GetAutoConfigUrl() == null && yieldRegistry.GetString("ProxyServer") == "manual-proxy:7777", "user settings still intact at exit");

            // Existing PAC must never be overwritten.
            string conflictDir = NewDir("sysproxy2");
            FakeRegistry conflictRegistry = new FakeRegistry();
            conflictRegistry.SetAutoConfigUrl("http://corp.invalid/proxy.pac");
            SystemProxyManager conflictManager = CreateManager(conflictDir, conflictRegistry);
            ProxyApplyResult conflict = conflictManager.Apply();
            Check(conflict == ProxyApplyResult.ConflictUserAutoConfig, "apply refuses to overwrite user PAC");
            Check(conflictRegistry.GetAutoConfigUrl() == "http://corp.invalid/proxy.pac", "user PAC left unchanged");
            Check(!File.Exists(Path.Combine(conflictDir, "proxy-backup.txt")), "no backup when conflict");

            // Another active manual proxy must not be silently bypassed by our PAC.
            string staticDir = NewDir("sysproxy2b");
            FakeRegistry staticRegistry = new FakeRegistry();
            staticRegistry.SetProxyEnable("1");
            staticRegistry.SetProxyServer("corp.invalid:8080");
            SystemProxyManager staticManager = CreateManager(staticDir, staticRegistry);
            Check(staticManager.Apply() == ProxyApplyResult.ConflictUserStaticProxy, "apply refuses to override active manual proxy");
            Check(staticRegistry.GetAutoConfigUrl() == null && staticRegistry.GetString("ProxyServer") == "corp.invalid:8080", "manual proxy settings left unchanged");
            staticRegistry.SetProxyEnable("0");
            Check(staticManager.Apply() == ProxyApplyResult.Applied, "apply succeeds after user disables manual proxy");
            staticManager.Restore();

            // Missing backup: only remove our own PAC URL, never clear other values.
            string missingDir = NewDir("sysproxy3");
            FakeRegistry missingRegistry = new FakeRegistry();
            missingRegistry.SetProxyServer("keep-me:8080");
            SystemProxyManager missingManager = CreateManager(missingDir, missingRegistry);
            Check(missingManager.Apply() == ProxyApplyResult.Applied, "apply before backup loss");
            File.Delete(Path.Combine(missingDir, "proxy-backup.txt"));
            Check(missingManager.Restore() == ProxyRestoreResult.Restored, "restore works without backup");
            Check(missingRegistry.GetAutoConfigUrl() == null, "missing backup still removes only our PAC");
            Check(missingRegistry.GetString("ProxyServer") == "keep-me:8080", "missing backup does not clear ProxyServer");

            // External change while running: detach and leave the new setting alone.
            string detachDir = NewDir("sysproxy4");
            FakeRegistry detachRegistry = new FakeRegistry();
            SystemProxyManager detachManager = CreateManager(detachDir, detachRegistry);
            Check(detachManager.Apply() == ProxyApplyResult.Applied, "apply before external change");
            detachRegistry.SetAutoConfigUrl("http://other.invalid/new.pac");
            Check(detachManager.PollDetached(), "external change detected");
            Check(detachManager.Detached, "manager marks itself detached");
            Check(detachManager.Restore() == ProxyRestoreResult.UserModified, "restore leaves user PAC alone");
            Check(detachRegistry.GetAutoConfigUrl() == "http://other.invalid/new.pac", "external PAC preserved");

            // Crash recovery: a fresh manager adopts the existing backup and still cleans up.
            string crashDir = NewDir("sysproxy5");
            FakeRegistry crashRegistry = new FakeRegistry();
            SystemProxyManager first = CreateManager(crashDir, crashRegistry);
            Check(first.Apply() == ProxyApplyResult.Applied, "apply before simulated crash");
            string backupBefore = File.ReadAllText(Path.Combine(crashDir, "proxy-backup.txt"));
            SystemProxyManager second = CreateManager(crashDir, crashRegistry);
            Check(second.Apply() == ProxyApplyResult.Applied, "crash recovery apply succeeds");
            Check(File.ReadAllText(Path.Combine(crashDir, "proxy-backup.txt")) == backupBefore, "crash recovery keeps original backup");
            Check(second.Restore() == ProxyRestoreResult.Restored, "crash recovery restore succeeds");
            Check(crashRegistry.GetAutoConfigUrl() == null, "crash recovery removes PAC");

            // Corrupt backup: refuse to modify a user's current settings.
            string invalidDir = NewDir("sysproxy6");
            FakeRegistry invalidRegistry = new FakeRegistry();
            File.WriteAllText(Path.Combine(invalidDir, "proxy-backup.txt"), "corrupt");
            SystemProxyManager invalidManager = CreateManager(invalidDir, invalidRegistry);
            Check(invalidManager.Apply() == ProxyApplyResult.BackupInvalid, "corrupt backup blocks apply");
            Check(invalidRegistry.GetAutoConfigUrl() == null, "corrupt backup leaves registry unchanged");

            // v1.0.0 residual static proxy is repaired before taking a new backup.
            string legacyDir = NewDir("sysproxy7");
            FakeRegistry legacyRegistry = new FakeRegistry();
            legacyRegistry.SetProxyEnable("1");
            legacyRegistry.SetProxyServer("127.0.0.1:18086");
            File.WriteAllText(Path.Combine(legacyDir, "proxy-backup.txt"),
                "ProxyEnable=0\nProxyServer=10.0.0.1:8080\nProxyOverride=<local>\nAutoConfigURL=\n");
            SystemProxyManager legacyManager = CreateManager(legacyDir, legacyRegistry);
            Check(legacyManager.RepairLegacyResidue(), "legacy residual static proxy repaired");
            Check(legacyRegistry.GetString("ProxyEnable") == "0" && legacyRegistry.GetString("ProxyServer") == "10.0.0.1:8080", "legacy residual restored to original");
            Check(!File.Exists(Path.Combine(legacyDir, "proxy-backup.txt")), "legacy backup consumed after repair");
            Check(legacyManager.Apply() == ProxyApplyResult.Applied, "apply after legacy repair");
            Check(legacyRegistry.GetAutoConfigUrl() == legacyManager.ExpectedPacUrl, "PAC applied after legacy repair");
            legacyManager.Restore();
            Check(legacyRegistry.GetString("ProxyServer") == "10.0.0.1:8080", "restore after legacy repair keeps original static proxy");
        }

        static SystemProxyManager CreateManager(string dir, IProxyRegistry registry)
        {
            return new SystemProxyManager(registry, "http://127.0.0.1:18086/github-control.pac", Path.Combine(dir, "proxy-backup.txt"), 18086);
        }

        static void TestProcessIdentity()
        {
            Process current = Process.GetCurrentProcess();
            string currentPath = current.MainModule.FileName;
            ProcessIdentityRecord record = ProcessIdentity.Capture(current, currentPath);
            string recordPath = Path.Combine(NewDir("proc"), "current.pid");
            ProcessIdentity.Write(recordPath, record);
            ProcessIdentityRecord loaded = ProcessIdentity.Read(recordPath);
            Check(loaded != null && loaded.Pid == current.Id, "process identity record roundtrip");
            Process matched;
            Check(ProcessIdentity.Matches(loaded, currentPath, out matched), "process identity matches own process");
            if (matched != null) matched.Dispose();
            Check(!ProcessIdentity.Matches(loaded, Path.Combine(tempRoot, "different.exe"), out matched), "process identity rejects different path");
            if (matched != null) matched.Dispose();
            loaded.StartUtcTicks += TimeSpan.TicksPerMinute;
            Check(!ProcessIdentity.Matches(loaded, currentPath, out matched), "process identity rejects wrong start time");

            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -Command Start-Sleep -Seconds 30");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process child = Process.Start(psi);
            try
            {
                string childPath = child.MainModule.FileName;
                ProcessIdentityRecord childRecord = ProcessIdentity.Capture(child, childPath);
                Check(!ProcessIdentity.KillVerified(childRecord, Path.Combine(tempRoot, "GitHubProxy.exe"), 1000), "wrong path is never killed");
                Thread.Sleep(200);
                Check(!child.HasExited, "child survives wrong-path kill attempt");
                Check(ProcessIdentity.KillVerified(childRecord, childPath, 3000), "verified owned child can be killed");
                Check(child.HasExited, "verified child actually exited");
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(); } catch { }
                try { child.Dispose(); } catch { }
            }
        }

        static void TestProxyServerDirectAndLimits()
        {
            SimpleHttpOrigin origin = new SimpleHttpOrigin();
            EchoServer echo = new EchoServer();
            ProxyOptions options = new ProxyOptions();
            options.HttpPort = 0;
            options.MaxConnections = 1;
            options.IdleTimeoutMs = 5000;
            options.HalfCloseGraceMs = 500;
            options.RouteOverride = delegate(string host) { return false; };
            ProxyServer proxy = new ProxyServer(options);
            proxy.Start();
            try
            {
                int proxyPort = proxy.Port;
                string pacResponse = SendThroughProxy(proxyPort, "GET /github-control.pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                Check(pacResponse.Contains("200 OK") && pacResponse.Contains("application/x-ns-proxy-autoconfig"), "local HTTP server serves PAC with correct content type");
                Check(pacResponse.Contains("PROXY 127.0.0.1:" + proxyPort + "; DIRECT"), "served PAC uses the actual bound proxy port");
                string direct = SendThroughProxy(proxyPort, "GET http://127.0.0.1:" + origin.Port + "/hello HTTP/1.1\r\nHost: 127.0.0.1:" + origin.Port + "\r\nProxy-Connection: keep-alive\r\nProxy-Authorization: Basic c2VjcmV0\r\nConnection: close\r\n\r\n");
                Check(direct.Contains("200 OK") && direct.Contains("origin:GET /hello HTTP/1.1"), "direct HTTP proxy forwarding works");
                Check(!direct.Contains("c2VjcmV0"), "proxy authorization header is not forwarded");
                Check(WaitUntil(delegate { return proxy.ActiveConnections == 0; }, 3000), "direct connection slot released");
                Check(proxy.DirectSucceeded >= 1, "direct success counter increments");
                Check(LocalProxyProbe.CheckAsync(proxyPort, 2000, CancellationToken.None).GetAwaiter().GetResult(), "local proxy health sentinel works");

                TcpClient tunnel = new TcpClient();
                tunnel.Connect(IPAddress.Loopback, proxyPort);
                NetworkStream tunnelStream = tunnel.GetStream();
                tunnelStream.ReadTimeout = 3000;
                tunnelStream.WriteTimeout = 3000;
                byte[] connect = Encoding.ASCII.GetBytes("CONNECT 127.0.0.1:" + echo.Port + " HTTP/1.1\r\nHost: 127.0.0.1:" + echo.Port + "\r\n\r\n");
                tunnelStream.Write(connect, 0, connect.Length);
                string connectResponse = ReadUntil(tunnel, "\r\n\r\n");
                Check(connectResponse.Contains("200 Connection Established"), "CONNECT tunnel established");
                Check(WaitUntil(delegate { return proxy.ActiveConnections == 1; }, 3000), "tunnel occupies the single connection slot");
                // Regression: HalfCloseGraceMs is a grace period after one direction closes,
                // not a maximum tunnel lifetime. Idle (no bytes) beyond 500 ms grace must survive
                // until the 5000 ms idle timeout.
                Thread.Sleep(900);
                Check(proxy.ActiveConnections == 1, "CONNECT tunnel survives past half-close grace while still open");
                byte[] ping = Encoding.ASCII.GetBytes("ping");
                tunnelStream.Write(ping, 0, ping.Length);
                byte[] echoed = new byte[4];
                int got = 0;
                while (got < 4)
                {
                    int n = tunnelStream.Read(echoed, got, 4 - got);
                    if (n <= 0) break;
                    got += n;
                }
                Check(got == 4 && Encoding.ASCII.GetString(echoed) == "ping", "CONNECT relay copies bytes both ways");

                string overloaded = SendThroughProxy(proxyPort, "GET http://127.0.0.1:" + origin.Port + "/overload HTTP/1.1\r\nHost: 127.0.0.1:" + origin.Port + "\r\nConnection: close\r\n\r\n");
                Check(overloaded.Contains("503 Service Unavailable"), "connection limit rejects excess upstream work");
                string health = SendThroughProxy(proxyPort, "GET http://github-control.invalid/__health HTTP/1.1\r\nHost: github-control.invalid\r\nConnection: close\r\n\r\n");
                Check(health.Contains("200 OK") && health.EndsWith("ok"), "health sentinel bypasses full-connection limit");
                Check(proxy.Rejected >= 1, "rejected counter increments");

                tunnel.Close();
                Check(WaitUntil(delegate { return proxy.ActiveConnections == 0; }, 5000), "closing tunnel releases the slot");
            }
            finally
            {
                proxy.Stop();
                origin.Dispose();
                echo.Dispose();
            }
        }

        static void TestProxyServerSocksRoute()
        {
            SimpleHttpOrigin origin = new SimpleHttpOrigin();
            FakeSocksServer socks = new FakeSocksServer();
            ProxyOptions options = new ProxyOptions();
            options.HttpPort = 0;
            options.SocksPort = socks.Port;
            options.IdleTimeoutMs = 5000;
            options.HalfCloseGraceMs = 500;
            options.RouteOverride = delegate(string host) { return string.Equals(host, "github.test", StringComparison.OrdinalIgnoreCase); };
            ProxyServer proxy = new ProxyServer(options);
            proxy.Start();
            try
            {
                string response = SendThroughProxy(proxy.Port, "GET http://github.test:" + origin.Port + "/via-socks HTTP/1.1\r\nHost: github.test:" + origin.Port + "\r\nConnection: close\r\n\r\n");
                Check(response.Contains("200 OK") && response.Contains("origin:GET /via-socks HTTP/1.1"), "SOCKS-routed HTTP request succeeds");
                Check(proxy.WarpSucceeded == 1, "WARP-routed success counter increments");
                Check(socks.LastHost == "github.test" && socks.LastPort == origin.Port, "SOCKS5 target host and port are preserved");
            }
            finally
            {
                proxy.Stop();
                origin.Dispose();
                socks.Dispose();
            }
        }

        static void TestProxyServerFailurePath()
        {
            int closedPort;
            TcpListener temp = new TcpListener(IPAddress.Loopback, 0);
            temp.Start();
            closedPort = ((IPEndPoint)temp.LocalEndpoint).Port;
            temp.Stop();

            ProxyOptions options = new ProxyOptions();
            options.HttpPort = 0;
            options.SocksPort = closedPort;
            options.MaxAttempts = 2;
            options.ConnectBudgetMs = 1500;
            options.ConnectAttemptTimeoutMs = 300;
            options.RetryBaseDelayMs = 20;
            options.RetryMaxDelayMs = 50;
            options.RouteOverride = delegate(string host) { return true; };
            ProxyServer proxy = new ProxyServer(options);
            proxy.Start();
            try
            {
                string response = SendThroughProxy(proxy.Port, "GET http://github.test/fail HTTP/1.1\r\nHost: github.test\r\nConnection: close\r\n\r\n");
                Check(response.Contains("502 Bad Gateway") || response.Contains("504 Gateway Timeout"), "failed upstream returns a clear 5xx");
                Check(proxy.Failed >= 1, "failed response increments failure counter");
                Check(proxy.GetFailureSummary() != "none", "failure category recorded");
            }
            finally
            {
                proxy.Stop();
            }
        }

        static void TestWarpPin()
        {
            string dir = NewDir("pin");
            string valid = Path.Combine(dir, "valid.txt");
            File.WriteAllText(valid,
                "version=1.2.6\nurl=https://github.com/bepass-org/warp-plus/releases/download/v1.2.6/warp-plus_windows-amd64.zip\n"
                + "zip_sha256=" + new string('a', 64) + "\nexe_sha256=" + new string('b', 64) + "\n");
            WarpPin pin = WarpPin.Load(valid);
            Check(pin.Version == "1.2.6" && pin.ZipSha256.Length == 64, "pinned warp-plus config loads");
            string badUrl = Path.Combine(dir, "badurl.txt");
            File.WriteAllText(badUrl, File.ReadAllText(valid).Replace("https://github.com/bepass-org/warp-plus/releases/download/", "https://example.com/"));
            bool rejected = false;
            try { WarpPin.Load(badUrl); } catch { rejected = true; }
            Check(rejected, "non-official dependency URL is rejected");
            string shortHash = Path.Combine(dir, "badsah.txt");
            File.WriteAllText(shortHash, File.ReadAllText(valid).Replace(new string('a', 64), "abc"));
            rejected = false;
            try { WarpPin.Load(shortHash); } catch { rejected = true; }
            Check(rejected, "short SHA-256 is rejected");
        }

        static void TestTrayPresentation()
        {
            TrayStatusSnapshot running = new TrayStatusSnapshot();
            running.ManagerRunning = true;
            running.Healthy = true;
            running.PacActive = true;
            TrayStatusSnapshot starting = new TrayStatusSnapshot();
            starting.ManagerRunning = true;
            starting.Healthy = false;
            starting.PacActive = true;
            TrayStatusSnapshot stoppedWithPac = new TrayStatusSnapshot();
            stoppedWithPac.PacActive = true;
            TrayStatusSnapshot stopped = new TrayStatusSnapshot();
            Check(TrayPresentation.Describe(null) == "状态：正在检查…", "tray status: null is checking");
            Check(TrayPresentation.Describe(running) == "运行中 · 代理正常，PAC 已启用", "tray status: running healthy pac");
            Check(TrayPresentation.Describe(starting) == "运行中 · 代理尚未就绪（PAC 已启用）", "tray status: running not healthy pac");
            Check(TrayPresentation.Describe(stoppedWithPac).Contains("已停止") && TrayPresentation.Describe(stoppedWithPac).Contains("恢复系统代理"), "tray status: stopped with pac warns to restore");
            Check(TrayPresentation.Describe(stopped) == "已停止", "tray status: stopped clean");
            TrayStatusSnapshot healthyNoPac = new TrayStatusSnapshot();
            healthyNoPac.ManagerRunning = true;
            healthyNoPac.Healthy = true;
            Check(TrayPresentation.Describe(healthyNoPac) == "运行中 · 代理正常，系统 PAC 未启用", "tray status: running healthy no pac");
            TrayStatusSnapshot startingNoPac = new TrayStatusSnapshot();
            startingNoPac.ManagerRunning = true;
            Check(TrayPresentation.Describe(startingNoPac) == "运行中 · 代理尚未就绪", "tray status: running not healthy no pac");
            Check(TrayPresentation.Tooltip(null).StartsWith("GitHub-Control："), "tray tooltip: prefix");
            Check(TrayPresentation.Tooltip(running).Contains("运行中"), "tray tooltip: running");
            Check(TrayPresentation.Tooltip(stopped).Contains("已停止"), "tray tooltip: stopped");
            Check(TrayPresentation.Tooltip(null).Length <= 63, "tray tooltip: length limit");
            Check(TrayPresentation.CanStart(null, false) && TrayPresentation.CanStart(stopped, false), "tray start: allowed when stopped or unknown");
            Check(!TrayPresentation.CanStart(running, false) && !TrayPresentation.CanStart(stopped, true), "tray start: blocked when running or busy");
            Check(TrayPresentation.CanStop(running, false) && !TrayPresentation.CanStop(stopped, false) && !TrayPresentation.CanStop(running, true), "tray stop: only when running and idle");
        }

        static void TestLatencyTelemetry()
        {
            DateTimeOffset t0 = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            LatencySample ok = new LatencySample();
            ok.At = t0;
            ok.ManagerRunning = true;
            ok.PacActive = true;
            ok.ProxyOk = true;
            ok.ProxyMs = 4.3;
            ok.WarpOk = true;
            ok.WarpMs = 31.6;
            ok.GitHubOk = true;
            ok.GitHubMs = 420.7;
            ok.GitHubSocksMs = 120.1;
            ok.GitHubTlsMs = 130.2;
            ok.GitHubHttpMs = 170.4;
            string line = LatencySampleCodec.Format(ok);
            Check(line.StartsWith("at=", StringComparison.Ordinal) && line.Contains("proxy_ok=1") && line.Contains("gh_ms=420.7"), "latency codec: format");
            LatencySample parsed;
            Check(LatencySampleCodec.TryParse(line, out parsed), "latency codec: parse");
            Check(parsed != null && parsed.At == t0 && parsed.ManagerRunning && parsed.PacActive && parsed.ProxyOk
                && Math.Abs(parsed.ProxyMs - 4.3) < 0.001 && parsed.WarpOk && Math.Abs(parsed.WarpMs - 31.6) < 0.001
                && parsed.GitHubOk && Math.Abs(parsed.GitHubMs - 420.7) < 0.001 && Math.Abs(parsed.GitHubSocksMs - 120.1) < 0.001
                && Math.Abs(parsed.GitHubTlsMs - 130.2) < 0.001 && Math.Abs(parsed.GitHubHttpMs - 170.4) < 0.001, "latency codec: roundtrip");

            LatencySample withError = new LatencySample();
            withError.At = t0;
            withError.ManagerRunning = true;
            withError.WarpError = "boom\r\nline2\tbad";
            string errorLine = LatencySampleCodec.Format(withError);
            Check(errorLine.IndexOf('\n') < 0 && errorLine.IndexOf('\r') < 0, "latency codec: error text stays on one line");
            LatencySample errorParsed;
            Check(LatencySampleCodec.TryParse(errorLine, out errorParsed) && errorParsed.WarpError.StartsWith("boom", StringComparison.Ordinal) && errorParsed.WarpError.Contains("line2 bad"), "latency codec: error text roundtrip sanitized");
            LatencySample junk;
            Check(!LatencySampleCodec.TryParse("not a sample", out junk) && !LatencySampleCodec.TryParse("", out junk), "latency codec: rejects junk");

            LatencySample skipped = new LatencySample();
            skipped.At = t0;
            skipped.Skipped = true;
            LatencySample skippedParsed;
            Check(LatencySampleCodec.TryParse(LatencySampleCodec.Format(skipped), out skippedParsed) && skippedParsed.Skipped && !skippedParsed.ManagerRunning, "latency codec: skipped sample roundtrip");

            LatencyHistory history = new LatencyHistory(2);
            history.Add(ok);
            history.Add(ok);
            history.Add(ok);
            Check(history.Snapshot().Count == 2 && history.Capacity == 2 && history.Count == 2, "latency history: bounded capacity");

            DateTimeOffset now = t0.AddMinutes(10);
            string dir = NewDir("latency");
            string histPath = Path.Combine(dir, "latency-history.tsv");
            List<LatencySample> seed = new List<LatencySample>();
            seed.Add(ok);
            LatencySample oldSample = new LatencySample();
            oldSample.At = now.AddHours(-2);
            oldSample.ManagerRunning = true;
            seed.Add(oldSample);
            LatencySample futureSample = new LatencySample();
            futureSample.At = now.AddHours(1);
            futureSample.ManagerRunning = true;
            seed.Add(futureSample);
            LatencyHistoryFile.Save(histPath, seed);
            File.AppendAllText(histPath, "garbage line without at\n", new UTF8Encoding(false));
            List<LatencySample> loaded = LatencyHistoryFile.Load(histPath, now, TimeSpan.FromMinutes(30), 120);
            Check(loaded.Count == 1 && Math.Abs(loaded[0].GitHubMs - 420.7) < 0.001, "latency history file: filters stale, future and bad lines");

            List<LatencySample> capped = new List<LatencySample>();
            for (int i = 0; i < 5; i++)
            {
                LatencySample s = new LatencySample();
                s.At = now.AddSeconds(i - 4);
                s.ManagerRunning = true;
                s.ProxyOk = true;
                capped.Add(s);
            }
            LatencyHistoryFile.Save(histPath, capped);
            loaded = LatencyHistoryFile.Load(histPath, now, TimeSpan.FromMinutes(30), 3);
            Check(loaded.Count == 3 && loaded[0].At == now.AddSeconds(-2) && loaded[2].At == now, "latency history file: keeps newest and caps");

            List<LatencySample> statsSamples = new List<LatencySample>();
            double[] proxyValues = { 4.0, 6.0, 8.0, 10.0 };
            double[] warpValues = { 30.0, 40.0, 50.0, 0.0 };
            double[] ghValues = { 400.0, 500.0, 600.0, 0.0 };
            for (int i = 0; i < 4; i++)
            {
                LatencySample s = new LatencySample();
                s.At = t0.AddSeconds(i * 3);
                s.ManagerRunning = true;
                s.ProxyOk = true;
                s.ProxyMs = proxyValues[i];
                s.WarpMs = warpValues[i];
                s.GitHubMs = ghValues[i];
                s.WarpOk = i != 3;
                s.GitHubOk = i != 3;
                if (i == 3)
                {
                    s.WarpError = "timeout: test";
                    s.GitHubError = "skipped: WARP probe failed";
                }
                statsSamples.Add(s);
            }
            LatencySample skippedStats = new LatencySample();
            skippedStats.At = t0.AddSeconds(20);
            skippedStats.Skipped = true;
            statsSamples.Add(skippedStats);

            LatencyStats proxyStats = LatencyStatsCalculator.Compute(statsSamples, LatencyMetric.Proxy);
            Check(proxyStats.Samples == 4 && proxyStats.OkCount == 4 && Math.Abs(proxyStats.AvgMs - 7.0) < 0.001
                && Math.Abs(proxyStats.MinMs - 4.0) < 0.001 && Math.Abs(proxyStats.MaxMs - 10.0) < 0.001
                && Math.Abs(proxyStats.SuccessRatePercent - 100.0) < 0.001, "latency stats: proxy averages and success rate");
            LatencyStats warpStats = LatencyStatsCalculator.Compute(statsSamples, LatencyMetric.Warp);
            Check(warpStats.Samples == 4 && warpStats.OkCount == 3 && Math.Abs(warpStats.AvgMs - 40.0) < 0.001
                && Math.Abs(warpStats.SuccessRatePercent - 75.0) < 0.001, "latency stats: failed samples count but do not affect latency");
            LatencyStats emptyStats = LatencyStatsCalculator.Compute(new List<LatencySample>(), LatencyMetric.GitHub);
            Check(emptyStats.Samples == 0 && LatencyPresentation.StatsText(emptyStats) == "暂无样本", "latency stats: empty list");
            Check(LatencyPresentation.StatsText(warpStats) == "平均 40 ms · 最高 50 ms · 成功 75%", "latency presentation: stats text");
            Check(LatencyPresentation.FormatMs(0.4) == "<1 ms" && LatencyPresentation.FormatMs(4.3) == "4.3 ms" && LatencyPresentation.FormatMs(31.6) == "32 ms", "latency presentation: ms formatting");
            Check(LatencyPresentation.ValueText(ok, LatencyMetric.Proxy) == "4.3 ms" && LatencyPresentation.ValueText(ok, LatencyMetric.Warp) == "32 ms" && LatencyPresentation.ValueText(ok, LatencyMetric.GitHub) == "421 ms", "latency presentation: rounded values");
            LatencySample failedSample = statsSamples[3];
            Check(LatencyPresentation.ValueText(failedSample, LatencyMetric.Proxy) == "10 ms" && LatencyPresentation.ValueText(failedSample, LatencyMetric.Warp) == "失败", "latency presentation: failure text");
            Check(LatencyPresentation.ValueText(null, LatencyMetric.Warp) == "—" && LatencyPresentation.ValueText(skippedStats, LatencyMetric.Warp) == "—", "latency presentation: missing sample dash");
            Check(LatencyPresentation.Headline(false, true, ok, 3000).StartsWith("代理未运行", StringComparison.Ordinal), "latency headline: stopped");
            Check(LatencyPresentation.Headline(true, true, null, 3000) == "正在等待首次采样…", "latency headline: waiting");
            Check(LatencyPresentation.Headline(true, true, ok, 3000) == "实时采样中 · 每 3 秒刷新", "latency headline: running with pac");
            Check(LatencyPresentation.Headline(true, false, ok, 3000).Contains("系统 PAC 未启用"), "latency headline: warns without pac");
        }

        static void TestDiagnostics()
        {
            DateTimeOffset now = new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.FromHours(8));
            string pac = "http://127.0.0.1:18086/github-control.pac";

            DiagnosticSnapshot healthy = new DiagnosticSnapshot();
            healthy.At = now;
            healthy.BaseDir = NewDir("diag-healthy");
            healthy.ExpectedPacUrl = pac;
            healthy.PacUrl = pac;
            healthy.ManagerRunning = true;
            healthy.WatchdogRunning = true;
            healthy.PacActive = true;
            healthy.SystemProxyValues["ProxyEnable"] = "0";
            healthy.SystemProxyValues["AutoConfigURL"] = pac;
            healthy.SystemProxyValues["ProxyServer"] = "user:secret@proxy.example:8080";
            healthy.LocalProxyOk = true;
            healthy.LocalProxyMs = 4.2;
            healthy.WarpOk = true;
            healthy.WarpMs = 31.6;
            healthy.GitHubOk = true;
            healthy.GitHubMs = 420.7;
            healthy.GitHubSocksMs = 120.1;
            healthy.GitHubTlsMs = 130.2;
            healthy.GitHubHttpMs = 150.4;

            List<DiagnosticCheck> checks = DiagnosticReportBuilder.Evaluate(healthy);
            Check(checks.Count == 6, "diagnostics: six checks");
            bool allOk = true;
            for (int i = 0; i < checks.Count; i++) if (checks[i].State != "ok") allOk = false;
            Check(allOk, "diagnostics: healthy snapshot has all checks ok");
            Check(DiagnosticReportBuilder.Summarize(healthy) == "一切正常：代理运行中，PAC 已启用，GitHub 可访问。", "diagnostics: healthy summary");
            string healthyText = DiagnosticReportBuilder.BuildText(healthy);
            Check(healthyText.Contains("GitHub-Control 诊断报告") && healthyText.Contains("[检查结果]")
                && healthyText.Contains("本地代理：成功，4.2 ms") && healthyText.Contains("GitHub：成功，总计 421 ms")
                && healthyText.Contains("SOCKS 120 ms / TLS 130 ms / HTTP 150 ms"), "diagnostics: report contains title and live timings");
            Check(healthyText.Contains("[redacted]@proxy.example") && !healthyText.Contains("secret"), "diagnostics: registry proxy credentials redacted");
            Check(healthyText.Contains("暂无延迟采样"), "diagnostics: reports empty history");

            DiagnosticSnapshot stopped = new DiagnosticSnapshot();
            stopped.At = now;
            stopped.BaseDir = healthy.BaseDir;
            stopped.ExpectedPacUrl = pac;
            List<DiagnosticCheck> stoppedChecks = DiagnosticReportBuilder.Evaluate(stopped);
            Check(DiagnosticReportBuilder.Summarize(stopped) == "主程序未运行：代理未启动。", "diagnostics: stopped summary");
            Check(stoppedChecks.Count == 6 && stoppedChecks[0].State == "fail" && stoppedChecks[2].State == "warn"
                && stoppedChecks[3].State == "info" && stoppedChecks[4].State == "info" && stoppedChecks[5].State == "info", "diagnostics: stopped checks mark probes untested");
            Check(DiagnosticReportBuilder.BuildText(stopped).Contains("主程序未运行，未执行网络探针。"), "diagnostics: stopped report says probes skipped");

            DiagnosticSnapshot manual = new DiagnosticSnapshot();
            manual.At = now;
            manual.ExpectedPacUrl = pac;
            manual.PacActive = false;
            manual.SystemProxyEnabled = true;
            manual.ProxyServer = "127.0.0.1:7890";
            DiagnosticCheck manualPacCheck = null;
            foreach (DiagnosticCheck c in DiagnosticReportBuilder.Evaluate(manual)) if (c.Name == "系统 PAC") manualPacCheck = c;
            Check(manualPacCheck != null && manualPacCheck.State == "fail" && manualPacCheck.Detail.Contains("手动代理"), "diagnostics: manual proxy conflict is reported");

            DiagnosticSnapshot warpDown = new DiagnosticSnapshot();
            warpDown.At = now;
            warpDown.BaseDir = healthy.BaseDir;
            warpDown.ExpectedPacUrl = pac;
            warpDown.PacActive = true;
            warpDown.ManagerRunning = true;
            warpDown.WatchdogRunning = true;
            warpDown.LocalProxyOk = true;
            warpDown.LocalProxyMs = 4.2;
            warpDown.WarpOk = false;
            warpDown.WarpError = "timeout: connect failed\nsecond line";
            warpDown.GitHubError = "skipped: WARP probe failed";
            Check(DiagnosticReportBuilder.Summarize(warpDown) == "本地代理正常，但 WARP 隧道不可用。", "diagnostics: warp failure summary");
            string warpText = DiagnosticReportBuilder.BuildText(warpDown);
            Check(warpText.Contains("WARP 隧道：失败，timeout: connect failed second line"), "diagnostics: failure detail flattened to one line");
            Check(DiagnosticReportBuilder.Summarize(warpDown).IndexOf("WARP", StringComparison.Ordinal) > 0, "diagnostics: summary names WARP");

            DiagnosticSnapshot pacOff = new DiagnosticSnapshot();
            pacOff.At = now;
            pacOff.BaseDir = healthy.BaseDir;
            pacOff.ExpectedPacUrl = pac;
            pacOff.PacActive = false;
            pacOff.ManagerRunning = true;
            pacOff.WatchdogRunning = true;
            pacOff.LocalProxyOk = true;
            pacOff.LocalProxyMs = 4.2;
            pacOff.WarpOk = true;
            pacOff.WarpMs = 31.6;
            pacOff.GitHubOk = true;
            pacOff.GitHubMs = 420.7;
            Check(DiagnosticReportBuilder.Summarize(pacOff).Contains("系统 PAC 未指向本程序"), "diagnostics: pac off summary");
            pacOff.WatchdogRunning = false;
            pacOff.PacActive = true;
            Check(DiagnosticReportBuilder.Summarize(pacOff) == "代理正常，GitHub 可访问（看门狗未运行）。", "diagnostics: watchdog off summary");

            healthy.History = new List<LatencySample>();
            LatencySample sample = new LatencySample();
            sample.At = now.AddSeconds(-30);
            sample.ManagerRunning = true;
            sample.ProxyOk = true;
            sample.ProxyMs = 4.2;
            sample.WarpOk = true;
            sample.WarpMs = 31.6;
            sample.GitHubOk = true;
            sample.GitHubMs = 420.7;
            healthy.History.Add(sample);
            healthy.History.Add(stoppedSampleAt(now.AddSeconds(-15)));
            string statsText = DiagnosticReportBuilder.BuildText(healthy);
            Check(statsText.Contains("[延迟统计（最近 2 个样本）]") && statsText.Contains("本地代理：成功 100% · 平均 4.2 ms · 最低 4.2 ms · 最高 4.2 ms（1/1 次成功）"), "diagnostics: latency stats line");

            string exportDir = healthy.BaseDir;
            Directory.CreateDirectory(Path.Combine(exportDir, "logs"));
            File.WriteAllText(Path.Combine(exportDir, "logs", "manager.log"), "manager log line\n", new UTF8Encoding(false));
            string zipPath = DiagnosticExporter.Export(healthy, exportDir);
            Check(File.Exists(zipPath) && Path.GetFileName(zipPath).StartsWith("GitHub-Control-diagnostic-", StringComparison.Ordinal)
                && Path.GetDirectoryName(zipPath) == Path.Combine(exportDir, "exports"), "diagnostics export: zip created under exports");
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
                foreach (ZipArchiveEntry entry in archive.Entries) names.Add(entry.FullName.Replace('\\', '/'));
                Check(names.Contains("report.txt") && names.Contains("system-proxy.txt") && names.Contains("runtime.txt") && names.Contains("logs/manager.log"), "diagnostics export: expected entries present");
                Check(!names.Contains("logs/watchdog.log"), "diagnostics export: missing logs are skipped");
                ZipArchiveEntry reportEntry = archive.GetEntry("report.txt");
                string reportText = "";
                using (StreamReader reader = new StreamReader(reportEntry.Open(), Encoding.UTF8))
                    reportText = reader.ReadToEnd();
                Check(reportText.Contains("GitHub-Control 诊断报告") && !reportText.Contains("secret"), "diagnostics export: report readable and redacted");
            }
            string zipPath2 = DiagnosticExporter.Export(healthy, exportDir);
            Check(zipPath2 != zipPath && File.Exists(zipPath2), "diagnostics export: duplicate timestamps get unique names");
        }

        static LatencySample stoppedSampleAt(DateTimeOffset at)
        {
            LatencySample s = new LatencySample();
            s.At = at;
            s.Skipped = true;
            return s;
        }

        static string SendThroughProxy(int proxyPort, string requestText)
        {
            using (TcpClient client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, proxyPort);
                client.ReceiveTimeout = 8000;
                client.SendTimeout = 5000;
                NetworkStream stream = client.GetStream();
                byte[] request = Encoding.ASCII.GetBytes(requestText);
                stream.Write(request, 0, request.Length);
                MemoryStream response = new MemoryStream();
                byte[] buffer = new byte[4096];
                try
                {
                    while (true)
                    {
                        int n = stream.Read(buffer, 0, buffer.Length);
                        if (n <= 0) break;
                        response.Write(buffer, 0, n);
                    }
                }
                catch (IOException) { }
                return Encoding.UTF8.GetString(response.ToArray());
            }
        }

        static string ReadUntil(TcpClient client, string marker)
        {
            NetworkStream stream = client.GetStream();
            byte[] buffer = new byte[2048];
            StringBuilder sb = new StringBuilder();
            while (!sb.ToString().Contains(marker))
            {
                int n = stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;
                sb.Append(Encoding.ASCII.GetString(buffer, 0, n));
            }
            return sb.ToString();
        }

        static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(50);
            }
            return condition();
        }

        sealed class FakeRegistry : IProxyRegistry
        {
            readonly Dictionary<string, ProxyValue> values = new Dictionary<string, ProxyValue>(StringComparer.OrdinalIgnoreCase);
            public int NotifyCount;
            public int SetCount;

            public FakeRegistry()
            {
                values["ProxyEnable"] = new ProxyValue(ProxyValueKind.DWord, "0");
                values["ProxyServer"] = new ProxyValue(ProxyValueKind.String, "original-proxy:8080");
                values["ProxyOverride"] = new ProxyValue(ProxyValueKind.String, "<local>");
                values["AutoConfigURL"] = new ProxyValue(ProxyValueKind.Missing, null);
                values["AutoDetect"] = new ProxyValue(ProxyValueKind.DWord, "0");
            }

            public ProxyValue GetValue(string name)
            {
                ProxyValue value;
                return values.TryGetValue(name, out value) ? value : new ProxyValue(ProxyValueKind.Missing, null);
            }

            public string GetString(string name) { return GetValue(name).Value ?? ""; }
            public void SetProxyEnable(string value) { values["ProxyEnable"] = new ProxyValue(ProxyValueKind.DWord, value); }
            public void SetProxyServer(string value) { values["ProxyServer"] = new ProxyValue(ProxyValueKind.String, value); }
            public void SetAutoDetect(string value) { values["AutoDetect"] = new ProxyValue(ProxyValueKind.DWord, value); }

            public ProxySnapshot Capture()
            {
                ProxySnapshot snapshot = new ProxySnapshot();
                foreach (string name in ProxyBackup.Names) snapshot.Set(name, GetValue(name));
                return snapshot;
            }

            public void Restore(ProxySnapshot snapshot)
            {
                if (snapshot == null) return;
                foreach (KeyValuePair<string, ProxyValue> pair in snapshot.Values) values[pair.Key] = pair.Value;
            }

            public string GetAutoConfigUrl()
            {
                ProxyValue value = GetValue("AutoConfigURL");
                return value.Exists ? value.Value : null;
            }

            public void SetAutoConfigUrl(string value)
            {
                if (string.IsNullOrEmpty(value)) values["AutoConfigURL"] = new ProxyValue(ProxyValueKind.Missing, null);
                else values["AutoConfigURL"] = new ProxyValue(ProxyValueKind.String, value);
                SetCount++;
            }

            public void DeleteAutoConfigUrl()
            {
                values["AutoConfigURL"] = new ProxyValue(ProxyValueKind.Missing, null);
            }

            public void Notify() { NotifyCount++; }
        }

        sealed class SimpleHttpOrigin : IDisposable
        {
            readonly TcpListener listener;
            readonly CancellationTokenSource cts = new CancellationTokenSource();
            public readonly int Port;

            public SimpleHttpOrigin()
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Task ignored = Task.Run(new Func<Task>(AcceptLoopAsync));
            }

            async Task AcceptLoopAsync()
            {
                while (!cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch { break; }
                    Task ignored = Task.Run(delegate { Handle(client); });
                }
            }

            void Handle(TcpClient client)
            {
                try
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        client.ReceiveTimeout = 5000;
                        client.SendTimeout = 5000;
                        MemoryStream collected = new MemoryStream();
                        byte[] buffer = new byte[2048];
                        while (collected.Length < 65536)
                        {
                            int n = stream.Read(buffer, 0, buffer.Length);
                            if (n <= 0) break;
                            collected.Write(buffer, 0, n);
                            string text = Encoding.ASCII.GetString(collected.ToArray());
                            if (text.Contains("\r\n\r\n")) break;
                        }
                        string request = Encoding.ASCII.GetString(collected.ToArray());
                        string firstLine = request.Split(new string[] { "\r\n" }, StringSplitOptions.None)[0];
                        byte[] body = Encoding.UTF8.GetBytes("origin:" + firstLine);
                        byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
                        stream.Write(header, 0, header.Length);
                        stream.Write(body, 0, body.Length);
                    }
                }
                catch { }
            }

            public void Dispose()
            {
                try { cts.Cancel(); } catch { }
                try { listener.Stop(); } catch { }
            }
        }

        sealed class EchoServer : IDisposable
        {
            readonly TcpListener listener;
            readonly CancellationTokenSource cts = new CancellationTokenSource();
            public readonly int Port;

            public EchoServer()
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Task ignored = Task.Run(new Func<Task>(AcceptLoopAsync));
            }

            async Task AcceptLoopAsync()
            {
                while (!cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch { break; }
                    Task ignored = HandleEchoAsync(client);
                }
            }

            async Task HandleEchoAsync(TcpClient client)
            {
                try
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        byte[] buffer = new byte[1024];
                        while (true)
                        {
                            int n = await stream.ReadAsync(buffer, 0, buffer.Length);
                            if (n <= 0) break;
                            await stream.WriteAsync(buffer, 0, n);
                        }
                    }
                }
                catch { }
            }

            public void Dispose()
            {
                try { cts.Cancel(); } catch { }
                try { listener.Stop(); } catch { }
            }
        }

        sealed class FakeSocksServer : IDisposable
        {
            readonly TcpListener listener;
            readonly CancellationTokenSource cts = new CancellationTokenSource();
            public readonly int Port;
            public volatile string LastHost;
            public volatile int LastPort;

            public FakeSocksServer()
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Task ignored = Task.Run(new Func<Task>(AcceptLoopAsync));
            }

            async Task AcceptLoopAsync()
            {
                while (!cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch { break; }
                    Task ignored = HandleAsync(client);
                }
            }

            async Task HandleAsync(TcpClient client)
            {
                try
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        byte[] greeting = await ReadExactAsync(stream, 2);
                        if (greeting[0] != 5) return;
                        await ReadExactAsync(stream, greeting[1]);
                        byte[] hello = new byte[] { 5, 0 };
                        await stream.WriteAsync(hello, 0, hello.Length);
                        byte[] request = await ReadExactAsync(stream, 4);
                        if (request[0] != 5 || request[1] != 1) return;
                        string host;
                        if (request[3] == 3)
                        {
                            byte[] len = await ReadExactAsync(stream, 1);
                            host = Encoding.ASCII.GetString(await ReadExactAsync(stream, len[0]));
                        }
                        else if (request[3] == 1)
                        {
                            byte[] ip = await ReadExactAsync(stream, 4);
                            host = new IPAddress(ip).ToString();
                        }
                        else return;
                        byte[] portBytes = await ReadExactAsync(stream, 2);
                        int port = (portBytes[0] << 8) | portBytes[1];
                        LastHost = host;
                        LastPort = port;
                        TcpClient upstream = new TcpClient();
                        bool connected = false;
                        try
                        {
                            await upstream.ConnectAsync(IPAddress.Loopback, port);
                            connected = true;
                        }
                        catch { }
                        if (!connected)
                        {
                            byte[] reject = new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 };
                            await stream.WriteAsync(reject, 0, reject.Length);
                            return;
                        }
                        try
                        {
                            byte[] ok = new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 };
                            await stream.WriteAsync(ok, 0, ok.Length);
                            NetworkStream upstreamStream = upstream.GetStream();
                            Task a = CopyAsync(stream, upstreamStream);
                            Task b = CopyAsync(upstreamStream, stream);
                            await Task.WhenAny(a, b);
                            try { upstream.Close(); } catch { }
                            try { client.Close(); } catch { }
                            try { await Task.WhenAll(a, b); } catch { }
                        }
                        finally { try { upstream.Close(); } catch { } }
                    }
                }
                catch { }
            }

            static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count)
            {
                byte[] buffer = new byte[count];
                int got = 0;
                while (got < count)
                {
                    int n = await stream.ReadAsync(buffer, got, count - got);
                    if (n <= 0) throw new IOException("fake socks eof");
                    got += n;
                }
                return buffer;
            }

            static async Task CopyAsync(NetworkStream source, NetworkStream destination)
            {
                try
                {
                    byte[] buffer = new byte[4096];
                    while (true)
                    {
                        int n = await source.ReadAsync(buffer, 0, buffer.Length);
                        if (n <= 0) break;
                        await destination.WriteAsync(buffer, 0, n);
                    }
                }
                catch { }
            }

            public void Dispose()
            {
                try { cts.Cancel(); } catch { }
                try { listener.Stop(); } catch { }
            }
        }
    }
}
