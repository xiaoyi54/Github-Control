using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GitHubProxy
{
    public enum LogLevel
    {
        Debug = 0,
        Info = 1,
        Warn = 2,
        Error = 3
    }

    // Small thread-safe rotating file logger shared by the manager and the watchdog.
    public sealed class AppLog
    {
        static readonly object CurrentGate = new object();
        static readonly Regex UserInfoPattern = new Regex(@"(?i)(https?://)[^/\s:@""']+:[^/\s@""']+@", RegexOptions.Compiled);
        // WinINet's ProxyServer can carry credentials without a scheme, e.g. user:pass@host:port.
        static readonly Regex BareProxyCredentialPattern = new Regex(@"(?i)(?<![A-Za-z0-9+.\-])[^\s:@""'/;=]+:[^\s@""'/;=]+@(?=[A-Za-z0-9.\-_]+(?:[:;]|$))", RegexOptions.Compiled);
        static readonly Regex QueryPattern = new Regex(@"(?i)(https?://[^\s?#""']+)\?[^\s#""']*", RegexOptions.Compiled);
        static readonly Regex SecretPattern = new Regex(@"(?i)\b(token|password|passwd|secret|authorization|proxy-authorization|key)=([^&\s""']+)", RegexOptions.Compiled);
        static readonly Regex BearerPattern = new Regex(@"(?i)(Bearer\s+)[A-Za-z0-9._\-]+", RegexOptions.Compiled);

        static AppLog current = new AppLog(null, 0, 1, LogLevel.Info);

        readonly object gate = new object();
        readonly string filePath;
        readonly long maxBytes;
        readonly int maxFiles;
        readonly LogLevel minLevel;
        StreamWriter writer;
        long size;

        public AppLog(string filePath, long maxBytes, int maxFiles, LogLevel minLevel)
        {
            this.filePath = filePath;
            this.maxBytes = maxBytes;
            this.maxFiles = Math.Max(1, maxFiles);
            this.minLevel = minLevel;
        }

        public static AppLog Current
        {
            get { lock (CurrentGate) { return current; } }
        }

        public static void Initialize(string filePath, long maxBytes, int maxFiles, LogLevel minLevel)
        {
            lock (CurrentGate)
            {
                if (current != null) current.Close();
                current = new AppLog(filePath, maxBytes, maxFiles, minLevel);
            }
        }

        public static void Debug(string message) { Current.Write(LogLevel.Debug, message); }
        public static void Info(string message) { Current.Write(LogLevel.Info, message); }
        public static void Warn(string message) { Current.Write(LogLevel.Warn, message); }
        public static void Error(string message) { Current.Write(LogLevel.Error, message); }

        public void Write(LogLevel level, string message)
        {
            if (level < minLevel || filePath == null) return;
            string line = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)
                + " [" + LevelName(level) + "] " + Redact(message ?? "") + "\r\n";
            lock (gate)
            {
                try
                {
                    if (writer == null) Open();
                    int byteCount = Encoding.UTF8.GetByteCount(line);
                    if (maxBytes > 0 && size > 0 && size + byteCount > maxBytes) Rotate();
                    writer.Write(line);
                    writer.Flush();
                    size += byteCount;
                }
                catch
                {
                    // Logging must never take down the proxy.
                    try { if (writer != null) writer.Dispose(); } catch { }
                    writer = null;
                }
            }
        }

        public void Close()
        {
            lock (gate)
            {
                try { if (writer != null) writer.Dispose(); } catch { }
                writer = null;
            }
        }

        void Open()
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            FileStream fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            writer = new StreamWriter(fs, new UTF8Encoding(false));
            writer.AutoFlush = true;
            size = fs.Length;
        }

        void Rotate()
        {
            if (writer != null) { writer.Dispose(); writer = null; }
            for (int i = maxFiles; i >= 1; i--)
            {
                string source = i == 1 ? filePath : filePath + "." + (i - 1);
                string target = filePath + "." + i;
                if (!File.Exists(source)) continue;
                if (File.Exists(target)) File.Delete(target);
                File.Move(source, target);
            }
        }

        static string LevelName(LogLevel level)
        {
            switch (level)
            {
                case LogLevel.Debug: return "DEBUG";
                case LogLevel.Warn: return "WARN";
                case LogLevel.Error: return "ERROR";
                default: return "INFO";
            }
        }

        // Keep URLs and credential-looking values out of logs.
        public static string Redact(string message)
        {
            if (string.IsNullOrEmpty(message)) return "";
            string s = UserInfoPattern.Replace(message, "$1[redacted]@");
            s = BareProxyCredentialPattern.Replace(s, "[redacted]@");
            s = QueryPattern.Replace(s, "$1?[redacted]");
            s = SecretPattern.Replace(s, "$1=[redacted]");
            s = BearerPattern.Replace(s, "$1[redacted]");
            return s;
        }
    }
}
