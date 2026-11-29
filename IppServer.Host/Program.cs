using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace IppServer.Host
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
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
            //   IppServer.Host.exe --print-test <pdf路径> <打印机名>
            if (args != null && args.Length >= 3
                && string.Equals(args[0], "--print-test", StringComparison.OrdinalIgnoreCase))
            {
                RunPrintTest(args[1], args[2]);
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

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var launchedFromAutorun = args?.Any(a => string.Equals(a, "--autorun", StringComparison.OrdinalIgnoreCase)) == true;
            Application.Run(new Ui.MainForm(launchedFromAutorun));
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

        private static void RunPrintTest(string pdfPath, string printerName)
        {
            var resultFile = Path.Combine(Path.GetTempPath(), "print-result.txt");
            try
            {
                var pdf = File.ReadAllBytes(pdfPath);
                var pages = Printing.PdfRenderer.PrintPdf(pdf, printerName, "PrintTest " + DateTime.Now.ToString("HHmmss"), 300);
                File.WriteAllText(resultFile, "OK pages=" + pages + Environment.NewLine);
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
