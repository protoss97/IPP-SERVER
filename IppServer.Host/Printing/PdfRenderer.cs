using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using PdfiumViewer;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 服务端渲染：把客户端发来的 PDF 渲染成位图，再用本机打印机驱动打印。
    ///
    /// 这是"无驱动客户端"能打印的前提：
    ///   客户端（UOS/麒麟/macOS/手机）只发 PDF，不需要安装任何打印机驱动；
    ///   服务端用 PDFium 渲染成位图，再交给 Windows 驱动（HP1018 驱动会把它转成 ZJS）。
    /// </summary>
    internal static class PdfRenderer
    {
        /// <summary>
        /// 把 PDF 的每一页渲染成 PNG 文件（用于不打印的验证）。
        /// 返回页数。
        /// </summary>
        public static int RenderToPngFiles(byte[] pdf, string outputDirectory, int dpi = 150)
        {
            if (pdf == null || pdf.Length == 0)
            {
                throw new ArgumentException("PDF 数据为空", nameof(pdf));
            }

            Directory.CreateDirectory(outputDirectory);

            using (var document = OpenDocument(pdf))
            {
                for (var page = 0; page < document.PageCount; page++)
                {
                    using (var bitmap = RenderPage(document, page, dpi))
                    {
                        var path = Path.Combine(outputDirectory, $"page-{page + 1:D3}.png");
                        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }

                return document.PageCount;
            }
        }

        /// <summary>
        /// 把 PDF 打印到指定打印机（逐页渲染、逐页打印，避免大文档占用过多内存）。
        ///
        /// 输出语义：按 PDF 页面的真实物理尺寸 1:1 打印，纸比页面大时贴左上角，
        /// 页面比纸大时才缩小，绝不放大（与 IPP 声明的 pdf-fit-to-page-default=false 一致）。
        /// 页面方向：显式携带 orientation-requested 时按 IPP 方向输出；未携带时跟随页面自身宽高，
        /// 横向页面使用横向纸张（不切换纸张大小/类型），与 Windows 本机驱动横向打印一致。
        /// </summary>
        /// <param name="orientationRequested">IPP orientation-requested（3/4/5/6），null 表示跟随页面方向</param>
        /// <param name="printToFile">诊断用：非空时通过 PrintToFile 输出（例如 Microsoft Print to PDF）</param>
        public static int PrintPdf(byte[] pdf, string printerName, string documentName, int dpi = 300, Action<string> log = null,
            int? orientationRequested = null, string printToFile = null)
        {
            // 重要：GDI+ 的 PrintDocument.Print() 在多数打印机驱动上要求 STA 线程。
            // 从线程池（MTA，例如 HttpListener 回调 / Task.Run）直接调用会出现
            // "调用成功返回、但打印机毫无反应"的静默失败（实测踩坑）。
            if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
            {
                return PrintPdfCore(pdf, printerName, documentName, dpi, log, orientationRequested, printToFile);
            }

            var result = 0;
            Exception failure = null;
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    result = PrintPdfCore(pdf, printerName, documentName, dpi, log, orientationRequested, printToFile);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });

            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();

            if (failure != null)
            {
                throw new InvalidOperationException("PDF 打印失败：" + failure.Message, failure);
            }

            return result;
        }

        private static int PrintPdfCore(byte[] pdf, string printerName, string documentName, int dpi, Action<string> log,
            int? orientationRequested, string printToFile)
        {
            if (pdf == null || pdf.Length == 0)
            {
                throw new ArgumentException("PDF 数据为空", nameof(pdf));
            }

            if (string.IsNullOrWhiteSpace(printerName))
            {
                throw new ArgumentException("打印机名为空", nameof(printerName));
            }

            using (var document = OpenDocument(pdf))
            {
                var pageCount = document.PageCount;
                if (pageCount == 0)
                {
                    return 0;
                }

                using (var printDocument = new PrintDocument())
                {
                    printDocument.PrinterSettings.PrinterName = printerName;
                    printDocument.DocumentName = string.IsNullOrWhiteSpace(documentName) ? "IPP PDF Job" : documentName;

                    if (!string.IsNullOrWhiteSpace(printToFile))
                    {
                        printDocument.PrinterSettings.PrintToFile = true;
                        printDocument.PrinterSettings.PrintFileName = printToFile;
                    }

                    // 关键：页边距清零、坐标以整张纸为基准。
                    // PrintDocument 默认 Margins = 1 英寸，之前按 e.MarginBounds 缩放，
                    // 导致 A4 内容被打成 75.8%（现场"小了一圈"）。
                    printDocument.OriginAtMargins = false;
                    printDocument.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);

                    if (!printDocument.PrinterSettings.IsValid)
                    {
                        throw new InvalidOperationException($"打印机 [{printerName}] 不可用");
                    }

                    // 每页打印前先切纸张方向：纸张大小/类型不变，只让驱动把同一张 A4 按横向输出。
                    // QueryPageSettings 在每个 PrintPage 之前触发，逐页决定可支持同一 PDF 内纵横混排。
                    var queryIndex = 0;
                    printDocument.QueryPageSettings += (sender, e) =>
                    {
                        var pageIndex = Math.Min(queryIndex++, pageCount - 1);
                        var size = document.PageSizes[pageIndex];
                        var width = (float)(size.Width / 72.0 * 100.0);
                        var height = (float)(size.Height / 72.0 * 100.0);

                        e.PageSettings.Margins = new Margins(0, 0, 0, 0);
                        e.PageSettings.Landscape = PrintOrientation.UseLandscapePaper(width, height, orientationRequested);
                    };

                    var currentPage = 0;

                    printDocument.PrintPage += (sender, e) =>
                    {
                        var pageIndex = currentPage;

                        // 页面物理尺寸：PDF 页面单位是点（1/72 英寸），换算成 1/100 英寸。
                        // 与渲染 dpi 无关，所以渲染成 300dpi 也不会改变出纸尺寸。
                        var pageSize = document.PageSizes[pageIndex];
                        var pageWidth = (float)(pageSize.Width / 72.0 * 100.0);
                        var pageHeight = (float)(pageSize.Height / 72.0 * 100.0);

                        // 显式方向与页面自身方向不一致时旋转内容；方向一致时不旋转。
                        // 例如：纵向 PDF + orientation-requested=4 → 内容逆时针 90° 铺满横向 A4；
                        // 横向 PDF + 未携带方向 → 不旋转，直接按横向 A4 1:1 输出。
                        var rotation = PrintOrientation.ResolveClockwiseRotation(pageWidth, pageHeight, orientationRequested);
                        PrintOrientation.RotatedSize(pageWidth, pageHeight, rotation, out var drawWidth, out var drawHeight);

                        var paper = e.PageBounds;   // 整张纸（默认纸张，方向由 QueryPageSettings 决定）
                        var printable = PrintSizing.PrintableAreaRect(e.PageSettings);
                        var target = PrintSizing.PhysicalTopLeft(paper, drawWidth, drawHeight);

                        if (log != null)
                        {
                            log(string.Format(
                                "[打印] PDF 按实际大小输出：第 {0}/{1} 页，方向 {2}，纸张 {3}x{4}（{5}），原页 {6:F0}x{7:F0}，旋转 {8}°（顺时针），绘制 {9:F0}x{10:F0}，可打印区偏移 {11:F0},{12:F0}（1/100 英寸，与纸边左上角对齐）",
                                pageIndex + 1, pageCount,
                                PrintOrientation.Describe(orientationRequested),
                                paper.Width, paper.Height, e.PageSettings.Landscape ? "横向" : "纵向",
                                pageWidth, pageHeight, rotation,
                                target.Width, target.Height,
                                printable.X, printable.Y));
                        }

                        using (var bitmap = RenderPage(document, pageIndex, dpi))
                        {
                            var drawBitmap = PrintOrientation.RotateBitmap(bitmap, rotation);
                            try
                            {
                                // 用 GDI 位图 blit（而不是 Graphics.DrawImage）：
                                // HP 的 PCLm 驱动会把 GDI+ 的位图整体多偏移一个硬边距
                                e.Graphics.PageUnit = GraphicsUnit.Display;   // 1/100 英寸
                                PageBitmapPrinter.DrawPage(e.Graphics, drawBitmap, target, printable);
                            }
                            finally
                            {
                                if (!ReferenceEquals(drawBitmap, bitmap))
                                {
                                    drawBitmap.Dispose();
                                }
                            }
                        }

                        currentPage++;
                        e.HasMorePages = currentPage < pageCount;
                    };

                    printDocument.Print();
                }

                return pageCount;
            }
        }

        private static readonly object InitLock = new object();
        private static bool _pdfiumReady;

        /// <summary>
        /// 确保 PDFium 原生库就位。
        /// pdfium.dll 以嵌入资源打包进 exe，首次使用时释放到 exe 同级的 x64\ 目录——
        /// PdfiumViewer 会按默认规则在该目录查找原生库。
        /// 若 exe 所在目录不可写（如 Program Files），则退回临时目录并加入 DLL 搜索路径。
        /// </summary>
        private static void EnsurePdfiumLoaded()
        {
            if (_pdfiumReady)
            {
                return;
            }

            lock (InitLock)
            {
                if (_pdfiumReady)
                {
                    return;
                }

                try
                {
                    var assembly = typeof(PdfRenderer).Assembly;
                    using (var stream = assembly.GetManifestResourceStream("IppServer.Host.Native.pdfium.dll"))
                    {
                        if (stream == null)
                        {
                            return;
                        }

                        var bytes = new byte[stream.Length];
                        stream.Read(bytes, 0, bytes.Length);

                        if (!TryWriteNativeDll(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "x64"), bytes))
                        {
                            var fallback = Path.Combine(Path.GetTempPath(), "IppServerNative");
                            if (TryWriteNativeDll(fallback, bytes))
                            {
                                SetDllDirectory(fallback);
                            }
                        }
                    }
                }
                finally
                {
                    _pdfiumReady = true;
                }
            }
        }

        private static bool TryWriteNativeDll(string directory, byte[] bytes)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "pdfium.dll");

                // 已存在且大小一致则复用，避免每次启动重写 15MB
                var info = new FileInfo(path);
                if (info.Exists && info.Length == bytes.Length)
                {
                    return true;
                }

                File.WriteAllBytes(path, bytes);
                return true;
            }
            catch
            {
                return false;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        private static PdfDocument OpenDocument(byte[] pdf)
        {
            EnsurePdfiumLoaded();
            // PdfiumViewer 需要一个流；用 MemoryStream 并保持打开（文档生命周期内有效）
            var stream = new MemoryStream(pdf, writable: false);
            return PdfDocument.Load(stream);
        }

        private static Bitmap RenderPage(PdfDocument document, int pageIndex, int dpi)
        {
            var size = document.PageSizes[pageIndex];
            var widthPx = Math.Max(1, (int)Math.Round(size.Width / 72.0 * dpi));
            var heightPx = Math.Max(1, (int)Math.Round(size.Height / 72.0 * dpi));

            return (Bitmap)document.Render(pageIndex, widthPx, heightPx, dpi, dpi, true);
        }
    }
}
