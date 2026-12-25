using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Printing;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// Apple Raster（URF，UNIRAST）解码与打印。
    ///
    /// macOS / iOS 的 AirPrint 无驱动打印使用这个格式。要在 macOS 图形界面里
    /// 看到 "AirPrint" 选项，mDNS TXT 必须带 URF 键、且 document-format-supported
    /// 包含 image/urf —— 否则 macOS 只提供通用 PostScript/PCL 驱动。
    ///
    /// 文件结构（依据 CUPS raster-stream.c 的读写实现）：
    ///   [0..7]   "UNIRAST\0" 魔数
    ///   [8..11]  页数（大端）
    ///   每页：
    ///     32 字节页头（大端）
    ///       +0x00 1B  每像素位数（1/8/24/32）
    ///       +0x01 1B  色彩空间（0=SW 1=sRGB 2=CIELab 3=AdobeRGB 4=W 5=RGB 6=CMYK）
    ///       +0x02 1B  双面
    ///       +0x03 1B  打印质量
    ///       +0x04 1B  介质类型索引
    ///       +0x05 1B  介质位置
    ///       +0x0C 4B  宽度
    ///       +0x10 4B  高度
    ///       +0x14 4B  分辨率 DPI
    ///     然后是光栅数据：每行以「重复次数-1」一个字节开始，
    ///     行内像素用与 PWG Raster 相同的 PackBits 变体压缩。
    /// </summary>
    internal static class UrfRasterRenderer
    {
        private static readonly byte[] Magic = { 0x55, 0x4E, 0x49, 0x52, 0x41, 0x53, 0x54, 0x00 };
        private const int PageHeaderSize = 32;

        internal static bool IsUrf(byte[] data)
        {
            if (data == null || data.Length < 12)
            {
                return false;
            }

            for (var i = 0; i < Magic.Length; i++)
            {
                if (data[i] != Magic[i])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>打印 URF（强制在 STA 线程执行，原因同 PDF/PWG）</summary>
        internal static int PrintUrf(byte[] data, string printerName, string documentName, Action<string> log = null,
            int? orientationRequested = null)
        {
            if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
            {
                return PwgRasterRenderer.PrintBitmaps(DecodePages(data), printerName, documentName, BitmapSizing.Physical, log, orientationRequested);
            }

            var result = 0;
            Exception failure = null;
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    result = PwgRasterRenderer.PrintBitmaps(DecodePages(data), printerName, documentName, BitmapSizing.Physical, log, orientationRequested);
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
                throw new InvalidOperationException("URF 打印失败：" + failure.Message, failure);
            }

            return result;
        }

        /// <summary>解码所有页面（诊断/自测用）</summary>
        internal static List<Bitmap> DecodeAll(byte[] data)
        {
            return DecodePages(data);
        }

        private static List<Bitmap> DecodePages(byte[] data)
        {
            if (!IsUrf(data))
            {
                throw new InvalidOperationException("不是 URF（Apple Raster）数据");
            }

            var pages = new List<Bitmap>();
            var pageCount = ReadInt32(data, 8);
            var pos = 12;

            while (pos + PageHeaderSize <= data.Length)
            {
                if (pageCount > 0 && pages.Count >= pageCount)
                {
                    break;
                }

                var bitsPerPixel = data[pos];
                var urfColorSpace = data[pos + 1];
                var width = ReadInt32(data, pos + 0x0C);
                var height = ReadInt32(data, pos + 0x10);
                var dpi = ReadInt32(data, pos + 0x14);
                pos += PageHeaderSize;

                if (width <= 0 || height <= 0 || bitsPerPixel == 0)
                {
                    break;
                }

                var bytesPerLine = (width * bitsPerPixel + 7) / 8;
                var raster = new byte[bytesPerLine * height];
                var line = new byte[bytesPerLine];
                var y = 0;

                while (y < height && pos < data.Length)
                {
                    var repeat = data[pos++] + 1;
                    Array.Clear(line, 0, line.Length);

                    var outPos = 0;
                    while (outPos < bytesPerLine && pos < data.Length)
                    {
                        var control = data[pos++];

                        if (control < 128)
                        {
                            if (pos >= data.Length)
                            {
                                break;
                            }

                            var value = data[pos++];
                            var count = Math.Min(control + 1, bytesPerLine - outPos);
                            for (var k = 0; k < count; k++)
                            {
                                line[outPos++] = value;
                            }
                        }
                        else
                        {
                            var count = Math.Min(257 - control, bytesPerLine - outPos);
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

                    for (var r = 0; r < repeat && y < height; r++)
                    {
                        Array.Copy(line, 0, raster, y * bytesPerLine, bytesPerLine);
                        y++;
                    }
                }

                var header = new PwgRasterRenderer.PageHeader
                {
                    Width = width,
                    Height = height,
                    BitsPerPixel = bitsPerPixel,
                    BytesPerLine = bytesPerLine,
                    ColorSpace = MapColorSpace(urfColorSpace),
                    DpiX = dpi > 0 ? dpi : 300,
                    DpiY = dpi > 0 ? dpi : 300
                };

                pages.Add(PwgRasterRenderer.BuildBitmap(header, raster));
            }

            return pages;
        }

        /// <summary>URF 色彩空间 → CUPS 色彩空间（复用 PWG 的位图构造）</summary>
        private static int MapColorSpace(byte urfColorSpace)
        {
            switch (urfColorSpace)
            {
                case 0:  // SW（灰白）
                    return 3;   // K
                case 4:  // W
                    return 0;   // W
                case 6:  // CMYK
                    return 6;   // CMYK
                default: // 1=sRGB 2=CIELab 3=AdobeRGB 5=RGB
                    return 1;   // RGB
            }
        }

        private static int ReadInt32(byte[] data, int offset)
        {
            if (offset + 3 >= data.Length)
            {
                return 0;
            }

            return (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
        }
    }
}
