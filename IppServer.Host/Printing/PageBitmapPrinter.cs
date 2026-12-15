using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Runtime.InteropServices;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 把一个整页位图按"页面坐标"画到打印 DC 上。
    ///
    /// 为什么不用 Graphics.DrawImage：
    ///   实测 HP Smart Universal Printing（USB Group 3，PCLm 输出）驱动时，
    ///   GDI+ 的位图 blit 会被整体多偏移一个不可打印边距（A4 上 4.23mm），
    ///   spool 出来的 PCLm 里图像条 x 从 0 开始、内容却整体右移下移，
    ///   现场看到的就是"网络打印比本机打印偏右下几毫米"。
    ///   同样的内容用 GDI 的 StretchDIBits 画（与 Word 等本机程序一致）则精确落在纸面。
    ///
    /// 坐标约定：
    ///   target 是页面坐标（1/100 英寸，原点=纸张左上角），与 PrintPageEventArgs.PageBounds 一致；
    ///   打印 DC 的原点通常落在"可打印区左上角"，所以要减去 PrintableArea 的偏移。
    ///   纸面不可打印边内的部分由驱动裁掉，这与 Adobe"实际大小"的行为一致。
    /// </summary>
    internal static class PageBitmapPrinter
    {
        private const int SRCCOPY = 0x00CC0020;
        private const int DIB_RGB_COLORS = 0;
        private const int HALFTONE = 4;

        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int StretchDIBits(IntPtr hdc, int destX, int destY, int destW, int destH,
            int srcX, int srcY, int srcW, int srcH, byte[] bits, ref BitmapInfoHeader bmi, int usage, int rop);

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        /// <summary>
        /// 按页面坐标绘制整页位图（1:1，不做额外缩放）。
        /// </summary>
        /// <param name="graphics">PrintPageEventArgs.Graphics</param>
        /// <param name="bitmap">整页位图</param>
        /// <param name="target">绘制区域，单位 1/100 英寸，原点为纸张左上角</param>
        /// <param name="printableArea">PageSettings.PrintableArea（同样是 1/100 英寸）</param>
        internal static void DrawPage(Graphics graphics, Bitmap bitmap, RectangleF target, RectangleF printableArea)
        {
            if (graphics == null || bitmap == null || target.Width <= 0 || target.Height <= 0)
            {
                return;
            }

            var dpiX = graphics.DpiX > 0 ? graphics.DpiX : 100f;
            var dpiY = graphics.DpiY > 0 ? graphics.DpiY : 100f;

            // 页面坐标 -> 设备像素；再减掉"可打印区相对纸边"的偏移
            var destX = (int)Math.Round(target.X * dpiX / 100.0) - (int)Math.Round(printableArea.X * dpiX / 100.0);
            var destY = (int)Math.Round(target.Y * dpiY / 100.0) - (int)Math.Round(printableArea.Y * dpiY / 100.0);
            var destW = Math.Max(1, (int)Math.Round(target.Width * dpiX / 100.0));
            var destH = Math.Max(1, (int)Math.Round(target.Height * dpiY / 100.0));

            int srcW;
            int srcH;
            var bits = ToDib24(bitmap, out srcW, out srcH);
            if (bits == null)
            {
                return;
            }

            var bmi = new BitmapInfoHeader
            {
                biSize = Marshal.SizeOf(typeof(BitmapInfoHeader)),
                biWidth = srcW,
                biHeight = -srcH,          // 负数 = 自顶向下
                biPlanes = 1,
                biBitCount = 24,
                biCompression = 0          // BI_RGB
            };

            var hdc = graphics.GetHdc();
            try
            {
                SetStretchBltMode(hdc, HALFTONE);
                StretchDIBits(hdc, destX, destY, destW, destH,
                    0, 0, srcW, srcH, bits, ref bmi, DIB_RGB_COLORS, SRCCOPY);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        /// <summary>转成 24bpp BGR 的自顶向下像素数组（行宽 4 字节对齐，符合 DIB 要求）。</summary>
        private static byte[] ToDib24(Bitmap bitmap, out int width, out int height)
        {
            width = bitmap.Width;
            height = bitmap.Height;

            if (width <= 0 || height <= 0)
            {
                return null;
            }

            // 已经是 24bpp 时直接读，省一次拷贝
            if (bitmap.PixelFormat == PixelFormat.Format24bppRgb)
            {
                return CopyPixels(bitmap, out width, out height);
            }

            using (var converted = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(converted))
                {
                    g.Clear(Color.White);
                    g.DrawImage(bitmap, new Rectangle(0, 0, width, height));
                }

                return CopyPixels(converted, out width, out height);
            }
        }

        private static byte[] CopyPixels(Bitmap bitmap, out int width, out int height)
        {
            width = bitmap.Width;
            height = bitmap.Height;

            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var stride = data.Stride;
                var bits = new byte[stride * height];

                // 负数 stride 表示自底向上，需要逐行翻转
                if (stride > 0)
                {
                    for (var y = 0; y < height; y++)
                    {
                        Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * stride), bits, y * stride, stride);
                    }
                }
                else
                {
                    var absStride = -stride;
                    var source = data.Scan0.ToInt64() + (long)(height - 1) * stride;
                    for (var y = 0; y < height; y++)
                    {
                        Marshal.Copy(new IntPtr(source), bits, y * absStride, absStride);
                        source += stride;
                    }
                }

                return bits;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
    }
}
