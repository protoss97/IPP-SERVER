using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 打印机驱动包导出（实验性功能）。
    ///
    /// 背景：Windows 通过 SMB 共享打印时，客户端能"自动拿到驱动"，靠的是 spoolss 的
    /// RPC 点对点打印（MS-RPRN），本服务无法复刻。这里用等效做法：
    /// 把主机上已安装的驱动包导出成 ZIP（含 INF + 驱动文件 + 一键安装脚本），
    /// 客户端下载后以管理员运行 install.cmd，即可完成"装驱动 + 建打印机"。
    ///
    /// 依赖 pnputil /export-driver：**Windows 8 / Server 2012 起才提供**，
    /// 因此 Win7 上会明确拒绝（IsSupported 返回 false）。
    /// 仅导出当前系统架构（64 位主机 → x64 驱动）。
    /// </summary>
    internal static class DriverPackageExporter
    {
        internal sealed class ExportResult
        {
            public bool Success;
            public string Message;
            public string ZipPath;
            public string FileName;
        }

        /// <summary>当前系统是否支持导出（需要 Win8+ 的 pnputil /export-driver）</summary>
        internal static bool IsSupported(out string reason)
        {
            var version = Environment.OSVersion.Version;

            if (version.Major < 6 || (version.Major == 6 && version.Minor < 2))
            {
                reason = $"当前系统为 Windows {version.Major}.{version.Minor}，不支持驱动包导出"
                         + "（需要 Windows 8 / 10 / 11 或 Server 2012 及以上，依赖 pnputil /export-driver）";
                return false;
            }

            if (!Environment.Is64BitOperatingSystem)
            {
                reason = "仅支持 64 位 Windows（32 位驱动不作为目标）";
                return false;
            }

            reason = null;
            return true;
        }

        /// <summary>导出指定打印机的驱动包</summary>
        internal static ExportResult Export(string printerName, string queueUri, string workRoot, string packageName = null)
        {
            if (!IsSupported(out var unsupportedReason))
            {
                return new ExportResult { Success = false, Message = unsupportedReason };
            }

            if (string.IsNullOrWhiteSpace(printerName))
            {
                return new ExportResult { Success = false, Message = "未指定打印机" };
            }

            try
            {
                var driverName = PrintDriverInfo.GetDriverName(printerName) ?? printerName;

                var infPath = FindDriverInf(driverName, printerName, out var diagnosis);
                if (infPath == null)
                {
                    return new ExportResult
                    {
                        Success = false,
                        Message = "未能在系统 INF 目录中找到该打印机的驱动包。诊断：" + diagnosis
                    };
                }

                // 包名与脚本里的打印机名优先用队列名（干净），避免出现 "\\http://ip:631\HP1018" 这类连接名
                var displayName = string.IsNullOrWhiteSpace(packageName) ? CleanDisplayName(printerName) : packageName.Trim();
                var safeQueue = MakeSafeName(displayName);
                var exportDir = Path.Combine(workRoot, safeQueue);
                if (Directory.Exists(exportDir))
                {
                    Directory.Delete(exportDir, true);
                }

                Directory.CreateDirectory(exportDir);

                // pnputil 需要"发布名"（oem##.inf），传完整路径在部分系统上会失败
                var publishedName = Path.GetFileName(infPath);
                var arguments = $"/export-driver {publishedName} \"{exportDir}\"";
                var exitCode = RunProcess("pnputil.exe", arguments, out var output, out var error);

                if (exitCode != 0 || !Directory.EnumerateFiles(exportDir, "*.inf", SearchOption.AllDirectories).Any())
                {
                    return new ExportResult
                    {
                        Success = false,
                        Message = $"pnputil 导出失败（退出码 {exitCode}）。{output} {error}".Trim()
                    };
                }

                // 安装脚本 + 说明
                var infInPackage = Directory.EnumerateFiles(exportDir, "*.inf", SearchOption.AllDirectories)
                    .Select(Path.GetFileName)
                    .FirstOrDefault() ?? publishedName;

                // 关键：cmd.exe 里 chcp 936 是 GBK 代码页，
                // 脚本必须按 GBK 写出，否则中文提示全是乱码
                File.WriteAllText(Path.Combine(exportDir, "install.cmd"),
                    BuildInstallScript(displayName, driverName, infInPackage, queueUri),
                    GetConsoleEncoding());

                File.WriteAllText(Path.Combine(exportDir, "使用说明.txt"),
                    BuildReadme(displayName, driverName, queueUri), new UTF8Encoding(true));

                // 打包
                var zipPath = Path.Combine(workRoot, safeQueue + "-driver.zip");
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }

                ZipFile.CreateFromDirectory(exportDir, zipPath, CompressionLevel.Optimal, false);

                return new ExportResult
                {
                    Success = true,
                    Message = $"驱动包已生成（驱动：{driverName}，INF：{publishedName}）",
                    ZipPath = zipPath,
                    FileName = safeQueue + "-driver.zip"
                };
            }
            catch (Exception ex)
            {
                return new ExportResult { Success = false, Message = "导出驱动包失败：" + ex.Message };
            }
        }

        /// <summary>
        /// 在 %windir%\inf\oem*.inf 中查找匹配的驱动 INF。
        /// 匹配依据：INF 文本里是否出现驱动的显示名（[Models] 段）或打印机名。
        /// </summary>
        private static string FindDriverInf(string driverName, string printerName, out string diagnosis)
        {
            diagnosis = string.Empty;
            var infDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "inf");

            if (!Directory.Exists(infDirectory))
            {
                diagnosis = "系统 INF 目录不存在";
                return null;
            }

            string[] candidates;
            try
            {
                candidates = Directory.GetFiles(infDirectory, "oem*.inf");
            }
            catch (Exception ex)
            {
                diagnosis = "读取 INF 目录失败：" + ex.Message;
                return null;
            }

            if (candidates.Length == 0)
            {
                diagnosis = "系统 INF 目录下没有 oem*.inf（驱动可能来自系统自带组件）";
                return null;
            }

            var matched = new List<string>();

            foreach (var file in candidates)
            {
                string text;
                try
                {
                    text = ReadInfText(file);
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                if (text.IndexOf(driverName, StringComparison.OrdinalIgnoreCase) >= 0
                    || (!string.IsNullOrWhiteSpace(printerName)
                        && text.IndexOf(printerName, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    matched.Add(file);
                }
            }

            if (matched.Count == 0)
            {
                diagnosis = $"已扫描 {candidates.Length} 个 INF，均未包含驱动名 '{driverName}'";
                return null;
            }

            if (matched.Count > 1)
            {
                diagnosis = $"匹配到 {matched.Count} 个 INF，已使用第一个：{Path.GetFileName(matched[0])}";
            }

            return matched[0];
        }

        /// <summary>INF 可能是 ANSI 或 UTF-16，两种都试</summary>
        private static string ReadInfText(string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            // UTF-16 LE BOM
            if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }

            // UTF-8 BOM
            if (bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            // 含大量 0 字节视为 UTF-16
            var zeroCount = bytes.Take(Math.Min(bytes.Length, 512)).Count(b => b == 0);
            if (zeroCount > 64)
            {
                return Encoding.Unicode.GetString(bytes);
            }

            return Encoding.Default.GetString(bytes);
        }

        /// <summary>控制台脚本编码：中文 Windows 用 GBK(936)，其它情况回退到系统 ANSI</summary>
        private static Encoding GetConsoleEncoding()
        {
            try
            {
                return Encoding.GetEncoding(936);
            }
            catch
            {
                return Encoding.Default;
            }
        }
        private static string BuildInstallScript(string printerName, string driverName, string infFileName, string queueUri)
        {
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 936 >nul 2>&1");
            sb.AppendLine("setlocal");
            sb.AppendLine("cd /d \"%~dp0\"");
            sb.AppendLine("echo ================================================");
            sb.AppendLine("echo  IPP Server 驱动安装（实验性功能）");
            sb.AppendLine($"echo  打印机：{printerName}");
            sb.AppendLine($"echo  驱动：{driverName}");
            sb.AppendLine($"echo  地址：{queueUri}");
            sb.AppendLine("echo ================================================");
            sb.AppendLine("echo.");
            sb.AppendLine("net session >nul 2>&1");
            sb.AppendLine("if errorlevel 1 (");
            sb.AppendLine("  echo [错误] 请右键点击本文件，选择\"以管理员身份运行\"。");
            sb.AppendLine("  pause");
            sb.AppendLine("  exit /b 1");
            sb.AppendLine(")");
            sb.AppendLine("echo [1/2] 正在安装打印机驱动...");
            sb.AppendLine($"rundll32 printui.dll,PrintUIEntry /ia /m \"{driverName}\" /f \"{infFileName}\"");
            sb.AppendLine("echo [2/2] 正在创建打印机...");
            sb.AppendLine($"rundll32 printui.dll,PrintUIEntry /if /b \"{printerName}\" /f \"{infFileName}\" /r \"{queueUri}\" /m \"{driverName}\"");
            sb.AppendLine("echo.");
            sb.AppendLine("echo 完成。请到\"设备和打印机\"中确认是否出现该打印机。");
            sb.AppendLine("pause");
            return sb.ToString();
        }

        private static string BuildReadme(string printerName, string driverName, string queueUri)
        {
            var sb = new StringBuilder();
            sb.AppendLine("IPP Server 驱动包（实验性功能）");
            sb.AppendLine("================================");
            sb.AppendLine();
            sb.AppendLine("打印机：" + printerName);
            sb.AppendLine("驱动：" + driverName);
            sb.AppendLine("打印地址：" + queueUri);
            sb.AppendLine();
            sb.AppendLine("安装步骤：");
            sb.AppendLine("  1. 解压本压缩包到本地文件夹；");
            sb.AppendLine("  2. 右键 install.cmd → 以管理员身份运行；");
            sb.AppendLine("  3. 完成后到「设备和打印机」确认。");
            sb.AppendLine();
            sb.AppendLine("说明：");
            sb.AppendLine("  · 本驱动包由共享主机上已安装的驱动导出，仅供内部使用；");
            sb.AppendLine("  · 请确认符合打印机厂商的许可条款后再分发；");
            sb.AppendLine("  · 仅包含 64 位驱动。");
            return sb.ToString();
        }

        /// <summary>把 "\\http://ip:631\HP1018" 这类连接名截成 "HP1018"</summary>
        private static string CleanDisplayName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "printer";
            }

            var index = name.LastIndexOf('\\');
            return index >= 0 && index < name.Length - 1 ? name.Substring(index + 1) : name;
        }

        private static string MakeSafeName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = (name ?? "printer").Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            return new string(chars);
        }

        private static int RunProcess(string fileName, string arguments, out string output, out string error)
        {
            output = string.Empty;
            error = string.Empty;

            var startInfo = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (var process = Process.Start(startInfo))
            {
                if (process == null)
                {
                    error = "无法启动进程";
                    return -1;
                }

                output = process.StandardOutput.ReadToEnd();
                error = process.StandardError.ReadToEnd();

                if (!process.WaitForExit(60000))
                {
                    try { process.Kill(); } catch { }
                    error = "pnputil 执行超时";
                    return -1;
                }

                return process.ExitCode;
            }
        }
    }
}
