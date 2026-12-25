using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;

namespace IppServer.Host
{
    internal static class Program
    {
        /// <summary>单实例互斥量名称（Global\ 可跨会话生效，避免不同用户会话各跑一个）</summary>
        private const string SingleInstanceMutexName = @"Global\IppServerHost.SingleInstance.6F2B1C4A";

        [STAThread]
        private static void Main(string[] args)
        {
            // 诊断模式需要控制台输出：本程序是 GUI 子系统（WinExe），
            // 从 cmd / PowerShell 直接运行时不会自动附加父控制台，Console 输出会丢失。
            if (args != null && args.Length >= 1
                && args[0].StartsWith("--", StringComparison.Ordinal)
                && !string.Equals(args[0], "--autorun", StringComparison.OrdinalIgnoreCase))
            {
                EnsureDiagnosticConsole();
            }

            // 诊断模式：导出打印机驱动包（实验性，需要 Win8+）
            //   IppServer.Host.exe --export-driver <打印机名> <队列URI> [输出目录]
            if (args != null && args.Length >= 3
                && string.Equals(args[0], "--export-driver", StringComparison.OrdinalIgnoreCase))
            {
                RunExportDriver(args[1], args[2], args.Length >= 4 ? args[3] : null);
                return;
            }

            // 诊断模式：IPP 规范一致性自测（对运行中的服务发起标准请求并校验响应）
            //   IppServer.Host.exe --ipp-selftest <ipp-uri> [报告文件]
            if (args != null && args.Length >= 2
                && string.Equals(args[0], "--ipp-selftest", StringComparison.OrdinalIgnoreCase))
            {
                RunIppSelfTest(args[1], args.Length >= 3 ? args[2] : null);
                return;
            }

            // 诊断模式：PWG 解码自测（构造已知像素的 PWG 数据，校验各色彩空间解码结果）
            //   IppServer.Host.exe --pwg-selftest [报告文件]
            if (args != null && args.Length >= 1
                && string.Equals(args[0], "--pwg-selftest", StringComparison.OrdinalIgnoreCase))
            {
                RunPwgSelfTest(args.Length >= 2 ? args[1] : null);
                return;
            }

            // 诊断模式：把 PWG Raster 渲染成 PNG（不打印），用于验证解码
            //   IppServer.Host.exe --pwg-test <pwg文件> [输出目录]
            if (args != null && args.Length >= 2
                && string.Equals(args[0], "--pwg-test", StringComparison.OrdinalIgnoreCase))
            {
                RunPwgTest(args[1], args.Length >= 3 ? args[2] : null);
                return;
            }

            // 诊断模式：直接打印一个 PDF（不经过 IPP），用于验证打印链路
            //   IppServer.Host.exe --print-test <pdf路径> <打印机名> [方向 3..6|auto] [输出PDF路径]
            //   auto 表示不带方向属性（跟随页面自身方向）；方向 4=横向、5=反向横向 等
            if (args != null && args.Length >= 3
                && string.Equals(args[0], "--print-test", StringComparison.OrdinalIgnoreCase))
            {
                RunPrintTest(args[1], args[2], args.Length >= 4 ? args[3] : null, args.Length >= 5 ? args[4] : null);
                return;
            }

            // 诊断模式：把 PDF 渲染成 PNG（不打印），用于验证渲染链路
            //   IppServer.Host.exe --render-test <pdf路径> [输出目录]
            if (args != null && args.Length >= 2
                && string.Equals(args[0], "--render-test", StringComparison.OrdinalIgnoreCase))
            {
                RunRenderTest(args[1], args.Length >= 3 ? args[2] : null);
                return;
            }

            // 诊断模式：打印机类型与能力诊断（判断能否 9100 直通、是否支持彩色）
            //   IppServer.Host.exe --printer-kind [打印机名]     不填则列出全部
            if (args != null && args.Length >= 1
                && string.Equals(args[0], "--printer-kind", StringComparison.OrdinalIgnoreCase))
            {
                RunPrinterKindDiagnostic(args.Length >= 2 ? args[1] : null);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var launchedFromAutorun = args?.Any(a => string.Equals(a, "--autorun", StringComparison.OrdinalIgnoreCase)) == true;
            // 单实例保护：避免用户重复双击导致两个进程抢同一个端口
            // 说明：诊断模式（--ipp-selftest / --export-driver 等）在上面已 return，不受此限制
            Mutex singleInstanceMutex = null;
            try
            {
                bool createdNew;
                singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);

                if (!createdNew)
                {
                    MessageBox.Show(
                        "IPP Server 已经在运行。\n\n"
                        + "请检查任务栏或屏幕右下角系统托盘中的程序窗口。\n\n"
                        + "如果确认程序已异常退出（例如被强制关闭），请稍等几秒后重试。",
                        "IPP Server",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Global\ 前缀在受限账户下可能无权限，退回 Local\ 再试一次
                try
                {
                    bool createdNewLocal;
                    singleInstanceMutex = new Mutex(true, SingleInstanceMutexName.Replace(@"Global\", @"Local\"), out createdNewLocal);
                    if (!createdNewLocal)
                    {
                        MessageBox.Show("IPP Server 已经在运行。", "IPP Server", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                }
                catch
                {
                    // 拿不到互斥量时放行，避免因为保护机制本身导致程序无法启动
                    singleInstanceMutex = null;
                }
            }
            catch
            {
                // 同上：保护失败不阻塞启动
                singleInstanceMutex = null;
            }

            try
            {
                Application.Run(new Ui.MainForm(launchedFromAutorun));
            }
            finally
            {
                try
                {
                    if (singleInstanceMutex != null)
                    {
                        singleInstanceMutex.ReleaseMutex();
                        singleInstanceMutex.Dispose();
                    }
                }
                catch
                {
                    // 释放失败不影响退出
                }
            }
        }

        /// <summary>
        /// IPP 规范一致性自测：向运行中的服务发起 Get-Printer-Attributes / Get-Jobs /
        /// Get-Job-Attributes，并用 IppConformanceValidator 校验每个响应。
        /// 只读，不会提交任何打印作业。
        /// </summary>
        /// <summary>导出驱动包（命令行诊断用，便于在没有 UI 的环境验证）</summary>
        private static void RunExportDriver(string printerName, string queueUri, string outputDirectory)
        {
            var workRoot = string.IsNullOrWhiteSpace(outputDirectory)
                ? Path.Combine(Path.GetTempPath(), "ipp-driver-export")
                : outputDirectory;

            Directory.CreateDirectory(workRoot);

            var lines = new List<string>();
            lines.Add("=== 驱动包导出（实验性） ===");
            lines.Add("打印机: " + printerName);
            lines.Add("队列 URI: " + queueUri);
            lines.Add("系统版本: " + Environment.OSVersion.Version);

            string supportedReason;
            lines.Add("支持性: " + (Printing.DriverPackageExporter.IsSupported(out supportedReason)
                ? "支持"
                : "不支持（" + supportedReason + "）"));

            if (string.IsNullOrEmpty(supportedReason))
            {
                var result = Printing.DriverPackageExporter.Export(printerName, queueUri, workRoot);
                lines.Add("结果: " + (result.Success ? "成功" : "失败"));
                lines.Add("信息: " + result.Message);
                if (result.Success)
                {
                    lines.Add("驱动包: " + result.ZipPath);
                }

                Environment.ExitCode = result.Success ? 0 : 1;
            }
            else
            {
                Environment.ExitCode = 2;
            }

            var reportPath = Path.Combine(workRoot, "export-result.txt");
            File.WriteAllText(reportPath, string.Join(Environment.NewLine, lines) + Environment.NewLine);
        }
        private static void RunIppSelfTest(string printerUri, string reportPath)
        {
            var lines = new List<string>();
            var errors = 0;
            var warnings = 0;

            lines.Add("=== IPP 规范一致性自测 ===");
            lines.Add("目标: " + printerUri);
            lines.Add(string.Empty);

            void Check(string title, byte[] response, bool printerAttributes = true)
            {
                lines.Add("[" + title + "]");

                if (response == null || response.Length < 8)
                {
                    lines.Add("  ERROR: 无响应或响应过短");
                    errors++;
                    lines.Add(string.Empty);
                    return;
                }

                var status = ((response[2] << 8) | response[3]);
                lines.Add($"  状态码: 0x{status:X4}，长度 {response.Length} 字节");

                var issues = Diagnostics.IppConformanceValidator.Validate(response, printerAttributes);
                if (issues.Count == 0)
                {
                    lines.Add("  OK：未发现问题");
                }
                else
                {
                    foreach (var issue in issues)
                    {
                        lines.Add("  " + issue);
                        if (issue.Level == "ERROR") { errors++; } else { warnings++; }
                    }
                }

                lines.Add(string.Empty);
            }

            try
            {
                Check("Get-Printer-Attributes (all)", IppClientHelper.Send(
                    printerUri,
                    IppClientHelper.BuildRequest(0x000B, printerUri, ("requested-attributes", "all"))));

                Check("Get-Jobs (all)", IppClientHelper.Send(
                    printerUri,
                    IppClientHelper.BuildRequest(0x000A, printerUri, ("which-jobs", "all"))), false);

                var jobId = IppClientHelper.TryFindLatestJobId(printerUri);
                if (jobId > 0)
                {
                    Check($"Get-Job-Attributes (job {jobId})", IppClientHelper.Send(
                        printerUri,
                        IppClientHelper.BuildRequest(0x0009, printerUri, ("job-id", jobId.ToString()))), false);
                }
                else
                {
                    // 没有活动作业时，用一个可能不存在的 job-id 探测错误响应格式
                    Check("Get-Job-Attributes (job-id=999999，应为 not-found)", IppClientHelper.Send(
                        printerUri,
                        IppClientHelper.BuildRequest(0x0009, printerUri, ("job-id", "999999"))), false);
                }
            }
            catch (Exception ex)
            {
                lines.Add("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                errors++;
            }

            lines.Insert(3, errors == 0
                ? (warnings == 0 ? "RESULT: PASS（全部符合规范）" : $"RESULT: PASS（{warnings} 个警告）")
                : $"RESULT: FAIL（{errors} 个错误，{warnings} 个警告）");
            lines.Insert(4, string.Empty);

            var target = string.IsNullOrWhiteSpace(reportPath)
                ? Path.Combine(Path.GetTempPath(), "ipp-selftest.txt")
                : reportPath;

            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? ".");
            File.WriteAllText(target, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            Environment.ExitCode = errors == 0 ? 0 : 1;
        }

        /// <summary>最小 IPP 客户端：构造请求并 POST 到打印机 URI</summary>
        private static class IppClientHelper
        {
            internal static byte[] BuildRequest(int operation, string printerUri, params (string Name, string Value)[] attributes)
            {
                using (var ms = new MemoryStream())
                {
                    WriteU16(ms, 0x0200);
                    WriteU16(ms, operation);
                    WriteU32(ms, 1);
                    ms.WriteByte(0x01); // operation-attributes-tag

                    WriteAttribute(ms, 0x47, "attributes-charset", "utf-8");
                    WriteAttribute(ms, 0x48, "attributes-natural-language", "en");
                    WriteAttribute(ms, 0x45, "printer-uri", printerUri);

                    if (attributes != null)
                    {
                        foreach (var attribute in attributes)
                        {
                            // job-id 必须是 integer
                            if (string.Equals(attribute.Name, "job-id", StringComparison.OrdinalIgnoreCase)
                                && int.TryParse(attribute.Value, out var jobId))
                            {
                                ms.WriteByte(0x21);
                                WriteU16(ms, attribute.Name.Length);
                                var nameBytes = Encoding.ASCII.GetBytes(attribute.Name);
                                ms.Write(nameBytes, 0, nameBytes.Length);
                                WriteU16(ms, 4);
                                WriteU32(ms, jobId);
                            }
                            else
                            {
                                WriteAttribute(ms, 0x44, attribute.Name, attribute.Value);
                            }
                        }
                    }

                    ms.WriteByte(0x03);
                    return ms.ToArray();
                }
            }

            internal static byte[] Send(string printerUri, byte[] payload)
            {
                var uri = new Uri(printerUri.Replace("ipp://", "http://").Replace("ipps://", "https://"));
                var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(uri);
                request.Method = "POST";
                request.ContentType = "application/ipp";
                request.ContentLength = payload.Length;
                request.Timeout = 10000;

                using (var stream = request.GetRequestStream())
                {
                    stream.Write(payload, 0, payload.Length);
                }

                using (var response = (System.Net.HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    return ms.ToArray();
                }
            }

            internal static int TryFindLatestJobId(string printerUri)
            {
                try
                {
                    var response = Send(printerUri, BuildRequest(0x000A, printerUri, ("which-jobs", "all")));
                    var latest = 0;
                    // 粗略扫描 job-id（tag 0x21 + 名称 "job-id"）
                    var nameBytes = Encoding.ASCII.GetBytes("job-id");
                    for (var i = 0; i + nameBytes.Length + 7 < response.Length; i++)
                    {
                        if (response[i] != 0x21)
                        {
                            continue;
                        }

                        var match = true;
                        for (var j = 0; j < nameBytes.Length; j++)
                        {
                            if (response[i + 3 + j] != nameBytes[j]) { match = false; break; }
                        }

                        if (!match)
                        {
                            continue;
                        }

                        var valueOffset = i + 3 + nameBytes.Length + 2;
                        if (valueOffset + 3 >= response.Length)
                        {
                            continue;
                        }

                        var value = (response[valueOffset] << 24) | (response[valueOffset + 1] << 16)
                                    | (response[valueOffset + 2] << 8) | response[valueOffset + 3];

                        if (value > latest)
                        {
                            latest = value;
                        }
                    }

                    return latest;
                }
                catch
                {
                    return 0;
                }
            }

            private static void WriteAttribute(Stream stream, byte tag, string name, string value)
            {
                var nameBytes = Encoding.ASCII.GetBytes(name ?? string.Empty);
                var valueBytes = Encoding.UTF8.GetBytes(value ?? string.Empty);

                stream.WriteByte(tag);
                WriteU16(stream, nameBytes.Length);
                stream.Write(nameBytes, 0, nameBytes.Length);
                WriteU16(stream, valueBytes.Length);
                stream.Write(valueBytes, 0, valueBytes.Length);
            }

            private static void WriteU16(Stream stream, int value)
            {
                stream.WriteByte((byte)(value >> 8));
                stream.WriteByte((byte)value);
            }

            private static void WriteU32(Stream stream, int value)
            {
                stream.WriteByte((byte)(value >> 24));
                stream.WriteByte((byte)(value >> 16));
                stream.WriteByte((byte)(value >> 8));
                stream.WriteByte((byte)value);
            }
        }
        private static void RunPwgSelfTest(string reportPath)
        {
            var lines = new System.Collections.Generic.List<string>();
            var failures = 0;

            void Check(string name, System.Drawing.Color actual, System.Drawing.Color expected, int tolerance = 8)
            {
                var ok = Math.Abs(actual.R - expected.R) <= tolerance
                         && Math.Abs(actual.G - expected.G) <= tolerance
                         && Math.Abs(actual.B - expected.B) <= tolerance;

                if (!ok)
                {
                    failures++;
                }

                lines.Add(string.Format("{0} {1}: actual=({2},{3},{4}) expected=({5},{6},{7})",
                    ok ? "PASS" : "FAIL", name,
                    actual.R, actual.G, actual.B,
                    expected.R, expected.G, expected.B));
            }

            try
            {
                // 1) 1bpp K：全 0 => 白；全 1 => 黑
                var monoWhite = BuildPwgForTest(16, 4, 1, 3, new byte[16 * 4 / 8]);
                using (var bmp = Printing.PwgRasterRenderer.DecodeAll(monoWhite)[0])
                {
                    Check("1bpp-K 全0", bmp.GetPixel(0, 0), System.Drawing.Color.White);
                }

                var monoBlack = BuildPwgForTest(16, 4, 1, 3, Enumerable.Repeat((byte)0xFF, 16 * 4 / 8).ToArray());
                using (var bmp = Printing.PwgRasterRenderer.DecodeAll(monoBlack)[0])
                {
                    Check("1bpp-K 全1", bmp.GetPixel(0, 0), System.Drawing.Color.Black);
                }

                // 2) 8bpp K：0 => 白；255 => 黑
                var gray = new byte[4 * 2];
                gray[0] = 0; gray[1] = 255; gray[2] = 0; gray[3] = 255;
                gray[4] = 255; gray[5] = 0; gray[6] = 255; gray[7] = 0;
                var grayPwg = BuildPwgForTest(4, 2, 8, 3, gray);
                using (var bmp = Printing.PwgRasterRenderer.DecodeAll(grayPwg)[0])
                {
                    Check("8bpp-K 像素0", bmp.GetPixel(0, 0), System.Drawing.Color.White);
                    Check("8bpp-K 像素1", bmp.GetPixel(1, 0), System.Drawing.Color.Black);
                }

                // 3) 24bpp RGB：左红右蓝
                var rgb = new byte[8 * 2 * 3];
                for (var y = 0; y < 2; y++)
                {
                    for (var x = 0; x < 8; x++)
                    {
                        var p = (y * 8 + x) * 3;
                        if (x < 4) { rgb[p] = 255; rgb[p + 1] = 0; rgb[p + 2] = 0; }
                        else { rgb[p] = 0; rgb[p + 1] = 0; rgb[p + 2] = 255; }
                    }
                }

                var rgbPwg = BuildPwgForTest(8, 2, 24, 1, rgb);
                using (var bmp = Printing.PwgRasterRenderer.DecodeAll(rgbPwg)[0])
                {
                    Check("RGB 红", bmp.GetPixel(0, 0), System.Drawing.Color.Red);
                    Check("RGB 蓝", bmp.GetPixel(7, 0), System.Drawing.Color.Blue);
                }

                // 4) 32bpp CMYK：左青右黑
                var cmyk = new byte[8 * 2 * 4];
                for (var y = 0; y < 2; y++)
                {
                    for (var x = 0; x < 8; x++)
                    {
                        var p = (y * 8 + x) * 4;
                        if (x < 4) { cmyk[p] = 255; cmyk[p + 1] = 0; cmyk[p + 2] = 0; cmyk[p + 3] = 0; }
                        else { cmyk[p] = 0; cmyk[p + 1] = 0; cmyk[p + 2] = 0; cmyk[p + 3] = 255; }
                    }
                }

                var cmykPwg = BuildPwgForTest(8, 2, 32, 6, cmyk);
                using (var bmp = Printing.PwgRasterRenderer.DecodeAll(cmykPwg)[0])
                {
                    Check("CMYK 青", bmp.GetPixel(0, 0), System.Drawing.Color.Cyan);
                    Check("CMYK 黑", bmp.GetPixel(7, 0), System.Drawing.Color.Black);
                }

                // 5) URF（Apple Raster）：左白右黑，8bpp 灰度
                var urfPixels = new byte[8 * 2];
                for (var y = 0; y < 2; y++)
                {
                    for (var x = 0; x < 8; x++)
                    {
                        urfPixels[y * 8 + x] = (byte)(x < 4 ? 0 : 255);
                    }
                }

                var urf = BuildUrfForTest(8, 2, 8, 0, urfPixels);
                using (var bmp = Printing.UrfRasterRenderer.DecodeAll(urf)[0])
                {
                    Check("URF 灰白", bmp.GetPixel(0, 0), System.Drawing.Color.White);
                    Check("URF 灰黑", bmp.GetPixel(7, 0), System.Drawing.Color.Black);
                }
            }
            catch (Exception ex)
            {
                failures++;
                lines.Add("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
            }

            lines.Insert(0, failures == 0 ? "RESULT: ALL PASS" : "RESULT: " + failures + " FAILURE(S)");

            var target = string.IsNullOrWhiteSpace(reportPath)
                ? Path.Combine(Path.GetTempPath(), "pwg-selftest.txt")
                : reportPath;

            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? ".");
            File.WriteAllText(target, string.Join(Environment.NewLine, lines) + Environment.NewLine);
            Environment.ExitCode = failures == 0 ? 0 : 1;
        }

        private static byte[] BuildUrfForTest(int width, int height, int bitsPerPixel, int colorSpace, byte[] pixels)
        {
            var bytesPerLine = (width * bitsPerPixel + 7) / 8;

            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[] { 0x55, 0x4E, 0x49, 0x52, 0x41, 0x53, 0x54, 0x00 }, 0, 8); // "UNIRAST\0"
                ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);                                        // 页数 = 1

                var header = new byte[32];
                header[0] = (byte)bitsPerPixel;
                header[1] = (byte)colorSpace;
                header[0x0C] = (byte)(width >> 24); header[0x0D] = (byte)(width >> 16); header[0x0E] = (byte)(width >> 8); header[0x0F] = (byte)width;
                header[0x10] = (byte)(height >> 24); header[0x11] = (byte)(height >> 16); header[0x12] = (byte)(height >> 8); header[0x13] = (byte)height;
                header[0x14] = 0; header[0x15] = 0; header[0x16] = 0x01; header[0x17] = 0x2C;   // 300 dpi
                ms.Write(header, 0, header.Length);

                for (var y = 0; y < height; y++)
                {
                    ms.WriteByte(0); // 行重复次数 1
                    var offset = y * bytesPerLine;
                    var remaining = bytesPerLine;

                    while (remaining > 0)
                    {
                        var count = Math.Min(128, remaining);

                        if (count == 1)
                        {
                            ms.WriteByte(0);
                            ms.WriteByte(pixels[offset]);
                        }
                        else
                        {
                            ms.WriteByte((byte)(257 - count));
                            ms.Write(pixels, offset, count);
                        }

                        offset += count;
                        remaining -= count;
                    }
                }

                return ms.ToArray();
            }
        }
        private static byte[] BuildPwgForTest(int width, int height, int bitsPerPixel, int colorSpace, byte[] pixels)
        {
            const int headerSize = 1796;
            var bytesPerLine = (width * bitsPerPixel + 7) / 8;
            var header = new byte[headerSize];
            var magic = System.Text.Encoding.ASCII.GetBytes("PwgRaster");
            Array.Copy(magic, header, magic.Length);

            void Put(int offset, int value)
            {
                header[offset] = (byte)(value >> 24);
                header[offset + 1] = (byte)(value >> 16);
                header[offset + 2] = (byte)(value >> 8);
                header[offset + 3] = (byte)value;
            }

            Put(276, 300);
            Put(280, 300);
            Put(372, width);
            Put(376, height);
            Put(388, bitsPerPixel);
            Put(392, bytesPerLine);
            Put(400, colorSpace);

            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[] { 0x52, 0x61, 0x53, 0x32 }, 0, 4);
                ms.Write(header, 0, header.Length);

                for (var y = 0; y < height; y++)
                {
                    ms.WriteByte(0); // 重复次数 1
                    var offset = y * bytesPerLine;
                    var remaining = bytesPerLine;

                    while (remaining > 0)
                    {
                        var count = Math.Min(128, remaining);

                        if (count == 1)
                        {
                            ms.WriteByte(0); // 重复 1 次
                            ms.WriteByte(pixels[offset]);
                        }
                        else
                        {
                            ms.WriteByte((byte)(257 - count)); // 字面 count 字节
                            ms.Write(pixels, offset, count);
                        }

                        offset += count;
                        remaining -= count;
                    }
                }

                return ms.ToArray();
            }
        }
        private static void RunPwgTest(string pwgPath, string outputDirectory)
        {
            var resultFile = Path.Combine(
                string.IsNullOrWhiteSpace(outputDirectory) ? Path.GetTempPath() : outputDirectory,
                "pwg-result.txt");

            try
            {
                var output = string.IsNullOrWhiteSpace(outputDirectory)
                    ? Path.Combine(Path.GetTempPath(), "ipp-pwg")
                    : outputDirectory;

                var data = File.ReadAllBytes(pwgPath);
                var pages = Printing.PwgRasterRenderer.RenderToPngFiles(data, output);

                File.WriteAllText(resultFile, "OK pages=" + pages + Environment.NewLine + "output=" + output + Environment.NewLine);
                Environment.ExitCode = 0;
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(resultFile, "FAIL " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine);
                }
                catch { }
                Environment.ExitCode = 1;
            }
        }

        private static void RunPrintTest(string pdfPath, string printerName, string orientationArg, string printToFile)
        {
            var resultFile = Path.Combine(Path.GetTempPath(), "print-result.txt");
            try
            {
                int? orientation = null;
                if (!string.IsNullOrWhiteSpace(orientationArg)
                    && !string.Equals(orientationArg, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(orientationArg, out var parsed) && parsed >= 3 && parsed <= 6)
                    {
                        orientation = parsed;
                    }
                    else
                    {
                        throw new ArgumentException("方向参数必须是 auto 或 3..6（3=纵向 4=横向 5=反向横向 6=反向纵向）");
                    }
                }

                var pdf = File.ReadAllBytes(pdfPath);
                var detail = new System.Text.StringBuilder();
                var pages = Printing.PdfRenderer.PrintPdf(pdf, printerName, "PrintTest " + DateTime.Now.ToString("HHmmss"), 300,
                    message => detail.AppendLine(message), orientation, printToFile);
                File.WriteAllText(resultFile, "OK pages=" + pages + Environment.NewLine + detail);
                Environment.ExitCode = 0;
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(resultFile, "FAIL " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine
                        + (ex.InnerException != null ? "inner: " + ex.InnerException.Message : string.Empty) + Environment.NewLine);
                }
                catch { }
                Environment.ExitCode = 1;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        private const int AttachParentProcess = -1;

        /// <summary>诊断模式是否有可用的控制台输出（附加成功 / 新建成功 / 已重定向到文件）</summary>
        private static bool _diagnosticConsoleReady;

        /// <summary>诊断模式是否自己新建了控制台（从资源管理器双击启动时才会发生）</summary>
        private static bool _diagnosticConsoleAllocated;

        /// <summary>
        /// 让诊断命令的输出可见：附加到父控制台；若没有父控制台则新建一个。
        /// 输出已重定向到文件时保持原样（重定向本身就能正确捕获）。
        /// </summary>
        private static void EnsureDiagnosticConsole()
        {
            try
            {
                // 已重定向（>& file、管道）时不要动控制台，否则会抢走重定向句柄
                if (Console.IsOutputRedirected)
                {
                    _diagnosticConsoleReady = true;
                    return;
                }

                var attached = AttachConsole(AttachParentProcess);
                var allocated = false;

                if (!attached)
                {
                    allocated = AllocConsole();
                }

                if (attached || allocated)
                {
                    _diagnosticConsoleReady = true;
                    _diagnosticConsoleAllocated = allocated;

                    var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                    Console.SetOut(stdout);

                    var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                    Console.SetError(stderr);
                }
            }
            catch
            {
                // 控制台不可用时忽略，后续会回退到文件 + 弹窗
            }
        }

        /// <summary>
        /// 打印机类型与能力诊断：输出驱动、打印处理器、数据类型、v4 判定、彩色能力与最终结论。
        /// 用于现场排查"为什么提示是 GDI 打印机"、"为什么打不出彩色"。
        /// </summary>
        private static void RunPrinterKindDiagnostic(string printerName)
        {
            var lines = new List<string>();
            lines.Add("打印机类型诊断  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            lines.Add(new string('-', 96));

            List<string> names;
            if (!string.IsNullOrWhiteSpace(printerName))
            {
                names = new List<string> { printerName.Trim() };
            }
            else
            {
                names = new List<string>();
                foreach (var installed in System.Drawing.Printing.PrinterSettings.InstalledPrinters)
                {
                    var installedName = installed == null ? null : installed.ToString();
                    if (!string.IsNullOrWhiteSpace(installedName))
                    {
                        names.Add(installedName);
                    }
                }
            }

            foreach (var name in names)
            {
                var kind = Diagnostics.PrinterKindDetector.Detect(name);

                var v4 = false;
                try
                {
                    v4 = Printing.PrintDriverInfo.IsV4Driver(name);
                }
                catch
                {
                    v4 = false;
                }

                var supportsColor = false;
                try
                {
                    supportsColor = Diagnostics.PrinterCapabilityProvider.Get(name).SupportsColor;
                }
                catch
                {
                    supportsColor = false;
                }

                var pdlMarker = Diagnostics.PrinterKindDetector.HasStandardPdlMarker(name, kind.DriverName);

                lines.Add("打印机：" + name);
                lines.Add("  驱动名      ：" + (string.IsNullOrEmpty(kind.DriverName) ? "(未知)" : kind.DriverName));
                lines.Add("  端口        ：" + (string.IsNullOrEmpty(kind.PortName) ? "(未知)" : kind.PortName));
                lines.Add("  打印处理器  ：" + (string.IsNullOrEmpty(kind.PrintProcessor) ? "(未知)" : kind.PrintProcessor));
                lines.Add("  数据类型    ：" + (string.IsNullOrEmpty(kind.Datatype) ? "(未知)" : kind.Datatype));
                lines.Add("  v4 类驱动   ：" + (v4 ? "是" : "否"));
                lines.Add("  PCL/PS 标记 ：" + (pdlMarker ? "有" : "无"));
                lines.Add("  支持彩色    ：" + (supportsColor ? "是" : "否"));
                lines.Add("  判定结果    ：" + (kind.IsHostBased ? "主机型(GDI)，不建议 TCP 9100" : "标准打印语言，可用 TCP 9100"));
                lines.Add("  判定依据    ：" + kind.Reason);
                lines.Add("");
            }

            foreach (var line in lines)
            {
                Console.WriteLine(line);
            }

            // 同时落盘一份：控制台窗口一闪而过（或从资源管理器启动）时也能看到结果
            try
            {
                var reportPath = Path.Combine(Path.GetTempPath(), "ipp-printer-kind.txt");
                File.WriteAllLines(reportPath, lines, Encoding.UTF8);
                Console.WriteLine("报告已保存：" + reportPath);
            }
            catch
            {
                // 写文件失败不影响控制台输出
            }

            // 完全没有可用控制台（例如从资源管理器启动且新建控制台也失败）时，用弹窗展示
            if (!_diagnosticConsoleReady && Environment.UserInteractive)
            {
                MessageBox.Show(
                    string.Join(Environment.NewLine, lines),
                    "打印机类型诊断",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            // 新分配了控制台（从资源管理器启动）时，等一下再关闭，否则窗口会一闪而过
            if (_diagnosticConsoleAllocated && Environment.UserInteractive)
            {
                Console.WriteLine();
                Console.WriteLine("按任意键关闭...");
                try { Console.ReadKey(true); } catch { }
            }
        }

        private static void RunRenderTest(string pdfPath, string outputDirectory)
        {
            var resultFile = Path.Combine(
                string.IsNullOrWhiteSpace(outputDirectory)
                    ? Path.GetTempPath()
                    : outputDirectory,
                "render-result.txt");

            try
            {
                var output = string.IsNullOrWhiteSpace(outputDirectory)
                    ? Path.Combine(Path.GetTempPath(), "ipp-render")
                    : outputDirectory;

                Directory.CreateDirectory(output);

                var pdf = File.ReadAllBytes(pdfPath);
                var pages = Printing.PdfRenderer.RenderToPngFiles(pdf, output, 150);

                File.WriteAllText(resultFile,
                    "OK" + Environment.NewLine +
                    "pages=" + pages + Environment.NewLine +
                    "output=" + output + Environment.NewLine);
                Environment.ExitCode = 0;
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(resultFile,
                        "FAIL" + Environment.NewLine +
                        ex.GetType().Name + ": " + ex.Message + Environment.NewLine +
                        (ex.InnerException != null ? "inner: " + ex.InnerException.Message + Environment.NewLine : string.Empty));
                }
                catch
                {
                    // 结果写不出去也不影响退出码
                }

                Environment.ExitCode = 1;
            }
        }
    }
}
