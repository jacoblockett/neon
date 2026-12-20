using System;
using System.IO;
using System.Text;

namespace NeMonitor.Services
{
    public static class AppLogger
    {
        private const long MaxLogBytes = 1024 * 1024;
        private static readonly object Sync = new object();
        private static string _logPath = GetDefaultLogPath();

        public static string LogPath => _logPath;

        public static void Configure(string? dataDirectory)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory)) return;
            lock (Sync)
            {
                _logPath = Path.Combine(dataDirectory, "app.log");
            }
        }

        public static void Info(string category, string message)
        {
            Write("INFO", category, message, null);
        }

        public static void Warn(string category, string message, Exception? ex = null)
        {
            Write("WARN", category, message, ex);
        }

        public static void Error(string category, string message, Exception? ex = null)
        {
            Write("ERROR", category, message, ex);
        }

        private static void Write(string level, string category, string message, Exception? ex)
        {
            try
            {
                lock (Sync)
                {
                    string? dir = Path.GetDirectoryName(_logPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    RotateIfOversized(_logPath);

                    var sb = new StringBuilder();
                    sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"));
                    sb.Append(" [").Append(level).Append("] ");
                    sb.Append(category).Append(": ").Append(message);
                    if (ex != null)
                    {
                        sb.AppendLine();
                        sb.Append(ex.ToString());
                    }
                    sb.AppendLine();

                    File.AppendAllText(_logPath, sb.ToString(), Encoding.UTF8);
                }
            }
            catch
            {
                // Logging must never crash the tray application.
            }
        }

        private static void RotateIfOversized(string path)
        {
            if (!File.Exists(path)) return;
            var info = new FileInfo(path);
            if (info.Length < MaxLogBytes) return;
            string backup = path + ".prev";
            if (File.Exists(backup))
            {
                File.Delete(backup);
            }
            File.Move(path, backup);
        }

        private static string GetDefaultLogPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "NeMonitor", "app.log");
        }
    }
}
