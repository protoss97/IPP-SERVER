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
