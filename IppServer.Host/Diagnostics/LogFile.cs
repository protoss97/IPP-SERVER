using System;
using System.IO;
using System.Text;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 极简文件日志：%ProgramData%\IppServer\logs\ipp-yyyyMMdd.log，单文件超过 8MB 自动滚动。
    ///
    /// 为什么需要：程序只在 UI 里显示日志，问题发生后无法追溯（尤其是服务长时间运行、
    /// 客户端报错但人不在机器前的情况）。文件日志是排障的基础设施。
    /// 写入失败一律静默——日志绝不能影响打印主流程。
    /// </summary>
    internal static class LogFile
    {
        private const long MaxBytes = 8 * 1024 * 1024;
        private static readonly object SyncRoot = new object();
        private static string _currentDate;
        private static string _currentPath;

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

        private static string BuildPath(string date)
        {
            var baseDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "IppServer",
                "logs");
            return Path.Combine(baseDirectory, "ipp-" + date + ".log");
        }

        private static void RollIfNeeded(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < MaxBytes)
                {
                    return;
                }

                var rolled = path + ".1";
                if (File.Exists(rolled))
                {
                    File.Delete(rolled);
                }

                File.Move(path, rolled);
            }
            catch
            {
                // 滚动失败继续写原文件
            }
        }
    }
}
