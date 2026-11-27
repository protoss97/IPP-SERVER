using System;
using System.Text;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 打印载荷格式识别。
    ///
    /// 目的：9100 / IPP 都是"字节搬运"，服务端原本不知道客户端发来的是什么。
    /// 出问题时（比如打不出纸）只能靠猜。这里根据魔术字节给出明确判断：
    ///   - 是不是打印机原生语言（可直接转发）
    ///   - 是不是需要渲染的页面描述格式（PDF / XPS / PWG Raster / URF / 图片）
    /// 仅用于日志诊断，不改变任何转发行为。
    /// </summary>
    internal static class PayloadInspector
    {
        /// <summary>UEL：ESC%-12345X（PJL 通用退出语言）</summary>
        private static readonly byte[] Uel = { 0x1B, 0x25, 0x2D, 0x31, 0x32, 0x33, 0x34, 0x35, 0x58 };

        internal sealed class Result
        {
            /// <summary>简短类型标识，如 PDF / PCL / PostScript</summary>
            public string Kind { get; set; } = "未知";

            /// <summary>中文说明</summary>
            public string Description { get; set; } = "无法识别的数据";

            /// <summary>true = 需要渲染，打印机通常无法直打</summary>
            public bool NeedsRendering { get; set; }

            /// <summary>true = 无法识别（可能是厂商私有格式），不能断言为原生语言</summary>
            public bool IsUnknown { get; set; }

            /// <summary>是否被 PJL 包裹（HP 驱动常见）</summary>
            public bool WrappedByPjl { get; set; }

            /// <summary>给日志用的一行结论</summary>
            public string ToLogLine()
            {
                var prefix = WrappedByPjl ? "PJL 包裹 → " : string.Empty;
                string hint;
                if (IsUnknown)
                {
                    hint = "【无法识别，可能是厂商私有格式】";
                }
                else if (NeedsRendering)
                {
                    hint = "【需要渲染，打印机通常无法直打】";
                }
                else
                {
                    hint = "【打印机原生语言，可直接转发】";
                }

                return prefix + Kind + "（" + Description + "）" + hint;
            }
        }

        public static Result Inspect(byte[] data)
        {
            var result = new Result();
            if (data == null || data.Length == 0)
            {
                result.Kind = "空";
                result.Description = "空载荷";
                return result;
            }

            // 先跳过 PJL 头，找到真正的数据起点
            var offset = 0;
            if (StartsWith(data, 0, Uel))
            {
                var afterPjl = SkipPjlBlock(data);
                if (afterPjl > 0 && afterPjl < data.Length)
                {
                    result.WrappedByPjl = true;
                    offset = afterPjl;
                }
                else if (afterPjl >= data.Length)
                {
                    // 整份都是 PJL 控制命令，没有页面数据
                    result.Kind = "PJL";
                    result.Description = "仅 PJL 控制命令（无页面数据）";
                    result.WrappedByPjl = true;
                    return result;
                }
            }

            var remaining = data.Length - offset;

            // ---------- 需要渲染的页面描述格式 ----------
            if (StartsWithAscii(data, offset, "%PDF"))
            {
                result.Kind = "PDF";
                result.Description = "PDF 文档原文";
                result.NeedsRendering = true;
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x50, 0x4B, 0x03, 0x04 }))
            {
                result.Kind = "XPS/OPC";
                result.Description = "XPS 文档（ZIP 容器），需 v4 驱动渲染";
                result.NeedsRendering = true;
                return result;
            }

            if (StartsWithAscii(data, offset, "RaS2") || StartsWithAscii(data, offset, "2SaR"))
            {
                result.Kind = "PWG Raster";
                result.Description = "IPP Everywhere 光栅格式";
                result.NeedsRendering = true;
                return result;
            }

            if (StartsWithAscii(data, offset, "UNIRAST"))
            {
                result.Kind = "URF";
                result.Description = "Apple 光栅格式（AirPrint）";
                result.NeedsRendering = true;
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0xFF, 0xD8, 0xFF }))
            {
                result.Kind = "JPEG";
                result.Description = "JPEG 图片";
                result.NeedsRendering = true;
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x89, 0x50, 0x4E, 0x47 }))
            {
                result.Kind = "PNG";
                result.Description = "PNG 图片";
                result.NeedsRendering = true;
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x49, 0x49, 0x2A, 0x00 })
                || StartsWith(data, offset, new byte[] { 0x4D, 0x4D, 0x00, 0x2A }))
            {
                result.Kind = "TIFF";
                result.Description = "TIFF 图片";
                result.NeedsRendering = true;
                return result;
            }

            // ---------- 打印机原生语言 ----------
            if (StartsWithAscii(data, offset, "%!PS"))
            {
                result.Kind = "PostScript";
                result.Description = "%!PS 开头";
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x4A, 0x5A, 0x4A, 0x5A }))
            {
                result.Kind = "HP ZJS";
                result.Description = "主机型光栅流，仅同型号驱动可打";
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x1B, 0x45 }))
            {
                result.Kind = "PCL";
                result.Description = "ESC E 复位开头";
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x1B, 0x40 }))
            {
                result.Kind = "ESC/P";
                result.Description = "ESC @ 复位开头";
                return result;
            }

            if (StartsWith(data, offset, new byte[] { 0x1B, 0x25, 0x2D, 0x31, 0x32, 0x33, 0x34, 0x35, 0x58 }))
            {
                // 跳过 PJL 之后又遇到 UEL，说明 PJL 段后仍有控制块
                result.Kind = "PJL";
                result.Description = "PJL 控制块（无页面数据或需继续解析）";
                return result;
            }

            // ---------- 纯文本 ----------
            if (LooksLikeText(data, offset, remaining))
            {
                result.Kind = "Text";
                result.Description = "纯文本";
                return result;
            }

            // ---------- 兜底 ----------
            result.Kind = "未知二进制";
            result.Description = "前 " + Math.Min(8, remaining) + " 字节：" + ToHex(data, offset, 8);
            result.IsUnknown = true;
            return result;
        }

        /// <summary>
        /// 跳过 PJL 头，返回页面数据的起点；若整份都是 PJL 则返回 data.Length。
        /// PJL 段的形式是：UEL + 若干 "@PJL xxx\r\n" + UEL，之后才是真正的打印数据。
        /// </summary>
        private static int SkipPjlBlock(byte[] data)
        {
            var i = Uel.Length;

            // 逐行跳过 @PJL 命令，直到遇到下一个 UEL
            while (i < data.Length)
            {
                if (StartsWith(data, i, Uel))
                {
                    i += Uel.Length;
                    // 若 UEL 之后紧跟的是新的 PJL 行，说明还有第二段 PJL，继续循环
                    if (i + 4 <= data.Length && StartsWithAscii(data, i, "@PJL"))
                    {
                        continue;
                    }

                    return i;
                }

                // 跳过一行
                var lineEnd = i;
                while (lineEnd < data.Length && data[lineEnd] != (byte)'\n' && data[lineEnd] != (byte)'\r')
                {
                    lineEnd++;
                }

                if (lineEnd >= data.Length)
                {
                    return data.Length;   // 没有遇到下一个 UEL，整份都是 PJL
                }

                i = lineEnd + 1;
            }

            return data.Length;
        }

        private static bool LooksLikeText(byte[] data, int offset, int length)
        {
            var limit = Math.Min(length, 512);
            if (limit <= 0)
            {
                return false;
            }

            var printable = 0;
            for (var i = 0; i < limit; i++)
            {
                var b = data[offset + i];
                if (b == 0x09 || b == 0x0A || b == 0x0D || (b >= 0x20 && b <= 0x7E))
                {
                    printable++;
                }
            }

            return printable >= limit * 0.9;
        }

        private static bool StartsWith(byte[] data, int offset, byte[] pattern)
        {
            if (data == null || pattern == null || offset < 0 || offset + pattern.Length > data.Length)
            {
                return false;
            }

            for (var i = 0; i < pattern.Length; i++)
            {
                if (data[offset + i] != pattern[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool StartsWithAscii(byte[] data, int offset, string text)
        {
            if (text == null || offset + text.Length > data.Length)
            {
                return false;
            }

            for (var i = 0; i < text.Length; i++)
            {
                if (data[offset + i] != (byte)text[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static string ToHex(byte[] data, int offset, int count)
        {
            var sb = new StringBuilder();
            var end = Math.Min(offset + count, data.Length);
            for (var i = offset; i < end; i++)
            {
                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(data[i].ToString("X2"));
            }

            return sb.ToString();
        }
    }
}
