using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Text;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// PWG Raster 解码与打印。
    ///
    /// CUPS 的 "IPP Everywhere" 驱动默认把文档渲染成 PWG Raster 再发给打印机，
    /// 所以要让麒麟/Ubuntu 的无驱动打印真正可用，必须能解析这个格式。
    ///
    /// 文件结构（PWG 5102.4）：
    ///   "RaS2"                     4 字节同步字
    ///   每页：一行行 ASCII 头（PwgRaster / Version / Width / Height / Resolution / ...）
    ///         以只含一个换页符(\f) 的行结束
    ///         随后是光栅数据（每行 BytesPerLine = ceil(Width*BitsPerPixel/8) 字节，
    ///         共 Height 行；Compression=1 时为 CUPS 的 PackBits 变体 RLE）
    /// </summary>
    internal static class PwgRasterRenderer
    {
        private sealed class PageHeader
        {
            public int Width;
            public int Height;
            public int DpiX = 300;
            public int DpiY = 300;
            public int BitsPerPixel = 8;
            public string ColorSpace = "srgb";
            public string ColorOrder = "chunky";
            public int Compression = 0;
        }

        /// <summary>把 PWG Raster 的每页渲染成 PNG（诊断用，不打印）</summary>
        public static int RenderToPngFiles(byte[] data, string outputDirectory)
        {
            Directory.CreateDirectory(outputDirectory);
            var pages = DecodePages(data);
            for (var i = 0; i < pages.Count; i++)
            {
                using (var bitmap = pages[i])
                {
                    bitmap.Save(Path.Combine(outputDirectory, $"pwg-page-{i + 1:D3}.png"), ImageFormat.Png);
                }
            }

            return pages.Count;
        }

        /// <summary>把 PWG Raster 打印到指定打印机</summary>
        public static int PrintPwg(byte[] data, string printerName, string documentName)
        {
            // 与 PDF 渲染一致：GDI+ 打印必须在 STA 线程，否则驱动会静默失败
            if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
            {
                return PrintPwgCore(data, printerName, documentName);
            }

            var result = 0;
            Exception failure = null;
            var thread = new System.Threading.Thread(() =>
            {
                try { result = PrintPwgCore(data, printerName, documentName); }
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

        private static int PrintPwgCore(byte[] data, string printerName, string documentName)
        {
            if (data == null || data.Length < 4)
            {
                throw new ArgumentException("PWG Raster 数据为空或过短", nameof(data));
            }

            using (var pages = new PageList(DecodePages(data)))
            {
                if (pages.Count == 0)
                {
                    throw new InvalidOperationException("PWG Raster 中没有解析到页面");
                }

                using (var printDocument = new PrintDocument())
                {
                    printDocument.PrinterSettings.PrinterName = printerName;
                    printDocument.DocumentName = string.IsNullOrWhiteSpace(documentName) ? "IPP PWG Job" : documentName;

                    if (!printDocument.PrinterSettings.IsValid)
                    {
                        throw new InvalidOperationException($"打印机 [{printerName}] 不可用");
                    }

                    var index = 0;

                    printDocument.PrintPage += (sender, e) =>
                    {
                        using (var bitmap = pages[index])
                        {
                            var bounds = e.MarginBounds;
                            var scale = Math.Min(
                                (float)bounds.Width / bitmap.Width,
                                (float)bounds.Height / bitmap.Height);

                            var width = Math.Max(1, (int)(bitmap.Width * scale));
                            var height = Math.Max(1, (int)(bitmap.Height * scale));

                            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            e.Graphics.DrawImage(bitmap, bounds.X, bounds.Y, width, height);
                        }

                        index++;
                        e.HasMorePages = index < pages.Count;
                    };

                    printDocument.Print();
                }

                return pages.Count;
            }
        }

        // ---------------- 解码 ----------------

        private static List<Bitmap> DecodePages(byte[] data)
        {
            var result = new List<Bitmap>();
            var pos = 0;

            if (data.Length >= 4
                && ((data[0] == 0x52 && data[1] == 0x61 && data[2] == 0x53 && data[3] == 0x32)     // "RaS2"
                    || (data[0] == 0x32 && data[1] == 0x53 && data[2] == 0x61 && data[3] == 0x52)))  // "2SaR"
            {
                pos = 4;
            }
            else
            {
                throw new InvalidOperationException("不是 PWG Raster 数据（缺少 RaS2 同步字）");
            }

            while (pos < data.Length)
            {
                var header = ParseHeader(data, ref pos);
                if (header == null)
                {
                    break;
                }

                var bytesPerLine = (header.Width * header.BitsPerPixel + 7) / 8;
                var bytesPerPlane = bytesPerLine * header.Height;

                if (header.Compression == 0)
                {
                    if (pos + bytesPerPlane > data.Length)
                    {
                        break;
                    }

                    result.Add(BuildBitmap(header, data, pos, bytesPerLine, compressed: false));
                    pos += bytesPerPlane;
                }
                else
                {
                    // RLE：逐行解码
                    var rasters = new byte[bytesPerPlane];
                    var outPos = 0;
                    while (outPos < bytesPerPlane && pos < data.Length)
                    {
                        var count = (sbyte)data[pos++];

                        if (count == 0)
                        {
                            continue;   // 行尾填充
                        }

                        if (count > 0)
                        {
                            var n = Math.Min(count, bytesPerPlane - outPos);
                            if (pos + n > data.Length)
                            {
                                n = data.Length - pos;
                            }

                            Array.Copy(data, pos, rasters, outPos, n);
                            pos += n;
                            outPos += n;
                        }
                        else
                        {
                            var n = -count;
                            if (pos >= data.Length)
                            {
                                break;
                            }

                            var value = data[pos++];
                            var take = Math.Min(n, bytesPerPlane - outPos);
                            for (var k = 0; k < take; k++)
                            {
                                rasters[outPos++] = value;
                            }
                        }
                    }

                    result.Add(BuildBitmap(header, rasters, 0, bytesPerLine, compressed: false));
                }
            }

            return result;
        }

        private static PageHeader ParseHeader(byte[] data, ref int pos)
        {
            if (pos >= data.Length)
            {
                return null;
            }

            var header = new PageHeader();
            var sawAny = false;

            while (pos < data.Length)
            {
                var line = ReadLine(data, ref pos);
                if (line == null)
                {
                    break;
                }

                // 换页符行表示头结束
                if (line.Length == 0 || line == "\f" || line == "\u000c")
                {
                    break;
                }

                sawAny = true;
                var colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                var key = line.Substring(0, colon).Trim();
                var value = line.Substring(colon + 1).Trim();

                switch (key)
                {
                    case "Width":
                        int.TryParse(value, out header.Width);
                        break;
                    case "Height":
                        int.TryParse(value, out header.Height);
                        break;
                    case "BitsPerPixel":
                        int.TryParse(value, out header.BitsPerPixel);
                        break;
                    case "Compression":
                        int.TryParse(value, out header.Compression);
                        break;
                    case "ColorSpace":
                        header.ColorSpace = value;
                        break;
                    case "ColorOrder":
                        header.ColorOrder = value;
                        break;
                    case "Resolution":
                        var parts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2)
                        {
                            int.TryParse(parts[0], out header.DpiX);
                            int.TryParse(parts[1], out header.DpiY);
                        }
                        break;
                }
            }

            if (!sawAny || header.Width <= 0 || header.Height <= 0)
            {
                return null;
            }

            if (header.BitsPerPixel <= 0)
            {
                header.BitsPerPixel = 8;
            }

            return header;
        }

        private static string ReadLine(byte[] data, ref int pos)
        {
            if (pos >= data.Length)
            {
                return null;
            }

            var start = pos;
            while (pos < data.Length && data[pos] != (byte)'\n')
            {
                pos++;
            }

            var length = pos - start;
            if (pos < data.Length)
            {
                pos++;   // 跳过 \n
            }

            if (length > 0 && data[start + length - 1] == (byte)'\r')
            {
                length--;
            }

            return Encoding.UTF8.GetString(data, start, length);
        }

        private static Bitmap BuildBitmap(PageHeader header, byte[] source, int offset, int bytesPerLine, bool compressed)
        {
            var width = header.Width;
            var height = header.Height;

            if (header.BitsPerPixel == 1)
            {
                var bitmap = new Bitmap(width, height, PixelFormat.Format1bppIndexed);
                ApplyGrayPalette(bitmap, 2);

                var bitmapData = bitmap.LockBits(
                    new Rectangle(0, 0, width, height),
                    ImageLockMode.WriteOnly,
                    PixelFormat.Format1bppIndexed);

                try
                {
                    var stride = bitmapData.Stride;
                    var rowBuffer = new byte[stride];

                    for (var y = 0; y < height; y++)
                    {
                        Array.Clear(rowBuffer, 0, stride);
                        var srcOffset = offset + y * bytesPerLine;
                        var copy = Math.Min(Math.Min(bytesPerLine, stride), source.Length - srcOffset);

                        if (copy > 0)
                        {
                            Array.Copy(source, srcOffset, rowBuffer, 0, copy);
                        }

                        System.Runtime.InteropServices.Marshal.Copy(
                            rowBuffer, 0, IntPtr.Add(bitmapData.Scan0, y * stride), stride);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(bitmapData);
                }

                return bitmap;
            }

            if (header.BitsPerPixel == 8)
            {
                var bitmap = new Bitmap(width, height, PixelFormat.Format8bppIndexed);
                ApplyGrayPalette(bitmap, 256);

                var bitmapData = bitmap.LockBits(
                    new Rectangle(0, 0, width, height),
                    ImageLockMode.WriteOnly,
                    PixelFormat.Format8bppIndexed);

                try
                {
                    var stride = bitmapData.Stride;
                    var rowBuffer = new byte[stride];

                    for (var y = 0; y < height; y++)
                    {
                        Array.Clear(rowBuffer, 0, stride);
                        var srcOffset = offset + y * bytesPerLine;
                        var copy = Math.Min(Math.Min(bytesPerLine, stride), source.Length - srcOffset);

                        if (copy > 0)
                        {
                            Array.Copy(source, srcOffset, rowBuffer, 0, copy);
                        }

                        System.Runtime.InteropServices.Marshal.Copy(
                            rowBuffer, 0, IntPtr.Add(bitmapData.Scan0, y * stride), stride);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(bitmapData);
                }

                return bitmap;
            }

            // 24/32 位彩色：转成 24bpp
            var colorBitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            var bytesPerPixel = header.BitsPerPixel / 8;

            var colorData = colorBitmap.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format24bppRgb);

            try
            {
                var stride = colorData.Stride;
                var row = new byte[stride];

                for (var y = 0; y < height; y++)
                {
                    Array.Clear(row, 0, stride);
                    var srcOffset = offset + y * bytesPerLine;

                    for (var x = 0; x < width; x++)
                    {
                        var src = srcOffset + x * bytesPerPixel;
                        var dst = x * 3;

                        if (src + 2 >= source.Length || dst + 2 >= stride)
                        {
                            break;
                        }

                        // PWG 的 chunky 顺序是 RGB
                        row[dst + 2] = source[src];       // B
                        row[dst + 1] = source[src + 1];   // G
                        row[dst] = source[src + 2];       // R
                    }

                    System.Runtime.InteropServices.Marshal.Copy(
                        row, 0, IntPtr.Add(colorData.Scan0, y * stride), stride);
                }
            }
            finally
            {
                colorBitmap.UnlockBits(colorData);
            }

            return colorBitmap;
        }

        private static void ApplyGrayPalette(Bitmap bitmap, int entries)
        {
            var palette = bitmap.Palette;

            if (entries == 2)
            {
                palette.Entries[0] = Color.Black;
                palette.Entries[1] = Color.White;
            }
            else
            {
                for (var i = 0; i < 256; i++)
                {
                    palette.Entries[i] = Color.FromArgb(255, i, i, i);
                }
            }

            bitmap.Palette = palette;
        }

        /// <summary>页面位图容器：统一释放</summary>
        private sealed class PageList : IDisposable
        {
            private readonly List<Bitmap> _pages;

            public PageList(List<Bitmap> pages)
            {
                _pages = pages;
            }

            public int Count => _pages.Count;

            public Bitmap this[int index] => _pages[index];

            public void Dispose()
            {
                foreach (var page in _pages)
                {
                    try { page.Dispose(); } catch { }
                }

                _pages.Clear();
            }
        }
    }
}
