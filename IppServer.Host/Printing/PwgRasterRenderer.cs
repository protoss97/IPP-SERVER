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

        private sealed class PageHeader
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
        public static int PrintPwg(byte[] data, string printerName, string documentName)
        {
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
            var pages = DecodePages(data);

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
                            var scale = Math.Min((float)bounds.Width / bitmap.Width, (float)bounds.Height / bitmap.Height);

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
            finally
            {
                foreach (var page in pages)
                {
                    try { page.Dispose(); } catch { }
                }
            }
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

                if (header.Width <= 0 || header.Height <= 0 || header.BytesPerLine <= 0)
                {
                    break;
                }

                var pageBytes = header.BytesPerLine * header.Height;
                var raster = new byte[pageBytes];

                int consumed;
                if (TryDecodeRle(data, pos, pageBytes, header.BytesPerLine, raster))
                {
                    consumed = LastRleConsumed;
                }
                else
                {
                    // 回退：按原始数据拷贝
                    var copy = Math.Min(pageBytes, data.Length - pos);
                    Array.Copy(data, pos, raster, 0, copy);
                    consumed = copy;
                }

                result.Add(BuildBitmap(header, raster));
                pos += consumed;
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

        [ThreadStatic]
        private static int _lastRleConsumed;

        private static int LastRleConsumed => _lastRleConsumed;

        /// <summary>
        /// CUPS 的 PackBits 变体 RLE：
        ///   n(1..127)   → 后续 n 字节为字面量
        ///   n(129..255) → 下一字节重复 (257-n) 次
        ///   0           → 行尾填充，忽略
        /// </summary>
        private static bool TryDecodeRle(byte[] data, int start, int pageBytes, int bytesPerLine, byte[] output)
        {
            var src = start;
            var dst = 0;
            var linesDone = 0;
            var totalLines = pageBytes / bytesPerLine;

            while (linesDone < totalLines)
            {
                var lineOut = 0;

                while (lineOut < bytesPerLine)
                {
                    if (src >= data.Length)
                    {
                        _lastRleConsumed = src - start;
                        return false;
                    }

                    var count = data[src++];

                    if (count == 0)
                    {
                        continue;
                    }

                    if (count < 128)
                    {
                        var take = Math.Min(count, bytesPerLine - lineOut);
                        if (src + take > data.Length)
                        {
                            _lastRleConsumed = src - start;
                            return false;
                        }

                        Array.Copy(data, src, output, dst, take);
                        src += take;
                        dst += take;
                        lineOut += take;
                    }
                    else
                    {
                        if (src >= data.Length)
                        {
                            _lastRleConsumed = src - start;
                            return false;
                        }

                        var value = data[src++];
                        var take = Math.Min(257 - count, bytesPerLine - lineOut);

                        for (var i = 0; i < take; i++)
                        {
                            output[dst++] = value;
                        }

                        lineOut += take;
                    }
                }

                linesDone++;
            }

            _lastRleConsumed = src - start;
            return true;
        }

        private static Bitmap BuildBitmap(PageHeader header, byte[] raster)
        {
            var width = header.Width;
            var height = header.Height;

            if (header.BitsPerPixel == 1)
            {
                var bitmap = new Bitmap(width, height, PixelFormat.Format1bppIndexed);
                SetMonoPalette(bitmap, invert: header.ColorSpace == 3);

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

                return bitmap;
            }

            // 8 位灰度
            var gray = new Bitmap(width, height, PixelFormat.Format8bppIndexed);
            SetGrayPalette(gray, invert: header.ColorSpace == 3);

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

            return gray;
        }

        private static void SetMonoPalette(Bitmap bitmap, bool invert)
        {
            var palette = bitmap.Palette;
            // PWG 的 K 色彩空间里 0 表示"无墨"=白，255 表示"满墨"=黑，需要反转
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
