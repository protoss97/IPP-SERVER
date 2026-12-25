using System;
using System.Drawing;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// IPP orientation-requested 与打印方向换算。
    ///
    /// RFC 8011 5.2.10（type2 enum）：
    ///   3 portrait          : 内容按短边成像（纵向，逆时针 0°）
    ///   4 landscape         : 内容按长边成像（相对纵向逆时针 +90°）
    ///   5 reverse-landscape : 相对纵向逆时针 -90°（即顺时针 90°）
    ///   6 reverse-portrait  : 相对纵向 180°
    ///
    /// 该属性描述的是"打印输出页的期望方向"，不是客户端载荷自身的页面方向。
    /// 未携带该属性时跟随页面自身宽高（横向 PDF/位图仍按横向输出），
    /// 避免 Windows 只把页面渲染成横向 PDF 而不带属性时被当成纵向缩小。
    /// </summary>
    internal static class PrintOrientation
    {
        internal const int Portrait = 3;
        internal const int Landscape = 4;
        internal const int ReverseLandscape = 5;
        internal const int ReversePortrait = 6;

        internal static bool IsSupported(int? requested)
        {
            return !requested.HasValue
                   || (requested.Value >= Portrait && requested.Value <= ReversePortrait);
        }

        internal static string Describe(int? requested)
        {
            switch (requested)
            {
                case Portrait: return "纵向(3)";
                case Landscape: return "横向(4)";
                case ReverseLandscape: return "反向横向(5)";
                case ReversePortrait: return "反向纵向(6)";
                default: return "跟随页面方向";
            }
        }

        /// <summary>
        /// 该页纸张方向是否应为横向（对应 PageSettings.Landscape）。
        /// 未指定方向时跟随页面自身方向；只有纸张方向变化，不切换纸张大小/类型。
        /// </summary>
        internal static bool UseLandscapePaper(float pageWidth, float pageHeight, int? requested)
        {
            if (requested == Landscape || requested == ReverseLandscape)
            {
                return true;
            }

            if (requested == Portrait || requested == ReversePortrait)
            {
                return false;
            }

            return pageWidth > pageHeight;
        }

        /// <summary>
        /// 把页面内容画到纸面前，位图需要顺时针旋转的角度（0/90/180/270）。
        /// 页面本身就与目标方向一致时不旋转；仅方向不一致或要求反向时旋转。
        /// </summary>
        internal static int ResolveClockwiseRotation(float pageWidth, float pageHeight, int? requested)
        {
            if (!requested.HasValue || !IsSupported(requested))
            {
                return 0;
            }

            // 以逆时针为正：纵向页面为 0°，自然横向页面为 +90°。
            var naturalCcw = pageWidth > pageHeight ? 90 : 0;
            int desiredCcw;
            switch (requested.Value)
            {
                case Portrait:
                    desiredCcw = 0;
                    break;
                case Landscape:
                    desiredCcw = 90;
                    break;
                case ReverseLandscape:
                    desiredCcw = 270;
                    break;
                case ReversePortrait:
                    desiredCcw = 180;
                    break;
                default:
                    return 0;
            }

            var ccw = ((desiredCcw - naturalCcw) % 360 + 360) % 360;
            return (360 - ccw) % 360;
        }

        /// <summary>旋转后的页面物理/像素尺寸（90/270 度时宽高互换）。</summary>
        internal static void RotatedSize(
            float width,
            float height,
            int clockwiseRotation,
            out float rotatedWidth,
            out float rotatedHeight)
        {
            if (clockwiseRotation == 90 || clockwiseRotation == 270)
            {
                rotatedWidth = height;
                rotatedHeight = width;
            }
            else
            {
                rotatedWidth = width;
                rotatedHeight = height;
            }
        }

        /// <summary>
        /// 按顺时针角度旋转位图。返回原图（0°）或新的副本，调用方需用 ReferenceEquals 判断是否释放。
        /// </summary>
        internal static Bitmap RotateBitmap(Bitmap bitmap, int clockwiseRotation)
        {
            if (bitmap == null)
            {
                return null;
            }

            RotateFlipType flipType;
            switch (clockwiseRotation)
            {
                case 90:
                    flipType = RotateFlipType.Rotate90FlipNone;
                    break;
                case 180:
                    flipType = RotateFlipType.Rotate180FlipNone;
                    break;
                case 270:
                    flipType = RotateFlipType.Rotate270FlipNone;
                    break;
                default:
                    return bitmap;
            }

            var rotated = (Bitmap)bitmap.Clone();
            try
            {
                rotated.RotateFlip(flipType);

                // RotateFlip 后尽量保留原 DPI 元数据（PWG/URF 依赖它们还原物理尺寸）。
                // 个别像素格式不允许 SetResolution，失败时保留原值即可。
                try
                {
                    var dpiX = bitmap.HorizontalResolution;
                    var dpiY = bitmap.VerticalResolution;
                    if (PrintSizing.IsPlausibleDpi(dpiX) && PrintSizing.IsPlausibleDpi(dpiY))
                    {
                        rotated.SetResolution(dpiX, dpiY);
                    }
                }
                catch
                {
                    // ignore
                }

                return rotated;
            }
            catch
            {
                rotated.Dispose();
                throw;
            }
        }
    }
}
