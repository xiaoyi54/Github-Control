using System;
using System.IO;

namespace GitHubProxy
{
    public static class AppPaths
    {
        public const string ManagerMutexName = "Local\\GitHubProxyManager";
        public const string WatchdogMutexName = "Local\\GitHubProxyWatchdog";
        public const string TrayMutexName = "Local\\GitHubProxyTray";
        public const string StopEventName = "Local\\GitHubProxyStop";
        public const long LogMaxBytes = 5L * 1024 * 1024;
        public const int LogMaxFiles = 3;

        static readonly string baseDir = ComputeBaseDir();

        public static string BaseDir { get { return baseDir; } }
        public static string LogsDir { get { return Path.Combine(baseDir, "logs"); } }
        public static string RuntimeDir { get { return Path.Combine(baseDir, "runtime"); } }
        public static string CacheDir { get { return Path.Combine(baseDir, "cache"); } }
        public static string ManagerExe { get { return Path.Combine(baseDir, "GitHubProxy.exe"); } }
        public static string WatchdogExe { get { return Path.Combine(baseDir, "Watchdog.exe"); } }
        public static string WarpExe { get { return Path.Combine(baseDir, "warp-plus.exe"); } }
        public static string PinFile { get { return Path.Combine(baseDir, "dependencies", "warp-plus.txt"); } }
        public static string BackupFile { get { return Path.Combine(baseDir, "proxy-backup.txt"); } }
        public static string ManagerPidFile { get { return Path.Combine(RuntimeDir, "manager.pid"); } }
        public static string UserStoppedFlag { get { return Path.Combine(RuntimeDir, "user-stopped.flag"); } }
        public static string ManagerLog { get { return Path.Combine(LogsDir, "manager.log"); } }
        public static string WatchdogLog { get { return Path.Combine(LogsDir, "watchdog.log"); } }
        public static string LatencyHistoryFile { get { return Path.Combine(RuntimeDir, "latency-history.tsv"); } }
        public static string ExportsDir { get { return Path.Combine(baseDir, "exports"); } }

        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(LogsDir);
            Directory.CreateDirectory(RuntimeDir);
        }

        static string ComputeBaseDir()
        {
            string dir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
            if (dir.Length > 3) dir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return dir;
        }
    }
}
