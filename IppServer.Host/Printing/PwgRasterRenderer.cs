using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// PWG Raster 解码与打印。
    ///
    /// CUPS 的 "IPP Everywhere" 通用驱动（system-config-printer 里那个 "Generic IPP Everywhere"）
    /// 会把文档渲染成 PWG Raster 再发过来，因此必须能解析它，否则麒麟图形界面装的队列永远打不出来。
    ///
    /// 文件结构（经真实样本逐字节验证）：
    ///   [0..3]      "RaS2" 同步字
    ///   [4..1799]   1796 字节页头（CUPS page header 布局，大端）
    ///                 +372 Width, +376 Height, +392 BytesPerLine, +388 BitsPerPixel
    ///                 +400 ColorSpace, +276/+280 Resolution
    ///   [1800..]    光栅数据：每行 BytesPerLine 字节 × Height 行，CUPS 的 PackBits 变体 RLE
    /// </summary>
    internal static class PwgRasterRenderer
    {
        private const int SyncLength = 4;
        private const int PageHeaderSize = 1796;

        internal sealed class PageHeader
        {
            public int Width;
            public int Height;
            public int DpiX = 300;
            public int DpiY = 300;
            public int BitsPerPixel = 8;
            public int BytesPerLine;
            public int ColorSpace;
        }

        /// <summary>把每页渲染成 PNG（诊断用）</summary>
        public static int RenderToPngFiles(byte[] data, string outputDirectory)
        {
            System.IO.Directory.CreateDirectory(outputDirectory);
            var pages = DecodePages(data);

            for (var i = 0; i < pages.Count; i++)
            {
                using (var bitmap = pages[i])
                {
                    bitmap.Save(System.IO.Path.Combine(outputDirectory, $"pwg-page-{i + 1:D3}.png"), ImageFormat.Png);
                }
            }

            return pages.Count;
        }

        /// <summary>打印 PWG Raster（强制在 STA 线程执行）</summary>
        public static int PrintPwg(byte[] data, string printerName, string documentName, Action<string> log = null,
            int? orientationRequested = null)
        {
            if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
            {
                return PrintPwgCore(data, printerName, documentName, log, orientationRequested);
            }

            var result = 0;
            Exception failure = null;
            var thread = new System.Threading.Thread(() =>
            {
                try { result = PrintPwgCore(data, printerName, documentName, log, orientationRequested); }
                catch (Exception ex) { failure = ex; }
            });

            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();

            if (failure != null)
            {
                throw new InvalidOperationException("PWG 打印失败：" + failure.Message, failure);
            }

            return result;
        }

        private static int PrintPwgCore(byte[] data, string printerName, string documentName, Action<string> log,
            int? orientationRequested)
        {
            // PWG 页头自带 Width/Height/Resolution，是完整的页面光栅 → 按实际大小输出
            return PrintBitmaps(DecodePages(data), printerName, documentName, BitmapSizing.Physical, log, orientationRequested);
        }

        /// <summary>
        /// 把已解码的页面位图交给打印机（PWG/URF/图片/文本页共用）。
        /// </summary>
        /// <param name="sizing">
        /// Physical：按位图自身物理尺寸 1:1 输出（PWG/URF/文本页），纸比页面大时贴左上角，只缩不放；
        /// FitToPaper：等比缩放到整张纸并居中（图片上传）。
        /// </param>
        /// <param name="orientationRequested">IPP orientation-requested（3/4/5/6），null 表示跟随页面方向</param>
        /// <param name="printToFile">诊断用：非空时通过 PrintToFile 输出（例如 Microsoft Print to PDF）</param>
        internal static int PrintBitmaps(List<Bitmap> pages, string printerName, string documentName,
                                         BitmapSizing sizing = BitmapSizing.FitToPaper, Action<string> log = null,
                                         int? orientationRequested = null, string printToFile = null)
        {

            try
            {
                if (pages.Count == 0)
                {
                    throw new InvalidOperationException("PWG Raster 中没有解析到页面");
                }

                using (var printDocument = new PrintDocument())
                {
                    printDocument.PrinterSettings.PrinterName = printerName;
                    printDocument.DocumentName = string.IsNullOrWhiteSpace(documentName) ? "IPP PWG Job" : documentName;

                    if (!string.IsNullOrWhiteSpace(printToFile))
                    {
                        printDocument.PrinterSettings.PrintToFile = true;
                        printDocument.PrinterSettings.PrintFileName = printToFile;
                    }

                    // 同 PdfRenderer：页边距清零，按整张纸定位，避免默认 1 英寸边距把内容缩小
                    printDocument.OriginAtMargins = false;
                    printDocument.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);

                    if (!printDocument.PrinterSettings.IsValid)
                    {
                        throw new InvalidOperationException($"打印机 [{printerName}] 不可用");
                    }

                    // 逐页决定纸张方向：与 PDF 路径一致，只切换屏幕/纸张方向，不换纸张大小/类型。
                    // 图片上传（FitToPaper 且未指定方向）保持原行为：默认纵向纸、适应居中。
                    var queryIndex = 0;
                    printDocument.QueryPageSettings += (sender, e) =>
                    {
                        var pageIndex = Math.Min(queryIndex++, pages.Count - 1);
                        GetBitmapPageSize(pages[pageIndex], out var naturalWidth, out var naturalHeight, out _);
                        var landscape = PrintOrientation.UseLandscapePaper(naturalWidth, naturalHeight, orientationRequested);
                        if (!orientationRequested.HasValue && sizing == BitmapSizing.FitToPaper)
                        {
                            landscape = false;
                        }

                        e.PageSettings.Margins = new Margins(0, 0, 0, 0);
                        e.PageSettings.Landscape = landscape;
                    };

                    var index = 0;

                    printDocument.PrintPage += (sender, e) =>
                    {
                        using (var bitmap = pages[index])
                        {
                            var paper = e.PageBounds;
                            var printable = PrintSizing.PrintableAreaRect(e.PageSettings);
                            GetBitmapPageSize(bitmap, out var naturalWidth, out var naturalHeight, out var hasPhysicalSize);

                            var rotation = PrintOrientation.ResolveClockwiseRotation(naturalWidth, naturalHeight, orientationRequested);
                            PrintOrientation.RotatedSize(naturalWidth, naturalHeight, rotation, out var drawWidth, out var drawHeight);

                            var pixelWidth = bitmap.Width;
                            var pixelHeight = bitmap.Height;
                            if (rotation == 90 || rotation == 270)
                            {
                                var temp = pixelWidth;
                                pixelWidth = pixelHeight;
                                pixelHeight = temp;
                            }

                            RectangleF target;
                            if (sizing == BitmapSizing.Physical)
                            {
                                if (hasPhysicalSize && PrintSizing.IsSizePlausible(drawWidth, drawHeight, paper))
                                {
                                    target = PrintSizing.PhysicalTopLeft(paper, drawWidth, drawHeight);
                                }
                                else
                                {
                                    // DPI 元数据不可信：退回适应可打印区，按像素宽高比居中
                                    target = PrintSizing.FitCentered(printable, pixelWidth, pixelHeight);
                                }
                            }
                            else
                            {
                                target = PrintSizing.FitCentered(printable, pixelWidth, pixelHeight);
                            }

                            if (log != null)
                            {
                                log(string.Format(
                                    "[打印] 位图按{0}输出：第 {1}/{2} 页，方向 {10}，纸张 {3}x{4}（{11}），原始 {5}x{6}px @ {7:F0}x{12:F0}dpi，旋转 {13}°（顺时针），绘制 {8:F0}x{9:F0}，可打印区偏移 {14:F0},{15:F0}（1/100 英寸）",
                                    sizing == BitmapSizing.Physical ? "实际大小" : "适应纸张",
                                    index + 1, pages.Count,
                                    paper.Width, paper.Height,
                                    bitmap.Width, bitmap.Height, bitmap.HorizontalResolution,
                                    target.Width, target.Height,
                                    PrintOrientation.Describe(orientationRequested),
                                    e.PageSettings.Landscape ? "横向" : "纵向",
                                    bitmap.VerticalResolution,
                                    rotation,
                                    printable.X, printable.Y));
                            }

                            // 用 GDI 位图 blit（而不是 Graphics.DrawImage）：
                            // HP 的 PCLm 驱动会把 GDI+ 的位图整体多偏移一个硬边距
                            e.Graphics.PageUnit = GraphicsUnit.Display;   // 1/100 英寸
                            var drawBitmap = PrintOrientation.RotateBitmap(bitmap, rotation);
                            try
                            {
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

                        index++;
                        e.HasMorePages = index < pages.Count;
                    };

                    printDocument.Print();
                }

                return pages.Count;
            }
            finally
            {
                foreach (var page in pages)
                {
                    try { page.Dispose(); } catch { }
                }
            }
        }

        // ---------------- 放置计算 ----------------

        /// <summary>
        /// 取位图页面的物理尺寸（1/100 英寸）。DPI 元数据可信时按 DPI 换算，
        /// 否则退回像素尺寸（用于方向判断和适应纸张）。
        /// </summary>
        private static void GetBitmapPageSize(Bitmap bitmap, out float pageWidth, out float pageHeight, out bool hasPhysicalSize)
        {
            var dpiX = bitmap.HorizontalResolution;
            var dpiY = bitmap.VerticalResolution;

            if (PrintSizing.IsPlausibleDpi(dpiX) && PrintSizing.IsPlausibleDpi(dpiY))
            {
                pageWidth = bitmap.Width * 100f / dpiX;
                pageHeight = bitmap.Height * 100f / dpiY;
                hasPhysicalSize = true;
                return;
            }

            pageWidth = bitmap.Width;
            pageHeight = bitmap.Height;
            hasPhysicalSize = false;
        }

        // ---------------- 解码 ----------------

        private static List<Bitmap> DecodePages(byte[] data)
        {
            var result = new List<Bitmap>();

            if (data == null || data.Length < SyncLength + PageHeaderSize)
            {
                throw new InvalidOperationException("PWG Raster 数据过短");
            }

            if (!(data[0] == 0x52 && data[1] == 0x61 && data[2] == 0x53 && data[3] == 0x32))
            {
                throw new InvalidOperationException("不是 PWG Raster 数据（缺少 RaS2 同步字）");
            }

            var pos = SyncLength;

            while (pos + PageHeaderSize <= data.Length)
            {
                var header = ReadHeader(data, pos);
                pos += PageHeaderSize;

                if (header.BytesPerLine <= 0 && header.Width > 0)
                {
                    header.BytesPerLine = (header.Width * header.BitsPerPixel + 7) / 8;
                }

                if (header.Width <= 0 || header.Height <= 0 || header.BytesPerLine <= 0)
                {
                    break;
                }

                var raster = new byte[header.BytesPerLine * header.Height];
                var line = new byte[header.BytesPerLine];
                var y = 0;

                while (y < header.Height && pos < data.Length)
                {
                    // 规范 5102.4 4.3：每行以「重复次数-1」的一个字节开始
                    var repeat = data[pos++] + 1;
                    Array.Clear(line, 0, line.Length);

                    var outPos = 0;
                    while (outPos < header.BytesPerLine && pos < data.Length)
                    {
                        var control = data[pos++];

                        if (control < 128)
                        {
                            // 1~128 个重复的颜色值：控制字节为 count-1，随后是颜色字节
                            if (pos >= data.Length)
                            {
                                break;
                            }

                            var value = data[pos++];
                            var count = Math.Min(control + 1, header.BytesPerLine - outPos);
                            for (var k = 0; k < count; k++)
                            {
                                line[outPos++] = value;
                            }
                        }
                        else
                        {
                            // 2~128 个非重复颜色值：控制字节为 257-count，随后是 count 个颜色字节
                            var count = Math.Min(257 - control, header.BytesPerLine - outPos);
                            if (pos + count > data.Length)
                            {
                                count = data.Length - pos;
                            }

                            if (count <= 0)
                            {
                                break;
                            }

                            Array.Copy(data, pos, line, outPos, count);
                            pos += count;
                            outPos += count;
                        }
                    }

                    for (var r = 0; r < repeat && y < header.Height; r++)
                    {
                        Array.Copy(line, 0, raster, y * header.BytesPerLine, header.BytesPerLine);
                        y++;
                    }
                }

                result.Add(BuildBitmap(header, raster));
            }

            return result;
        }

        private static PageHeader ReadHeader(byte[] data, int baseOffset)
        {
            return new PageHeader
            {
                Width = ReadInt32(data, baseOffset + 372),
                Height = ReadInt32(data, baseOffset + 376),
                DpiX = ReadInt32(data, baseOffset + 276),
                DpiY = ReadInt32(data, baseOffset + 280),
                BitsPerPixel = ReadInt32(data, baseOffset + 388),
                BytesPerLine = ReadInt32(data, baseOffset + 392),
                ColorSpace = ReadInt32(data, baseOffset + 400)
            };
        }

        private static int ReadInt32(byte[] data, int offset)
        {
            if (offset + 3 >= data.Length)
            {
                return 0;
            }

            return (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
        }

        /// <summary>供自测使用：解码全部页面</summary>
        internal static List<Bitmap> DecodeAll(byte[] data)
        {
            return DecodePages(data);
        }

        internal static Bitmap BuildBitmap(PageHeader header, byte[] raster)
        {
            var width = header.Width;
            var height = header.Height;

            // 彩色：RGB / RGBA / CMY / CMYK（每像素 >= 3 字节）
            if (header.BitsPerPixel >= 24)
            {
                var colorBitmap = BuildColorBitmap(header, raster, Math.Max(1, header.BitsPerPixel / 8));
                ApplyResolution(colorBitmap, header);
                return colorBitmap;
            }

            var subtractive = IsSubtractive(header.ColorSpace);

            if (header.BitsPerPixel == 1)
            {
                var bitmap = new Bitmap(width, height, PixelFormat.Format1bppIndexed);
                SetMonoPalette(bitmap, invert: subtractive);

                var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format1bppIndexed);
                try
                {
                    var stride = data.Stride;
                    var row = new byte[stride];

                    for (var y = 0; y < height; y++)
                    {
                        Array.Clear(row, 0, stride);
                        var srcOffset = y * header.BytesPerLine;
                        var copy = Math.Min(Math.Min(header.BytesPerLine, stride), raster.Length - srcOffset);

                        if (copy > 0)
                        {
                            Array.Copy(raster, srcOffset, row, 0, copy);
                        }

                        System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * stride), stride);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }

                ApplyResolution(bitmap, header);
                return bitmap;
            }

            // 8 位灰度
            var gray = new Bitmap(width, height, PixelFormat.Format8bppIndexed);
            SetGrayPalette(gray, invert: subtractive);

            var grayData = gray.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format8bppIndexed);
            try
            {
                var stride = grayData.Stride;
                var row = new byte[stride];

                for (var y = 0; y < height; y++)
                {
                    Array.Clear(row, 0, stride);
                    var srcOffset = y * header.BytesPerLine;
                    var copy = Math.Min(Math.Min(header.BytesPerLine, stride), raster.Length - srcOffset);

                    if (copy > 0)
                    {
                        Array.Copy(raster, srcOffset, row, 0, copy);
                    }

                    System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(grayData.Scan0, y * stride), stride);
                }
            }
            finally
            {
                gray.UnlockBits(grayData);
            }

            ApplyResolution(gray, header);
            return gray;
        }

        /// <summary>
        /// 把页头里的分辨率写到 Bitmap 上。
        /// 不设置的话 GDI+ 一律按 96dpi 处理，打印时算出的物理尺寸就是错的
        /// （1:1 输出会因此被放大/缩小）。
        /// </summary>
        private static void ApplyResolution(Bitmap bitmap, PageHeader header)
        {
            var dpiX = PrintSizing.IsPlausibleDpi(header.DpiX) ? header.DpiX : 300;
            var dpiY = PrintSizing.IsPlausibleDpi(header.DpiY) ? header.DpiY : dpiX;

            try
            {
                bitmap.SetResolution(dpiX, dpiY);
            }
            catch
            {
                // 某些像素格式可能拒绝设置分辨率，保持默认即可（打印时会退回适应纸张）
            }
        }

        /// <summary>
        /// 彩色光栅转 24 位位图。
        /// CUPS 色彩空间：1=RGB、2=RGBA、4=CMY、6/7/8/9=CMYK 系列、19=sRGB、20=AdobeRGB。
        /// </summary>
        private static Bitmap BuildColorBitmap(PageHeader header, byte[] raster, int bytesPerPixel)
        {
            var width = header.Width;
            var height = header.Height;
            var bytesPerLine = header.BytesPerLine;
            var isCmyk = header.ColorSpace == 6 || header.ColorSpace == 7
                         || header.ColorSpace == 8 || header.ColorSpace == 9;
            var isCmy = header.ColorSpace == 4 || header.ColorSpace == 5;

            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);

            try
            {
                var stride = data.Stride;
                var row = new byte[stride];

                for (var y = 0; y < height; y++)
                {
                    Array.Clear(row, 0, stride);
                    var srcRow = y * bytesPerLine;

                    for (var x = 0; x < width; x++)
                    {
                        var p = srcRow + x * bytesPerPixel;
                        if (p + bytesPerPixel > raster.Length)
                        {
                            break;
                        }

                        byte r;
                        byte g;
                        byte b;

                        if (isCmyk)
                        {
                            var c = raster[p];
                            var m = raster[p + 1];
                            var yellow = raster[p + 2];
                            var k = raster[p + 3];
                            r = (byte)(255 - Math.Min(255, c + k));
                            g = (byte)(255 - Math.Min(255, m + k));
                            b = (byte)(255 - Math.Min(255, yellow + k));
                        }
                        else if (isCmy)
                        {
                            r = (byte)(255 - raster[p]);
                            g = (byte)(255 - raster[p + 1]);
                            b = (byte)(255 - raster[p + 2]);
                        }
                        else
                        {
                            // RGB / RGBA / sRGB
                            r = raster[p];
                            g = raster[p + 1];
                            b = raster[p + 2];
                        }

                        // GDI+ 的 24bpp 是 BGR 顺序
                        var dst = x * 3;
                        row[dst] = b;
                        row[dst + 1] = g;
                        row[dst + 2] = r;
                    }

                    System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * stride), stride);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return bitmap;
        }

        /// <summary>是否为"减色"色彩空间（0=无墨=白，255=满墨=黑），需要反转调色板</summary>
        private static bool IsSubtractive(int colorSpace)
        {
            // 3=K，4/5=CMY，6..9=CMYK 系列
            return colorSpace == 3 || colorSpace == 4 || colorSpace == 5
                   || (colorSpace >= 6 && colorSpace <= 9);
        }

        private static void SetMonoPalette(Bitmap bitmap, bool invert)
        {
            var palette = bitmap.Palette;
            // K 色彩空间里 0 表示"无墨"=白，255 表示"满墨"=黑，需要反转
            palette.Entries[0] = invert ? Color.White : Color.Black;
            palette.Entries[1] = invert ? Color.Black : Color.White;
            bitmap.Palette = palette;
        }

        private static void SetGrayPalette(Bitmap bitmap, bool invert)
        {
            var palette = bitmap.Palette;
            for (var i = 0; i < 256; i++)
            {
                var v = invert ? 255 - i : i;
                palette.Entries[i] = Color.FromArgb(255, v, v, v);
            }

            bitmap.Palette = palette;
        }
    }
}
