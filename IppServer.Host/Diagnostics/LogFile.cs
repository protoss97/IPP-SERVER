using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 极简文件日志。
    ///
    /// 定位：这是一个打印机共享小工具，日志只用于"出问题时能回看最近发生了什么"，
    /// 不需要长期归档。因此策略是**小体积 + 循环覆盖**：
    ///   - 单文件 1 MB，写满后滚动
    ///   - 每天最多 2 个文件（当前 + 1 个滚动备份），更早的直接覆盖
    ///   - 只保留最近 2 天的文件，更旧的在换天时删除
    /// 最坏情况磁盘占用约 4 MB（2 天 × 2 文件 × 1 MB）。
    ///
    /// 写入失败一律静默——日志绝不能影响打印主流程。
    /// </summary>
    internal static class LogFile
    {
        private const int MaxFilesPerDay = 2;            // 每天最多 2 个文件

        // 可通过界面配置（默认 1MB / 保留 2 天）
        private static long _maxBytes = 1 * 1024 * 1024;
        private static int _retentionDays = 2;

        /// <summary>应用日志策略（启动时与配置变更时调用）</summary>
        public static void Configure(int maxSizeKB, int retentionDays)
        {
            lock (SyncRoot)
            {
                _maxBytes = Math.Max(64, Math.Min(maxSizeKB, 64 * 1024)) * 1024L;   // 64KB ~ 64MB
                _retentionDays = Math.Max(1, Math.Min(retentionDays, 30));          // 1 ~ 30 天
            }
        }

        private static readonly object SyncRoot = new object();
        private static string _currentDate;
        private static string _currentPath;
        private static DateTime _lastCleanupDate = DateTime.MinValue;

        public static void Write(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            try
            {
                lock (SyncRoot)
                {
                    var now = DateTime.Now;
                    var date = now.ToString("yyyyMMdd");

                    if (_currentDate != date || _currentPath == null)
                    {
                        _currentDate = date;
                        _currentPath = BuildPath(date);
                    }

                    var directory = Path.GetDirectoryName(_currentPath);
                    if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    CleanupOldFilesIfNeeded(directory, now);
                    RollIfNeeded(_currentPath);

                    var line = now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine;
                    File.AppendAllText(_currentPath, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // 日志失败绝不影响打印
            }
        }

        /// <summary>日志目录（供 UI/诊断使用）</summary>
        public static string GetLogDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "IppServer",
                "logs");
        }

        private static string BuildPath(string date)
        {
            return Path.Combine(GetLogDirectory(), "ipp-" + date + ".log");
        }

        /// <summary>超过单文件上限：滚动到带序号的文件，超出每天的文件数时覆盖最旧的</summary>
        private static void RollIfNeeded(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < _maxBytes)
                {
                    return;
                }

                // 从后往前滚动：ipp-xxx.1.log → ipp-xxx.2.log … ，超过上限的删除
                var basePath = Path.Combine(
                    Path.GetDirectoryName(path) ?? string.Empty,
                    Path.GetFileNameWithoutExtension(path));

                // 删除最旧的那份（MaxFilesPerDay-1 个备份之外）
                var oldest = basePath + "." + (MaxFilesPerDay - 1) + ".log";
                if (File.Exists(oldest))
                {
                    File.Delete(oldest);
                }

                // 依次后移
                for (var index = MaxFilesPerDay - 2; index >= 1; index--)
                {
                    var from = basePath + "." + index + ".log";
                    var to = basePath + "." + (index + 1) + ".log";
                    if (File.Exists(from))
                    {
                        if (File.Exists(to))
                        {
                            File.Delete(to);
                        }

                        File.Move(from, to);
                    }
                }

                var firstBackup = basePath + ".1.log";
                if (File.Exists(firstBackup))
                {
                    File.Delete(firstBackup);
                }

                File.Move(path, firstBackup);
            }
            catch
            {
                // 滚动失败就继续写原文件
            }
        }

        /// <summary>每天首次写入时清理过期日志（避免长期运行后日志无限增长）</summary>
        private static void CleanupOldFilesIfNeeded(string directory, DateTime now)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            if (_lastCleanupDate.Date == now.Date)
            {
                return;
            }

            _lastCleanupDate = now;

            try
            {
                var cutoff = now.Date.AddDays(-_retentionDays);
                foreach (var file in Directory.GetFiles(directory, "ipp-*.log"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var datePart = name.Length >= 12 ? name.Substring(4, 8) : null;
                    if (datePart == null)
                    {
                        continue;
                    }

                    if (!DateTime.TryParseExact(datePart, "yyyyMMdd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var fileDate))
                    {
                        continue;
                    }

                    if (fileDate < cutoff)
                    {
                        File.Delete(file);
                    }
                }
            }
            catch
            {
                // 清理失败忽略
            }
        }
    }
}
