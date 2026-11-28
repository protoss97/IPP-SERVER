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
