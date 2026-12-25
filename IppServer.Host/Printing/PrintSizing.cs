using System;
using System.Drawing;
using System.Drawing.Printing;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 打印时的页面放置策略。
    ///
    /// 之前所有格式都按 e.MarginBounds 等比缩放，而 PrintDocument 默认页边距是
    /// 上下左右各 1 英寸（Margins=100），于是 A4 纸上的 A4 内容只剩
    /// min(627/827, 969/1169) ≈ 75.8%，现场反馈"打出来小了一圈"。
    ///
    /// 现在改为：页边距清零，坐标以整张纸（e.PageBounds）为基准，
    /// 由这里的策略决定 1:1 还是缩放。
    /// </summary>
    internal enum BitmapSizing
    {
        /// <summary>
        /// 按内容的真实物理尺寸 1:1 输出（PDF/PWG/URF/文本页）。
        /// 纸比页面大 → 贴左上角；页面比纸大 → 缩小到纸面；绝不放大。
        /// 硬边距内的内容交给驱动裁边（与 Adobe"实际大小"一致）。
        /// </summary>
        Physical,

        /// <summary>
        /// 等比缩放到整张纸并居中（图片上传沿用这个语义，和照片打印程序一致）。
        /// </summary>
        FitToPaper
    }

    /// <summary>
    /// 尺寸换算与放置计算。所有长度单位都是 1/100 英寸（即 GraphicsUnit.Display），
    /// 与 PrintPage 里的 e.PageBounds / e.Graphics 一致。
    /// </summary>
    internal static class PrintSizing
    {
        /// <summary>DPI 元数据可信区间（低于 72 或高于 2400 基本是垃圾值）</summary>
        private const int MinPlausibleDpi = 72;
        private const int MaxPlausibleDpi = 2400;

        /// <summary>算出的页面尺寸与纸张尺寸的合理倍数区间，超出说明 DPI 元数据不可信</summary>
        private const float MinSizeRatio = 0.2f;
        private const float MaxSizeRatio = 5f;

        internal static bool IsPlausibleDpi(float dpi)
        {
            return dpi >= MinPlausibleDpi && dpi <= MaxPlausibleDpi;
        }

        /// <summary>
        /// 算出的页面尺寸是否值得按 1:1 输出。
        /// 客户端给的 DPI 不可信时（例如 0、1、96 但像素巨大），物理尺寸会离谱，
        /// 此时必须退回"适应纸张"，否则一条坏数据就能把输出缩成一条缝。
        /// </summary>
        internal static bool IsSizePlausible(float pageWidth, float pageHeight, Rectangle paper)
        {
            if (pageWidth <= 0 || pageHeight <= 0 || paper.Width <= 0 || paper.Height <= 0)
            {
                return false;
            }

            return pageWidth >= paper.Width * MinSizeRatio && pageWidth <= paper.Width * MaxSizeRatio
                   && pageHeight >= paper.Height * MinSizeRatio && pageHeight <= paper.Height * MaxSizeRatio;
        }

        /// <summary>
        /// 1:1 输出：贴纸张左上角，只有页面比纸大时才等比缩小，绝不放大。
        /// </summary>
        internal static RectangleF PhysicalTopLeft(Rectangle paper, float pageWidth, float pageHeight)
        {
            if (pageWidth <= 0 || pageHeight <= 0)
            {
                return new RectangleF(paper.Left, paper.Top, paper.Width, paper.Height);
            }

            var scale = Math.Min(1f, Math.Min(paper.Width / pageWidth, paper.Height / pageHeight));

            return new RectangleF(
                paper.Left,
                paper.Top,
                Math.Max(1f, pageWidth * scale),
                Math.Max(1f, pageHeight * scale));
        }

        /// <summary>
        /// 等比缩放到整张纸并居中（长宽比不同时两侧留白）。
        /// </summary>
        internal static RectangleF FitCentered(Rectangle paper, float sourceWidth, float sourceHeight)
        {
            return FitCentered(new RectangleF(paper.Left, paper.Top, paper.Width, paper.Height), sourceWidth, sourceHeight);
        }

        /// <summary>
        /// 等比缩放到指定区域并居中（长宽比不同时两侧留白）。
        /// </summary>
        internal static RectangleF FitCentered(RectangleF paper, float sourceWidth, float sourceHeight)
        {
            if (sourceWidth <= 0 || sourceHeight <= 0)
            {
                return new RectangleF(paper.Left, paper.Top, paper.Width, paper.Height);
            }

            var scale = Math.Min(paper.Width / sourceWidth, paper.Height / sourceHeight);
            var width = Math.Max(1f, sourceWidth * scale);
            var height = Math.Max(1f, sourceHeight * scale);

            return new RectangleF(
                paper.Left + (paper.Width - width) / 2f,
                paper.Top + (paper.Height - height) / 2f,
                width,
                height);
        }

        /// <summary>
        /// 整张纸上真正能落墨的区域（页面坐标系，1/100 英寸）。
        /// 激光机通常是纸面内缩 4mm 左右。
        ///
        /// 注意：.NET Framework 的 PageSettings.PrintableArea 在 Landscape=true 时仍返回纵向尺寸
        /// （例如 EPSON A4 纵向 793.3x1136，横向纸张 Bounds 已变成 1169x827，但 PrintableArea 不变）。
        /// 横向时驱动实际可打印区为纵向区域旋转 90° 后的结果：X/Y 互换、宽高互换
        /// （已用 GetDeviceCaps 的 PHYSICALOFFSETX/Y、HORZRES/VERTRES 核对）。
        /// </summary>
        internal static RectangleF PrintableAreaRect(PageSettings settings)
        {
            var area = settings.PrintableArea;
            if (settings.Landscape)
            {
                return new RectangleF((float)area.Y, (float)area.X, (float)area.Height, (float)area.Width);
            }

            return new RectangleF((float)area.X, (float)area.Y, (float)area.Width, (float)area.Height);
        }
    }
}
