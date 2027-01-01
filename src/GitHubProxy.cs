using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GitHubProxy
{
    static class Program
    {
        const int WarpStartupTimeoutMs = 20000;
        const int HealthIntervalSec = 15;
        const int ProxyApplyRetrySec = 30;
        const int WarpFailureThreshold = 3;
        const int GitHubFailureThreshold = 6;

        static int Main(string[] args)
        {
            AppPaths.EnsureDirectories();
            AppLog.Initialize(AppPaths.ManagerLog, AppPaths.LogMaxBytes, AppPaths.LogMaxFiles, LogLevel.Info);
            bool restore = false;
            bool watchdogChild = false;
            bool tray = false;
            foreach (string arg in args)
            {
                if (string.Equals(arg, "--restore", StringComparison.OrdinalIgnoreCase)) restore = true;
                else if (string.Equals(arg, "--watchdog-child", StringComparison.OrdinalIgnoreCase)) watchdogChild = true;
                else if (string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase)) tray = true;
            }
            try
            {
                if (restore) return RunRestore();
                if (tray) return TrayProgram.Run();
                return RunManager(watchdogChild).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                AppLog.Error("event=fatal error=" + ex);
                Console.Error.WriteLine("GitHub-Control 发生未处理错误：" + ex.Message);
                return 1;
            }
        }

        static int RunRestore()
        {
            AppPaths.EnsureDirectories();
            try { File.WriteAllText(AppPaths.UserStoppedFlag, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)); }
            catch (Exception ex) { AppLog.Warn("event=restore flag_write_failed error=" + ex.Message); }

            EventWaitHandle stopEvent = null;
            try
            {
                stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, AppPaths.StopEventName);
                stopEvent.Set();
            }
            catch (Exception ex) { AppLog.Warn("event=restore stop_event_failed error=" + ex.Message); }

            Mutex mutex = new Mutex(false, AppPaths.ManagerMutexName);
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(10000); }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                    AppLog.Warn("event=restore mutex_abandoned");
                }
                if (!acquired)
                {
                    AppLog.Error("event=restore result=fail reason=manager_still_running");
                    Console.Error.WriteLine("主程序未在 10 秒内退出，未改动系统代理。请先关闭旧版 GitHubProxy 后再执行 --restore。");
                    return 1;
                }

                SystemProxyManager systemProxy = CreateSystemProxyManager(new ProxyOptions().HttpPort);
                ProxyRestoreResult result = systemProxy.Restore();
                try
                {
                    WarpManager warp = new WarpManager(AppPaths.BaseDir, AppPaths.RuntimeDir, AppPaths.CacheDir, AppPaths.WarpExe, new ProxyOptions(), WarpStartupTimeoutMs);
                    warp.CleanupStaleOwned();
                }
                catch (Exception ex) { AppLog.Warn("event=restore stale_warp_cleanup_failed error=" + ex.Message); }

                AppLog.Info("event=restore finish result=" + result);
                if (result == ProxyRestoreResult.Failed)
                {
                    Console.Error.WriteLine("恢复系统代理失败，详见 logs\\manager.log。");
                    return 1;
                }
                Console.WriteLine("系统代理设置已恢复（仅撤销本程序写入的 PAC 配置）。");
                return 0;
            }
            catch (Exception ex)
            {
                AppLog.Error("event=restore result=fail error=" + ex.Message);
                Console.Error.WriteLine("恢复系统代理失败：" + ex.Message);
                return 1;
            }
            finally
            {
                if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
                try { mutex.Dispose(); } catch { }
                if (stopEvent != null) { try { stopEvent.Dispose(); } catch { } }
            }
        }

        static SystemProxyManager CreateSystemProxyManager(int httpPort)
        {
            string pacUrl = "http://127.0.0.1:" + httpPort.ToString(CultureInfo.InvariantCulture) + GitHubHosts.PacPath;
            return new SystemProxyManager(new WinInetProxyRegistry(), pacUrl, AppPaths.BackupFile, httpPort);
        }

        static async Task<int> RunManager(bool watchdogChild)
        {
            bool createdNew;
            Mutex mutex = new Mutex(true, AppPaths.ManagerMutexName, out createdNew);
            if (!createdNew)
            {
                Console.Error.WriteLine("GitHub-Control 已在运行。");
                return 0;
            }
            try
            {
                if (watchdogChild && File.Exists(AppPaths.UserStoppedFlag))
                {
                    AppLog.Info("event=manager_exit reason=user_stopped");
                    return 0;
                }
                if (!watchdogChild)
                {
                    try { File.Delete(AppPaths.UserStoppedFlag); } catch { }
                }
                AppPaths.EnsureDirectories();
                try
                {
                    ProcessIdentity.Write(AppPaths.ManagerPidFile, ProcessIdentity.Capture(Process.GetCurrentProcess(), AppPaths.ManagerExe));
                }
                catch (Exception ex) { AppLog.Warn("event=manager_identity result=fail error=" + ex.Message); }

                EventWaitHandle stopEvent = null;
                CancellationTokenSource stopCts = null;
                RegisteredWaitHandle stopRegistration = null;
                try
                {
                    stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, AppPaths.StopEventName);
                    stopEvent.Reset();
                    stopCts = new CancellationTokenSource();
                    CancellationToken token = stopCts.Token;
                    CancellationTokenSource capturedCts = stopCts;
                    stopRegistration = ThreadPool.RegisterWaitForSingleObject(stopEvent, delegate
                    {
                        try { capturedCts.Cancel(); } catch { }
                    }, null, Timeout.Infinite, true);
                    Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
                    {
                        e.Cancel = true;
                        try { capturedCts.Cancel(); } catch { }
                    };

                    ProxyOptions options = new ProxyOptions();
                    SystemProxyManager systemProxy = CreateSystemProxyManager(options.HttpPort);
                    ProxyServer proxy = new ProxyServer(options);
                    WarpManager warp = null;
                    bool proxyStarted = false;
                    try
                    {
                        try
                        {
                            proxy.Start();
                            proxyStarted = true;
                        }
                        catch (Exception ex)
                        {
                            AppLog.Error("event=proxy_bind result=fail port=" + options.HttpPort + " error=" + ex.Message);
                            Console.Error.WriteLine("本地代理端口 " + options.HttpPort + " 无法监听：" + ex.Message);
                            return 1;
                        }
                        AppLog.Info("event=proxy_listen port=" + proxy.Port + " max_connections=" + options.MaxConnections);
                        systemProxy.RepairLegacyResidue();

                        // A previous manager may have been killed without stopping its
                        // warp-plus child. Clean it up before starting a new tunnel so the
                        // SOCKS port is free and no orphan holds the old cache.
                        try
                        {
                            WarpManager stale = new WarpManager(AppPaths.BaseDir, AppPaths.RuntimeDir, AppPaths.CacheDir, AppPaths.WarpExe, options, WarpStartupTimeoutMs);
                            stale.CleanupStaleOwned();
                        }
                        catch (Exception ex) { AppLog.Warn("event=warp_stale_cleanup_failed error=" + ex.Message); }

                        string installError;
                        if (!WarpInstaller.EnsureInstalled(AppPaths.WarpExe, AppPaths.PinFile, out installError))
                        {
                            AppLog.Error("event=warp_binary result=fail error=" + installError);
                            Console.Error.WriteLine("warp-plus 下载或校验失败：" + installError);
                            Console.Error.WriteLine("请检查网络后重试，或使用包含 warp-plus.exe 的发布包。");
                            return 1;
                        }

                        warp = new WarpManager(AppPaths.BaseDir, AppPaths.RuntimeDir, AppPaths.CacheDir, AppPaths.WarpExe, options, WarpStartupTimeoutMs);
                        int exitCode = 1;
                        try
                        {
                            exitCode = await ManagerLoopAsync(proxy, warp, systemProxy, options, token);
                        }
                        catch (OperationCanceledException) { exitCode = 0; }
                        catch (Exception ex)
                        {
                            AppLog.Error("event=manager_loop_error error=" + ex);
                            Console.Error.WriteLine("主循环异常退出：" + ex.Message);
                            exitCode = 1;
                        }
                        if (token.IsCancellationRequested)
                        {
                            // Intentional shutdown (Ctrl+C or --restore): tell the watchdog not to restart us.
                            try { File.WriteAllText(AppPaths.UserStoppedFlag, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)); } catch { }
                        }
                        return exitCode;
                    }
                    finally
                    {
                        try { systemProxy.Restore(); } catch (Exception ex) { AppLog.Warn("event=proxy_restore_unhandled error=" + ex.Message); }
                        try { if (warp != null) warp.KillOwned(); } catch { }
                        try { if (proxyStarted) proxy.Stop(); } catch { }
                        try { File.Delete(AppPaths.ManagerPidFile); } catch { }
                    }
                }
                finally
                {
                    if (stopRegistration != null) { try { stopRegistration.Unregister(null); } catch { } }
                    if (stopEvent != null) { try { stopEvent.Dispose(); } catch { } }
                    if (stopCts != null) { try { stopCts.Dispose(); } catch { } }
                }
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
        }

        static async Task<int> ManagerLoopAsync(ProxyServer proxy, WarpManager warp, SystemProxyManager systemProxy, ProxyOptions options, CancellationToken token)
        {
            RestartPolicy policy = new RestartPolicy(
                TimeSpan.FromMinutes(10), 5, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5));
            DateTime now = DateTime.UtcNow;
            DateTime nextWarpStart = now;
            DateTime nextHealth = DateTime.MinValue;
            DateTime nextProxyApply = now;
            DateTime nextDetachCheck = now;
            DateTime nextStats = now.AddSeconds(60);
            bool warpReady = false;
            bool warpProbeOk = false;
            bool githubProbeOk = false;
            int warpFailures = 0;
            int githubFailures = 0;
            int warpRestarts = 0;
            bool conflictLogged = false;
            bool backupInvalidLogged = false;
            bool applyFailedLogged = false;
            Process self = Process.GetCurrentProcess();
            long previousCpuMs = (long)self.TotalProcessorTime.TotalMilliseconds;
            DateTime previousCpuAt = now;
            AppLog.Info("event=manager_started http_port=" + proxy.Port + " socks_port=" + options.SocksPort);

            while (!token.IsCancellationRequested)
            {
                now = DateTime.UtcNow;

                if (now >= nextDetachCheck)
                {
                    systemProxy.PollDetached();
                    nextDetachCheck = now.AddSeconds(3);
                }

                if (warpReady && !warp.IsOwnedAlive)
                {
                    AppLog.Warn("event=warp_lost action=restart");
                    warp.KillOwned();
                    warp.RotateEndpoint();
                    warpRestarts++;
                    warpReady = false;
                    warpProbeOk = false;
                    githubProbeOk = false;
                    warpFailures = 0;
                    githubFailures = 0;
                    nextHealth = DateTime.MinValue;
                    nextWarpStart = now;
                }

                if (!warpReady && now >= nextWarpStart)
                {
                    int waitMs;
                    if (!policy.TryTake(now, out waitMs))
                    {
                        int wait = Math.Max(1000, waitMs);
                        nextWarpStart = now.AddMilliseconds(wait);
                        AppLog.Warn("event=warp_restart deferred wait_ms=" + wait);
                    }
                    else
                    {
                        bool started = false;
                        try { started = await warp.StartAsync(token); }
                        catch (OperationCanceledException) { break; }
                        if (started)
                        {
                            warpReady = true;
                            warpFailures = 0;
                            githubFailures = 0;
                            warpProbeOk = false;
                            githubProbeOk = false;
                            nextHealth = DateTime.UtcNow;
                            nextProxyApply = DateTime.UtcNow;
                            AppLog.Info("event=warp_ready");
                        }
                        else
                        {
                            warp.KillOwned();
                            warpReady = false;
                            nextWarpStart = DateTime.UtcNow;
                        }
                    }
                }

                if (warpReady && !systemProxy.Applied && !systemProxy.Detached && DateTime.UtcNow >= nextProxyApply)
                {
                    ProxyApplyResult applyResult = systemProxy.Apply();
                    if (applyResult == ProxyApplyResult.Applied || applyResult == ProxyApplyResult.AlreadyManaged)
                    {
                        conflictLogged = false;
                        backupInvalidLogged = false;
                        applyFailedLogged = false;
                    }
                    else
                    {
                        nextProxyApply = DateTime.UtcNow.AddSeconds(ProxyApplyRetrySec);
                        if (applyResult == ProxyApplyResult.ConflictUserAutoConfig)
                        {
                            if (!conflictLogged)
                            {
                                AppLog.Error("event=proxy_apply result=conflict_user_autoconfig action=left_unchanged");
                                Console.Error.WriteLine("检测到你已有 PAC 自动配置，程序没有覆盖它；请先移除已有 PAC 后再启动。");
                            }
                            conflictLogged = true;
                        }
                        else if (applyResult == ProxyApplyResult.ConflictUserStaticProxy)
                        {
                            if (!conflictLogged)
                            {
                                AppLog.Error("event=proxy_apply result=conflict_user_static_proxy action=left_unchanged");
                                Console.Error.WriteLine("检测到系统手动代理已启用，为避免与其他代理软件冲突，程序没有改写系统代理；请先关闭已有手动代理后再重试。");
                            }
                            conflictLogged = true;
                        }
                        else if (applyResult == ProxyApplyResult.BackupInvalid)
                        {
                            if (!backupInvalidLogged)
                            {
                                AppLog.Error("event=proxy_apply result=backup_invalid action=left_unchanged");
                                Console.Error.WriteLine("代理备份文件 proxy-backup.txt 损坏或不可写，程序没有修改系统代理；请检查或删除该文件后重试。");
                            }
                            backupInvalidLogged = true;
                        }
                        else
                        {
                            if (!applyFailedLogged)
                            {
                                AppLog.Error("event=proxy_apply result=failed action=left_unchanged");
                                Console.Error.WriteLine("写入系统 PAC 设置失败，程序会在后台重试；详见 logs\\manager.log。");
                            }
                            applyFailedLogged = true;
                        }
                    }
                }

                if (warpReady && DateTime.UtcNow >= nextHealth)
                {
                    nextHealth = DateTime.UtcNow.AddSeconds(HealthIntervalSec);
                    ProbeResult tunnel = await HealthProbe.CheckWarpAsync(options.SocksPort, 6000, token);
                    warpProbeOk = tunnel.Ok;
                    if (!tunnel.Ok)
                    {
                        githubProbeOk = false;
                        warpFailures++;
                        AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                            "event=health_warp result=fail failures={0}/{1} category={2} elapsed_ms={3} detail={4}",
                            warpFailures, WarpFailureThreshold, tunnel.Category, tunnel.TotalMs, tunnel.Detail));
                        if (warpFailures >= WarpFailureThreshold)
                        {
                            AppLog.Warn("event=warp_restart reason=warp_unhealthy");
                            warpReady = false;
                            warpProbeOk = false;
                            githubProbeOk = false;
                            warpFailures = 0;
                            githubFailures = 0;
                            warpRestarts++;
                            warp.KillOwned();
                            warp.RotateEndpoint();
                            nextHealth = DateTime.MinValue;
                            nextWarpStart = DateTime.UtcNow;
                        }
                    }
                    else
                    {
                        if (warpFailures > 0) AppLog.Info("event=health_warp result=ok recovered=true");
                        warpFailures = 0;
                        ProbeResult github = await HealthProbe.CheckGitHubAsync(options.SocksPort, 8000, token);
                        githubProbeOk = github.Ok;
                        if (!github.Ok)
                        {
                            githubFailures++;
                            AppLog.Warn(string.Format(CultureInfo.InvariantCulture,
                                "event=health_github result=fail failures={0} category={1} elapsed_ms={2} socks_ms={3} tls_ms={4} http_ms={5} detail={6}",
                                githubFailures, github.Category, github.TotalMs, github.SocksMs, github.TlsMs, github.HttpMs, github.Detail));
                            if (githubFailures >= GitHubFailureThreshold)
                            {
                                AppLog.Warn("event=warp_restart reason=github_unreachable failures=" + githubFailures);
                                warpReady = false;
                                warpProbeOk = false;
                                githubProbeOk = false;
                                warpFailures = 0;
                                githubFailures = 0;
                                warpRestarts++;
                                warp.KillOwned();
                                warp.RotateEndpoint();
                                nextHealth = DateTime.MinValue;
                                nextWarpStart = DateTime.UtcNow;
                            }
                        }
                        else
                        {
                            if (githubFailures > 0) AppLog.Info("event=health_github result=ok recovered=true");
                            githubFailures = 0;
                            AppLog.Debug(string.Format(CultureInfo.InvariantCulture,
                                "event=health result=ok warp_ms={0} github_ms={1} socks_ms={2} tls_ms={3} http_ms={4}",
                                tunnel.TotalMs, github.TotalMs, github.SocksMs, github.TlsMs, github.HttpMs));
                        }
                    }
                }

                if (DateTime.UtcNow >= nextStats)
                {
                    nextStats = DateTime.UtcNow.AddSeconds(60);
                    try
                    {
                        long cpuMs = (long)self.TotalProcessorTime.TotalMilliseconds;
                        double elapsed = (DateTime.UtcNow - previousCpuAt).TotalMilliseconds;
                        double cpuPct = elapsed > 0 ? (cpuMs - previousCpuMs) * 100.0 / elapsed : 0;
                        previousCpuMs = cpuMs;
                        previousCpuAt = DateTime.UtcNow;
                        double workingSetMb = self.WorkingSet64 / (1024.0 * 1024.0);
                        long succeeded = proxy.Succeeded;
                        long failed = proxy.Failed;
                        double successRate = (succeeded + failed) > 0 ? succeeded * 100.0 / (succeeded + failed) : 0;
                        string warpHealth = warpReady ? (warpProbeOk ? "ok" : (warpFailures > 0 ? "degraded" : "checking")) : "down";
                        string githubHealth = warpReady ? (githubProbeOk ? "ok" : (githubFailures > 0 ? "degraded" : "checking")) : "down";
                        AppLog.Info(string.Format(CultureInfo.InvariantCulture,
                            "event=stats active={0} total={1} succeeded={2} failed={3} success_rate={4:F1} rejected={5} warp_ok={6} direct_ok={7} bytes={8} warp_health={9} github_health={10} warp_restarts={11} ws_mb={12:F1} cpu_ms={13} cpu_pct={14:F1} failures={15}",
                            proxy.ActiveConnections, proxy.TotalConnections, succeeded, failed, successRate, proxy.Rejected,
                            proxy.WarpSucceeded, proxy.DirectSucceeded, proxy.BytesRelayed, warpHealth, githubHealth,
                            warpRestarts, workingSetMb, cpuMs, cpuPct, proxy.GetFailureSummary()));
                    }
                    catch (Exception ex) { AppLog.Warn("event=stats result=fail error=" + ex.Message); }
                }

                try { await Task.Delay(500, token); }
                catch (OperationCanceledException) { break; }
            }
            return 0;
        }
    }
}
