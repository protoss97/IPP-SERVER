using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 打印机的真实能力（直接问 Windows 驱动）。
    ///
    /// 注意：.NET 的 PrinterSettings.SupportsColor / PrinterResolutions 对 GDI 驱动不可靠
    /// （实测 HP1018 被报成"支持彩色"、分辨率 88x88），因此这里改用 Win32 的
    /// DeviceCapabilities()，它查询的是驱动 DEVMODE 的真实能力位。
    /// </summary>
    internal sealed class PrinterCapabilities
    {
        public bool SupportsColor { get; set; }

        public bool CanDuplex { get; set; }

        public int MaxCopies { get; set; } = 999;

        /// <summary>PWG 介质关键字，如 iso_a4_210x297mm</summary>
        public List<string> MediaKeywords { get; set; } = new List<string>();

        /// <summary>支持的打印分辨率</summary>
        public List<KeyValuePair<int, int>> Resolutions { get; set; } = new List<KeyValuePair<int, int>>();

        public static PrinterCapabilities CreateDefault()
        {
            return new PrinterCapabilities
            {
                SupportsColor = false,
                CanDuplex = false,
                MaxCopies = 999,
                MediaKeywords = new List<string> { "iso_a4_210x297mm" },
                Resolutions = new List<KeyValuePair<int, int>>
                {
                    new KeyValuePair<int, int>(300, 300)
                }
            };
        }
    }

    internal static class PrinterCapabilityProvider
    {
        private const int CacheMinutes = 5;

        private sealed class CacheEntry
        {
            public PrinterCapabilities Value;
            public DateTime UpdatedAt;
        }

        private static readonly Dictionary<string, CacheEntry> Cache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly object CacheLock = new object();

        internal static PrinterCapabilities Get(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return PrinterCapabilities.CreateDefault();
            }

            lock (CacheLock)
            {
                if (Cache.TryGetValue(printerName, out var cached)
                    && (DateTime.Now - cached.UpdatedAt).TotalMinutes < CacheMinutes)
                {
                    return cached.Value;
                }
            }

            var value = Detect(printerName);

            lock (CacheLock)
            {
                Cache[printerName] = new CacheEntry { Value = value, UpdatedAt = DateTime.Now };
            }

            return value;
        }

        internal static void Invalidate()
        {
            lock (CacheLock)
            {
                Cache.Clear();
            }
        }

        private static PrinterCapabilities Detect(string printerName)
        {
            var result = PrinterCapabilities.CreateDefault();

            try
            {
                var port = GetPrinterPort(printerName);

                // 彩色：DC_COLORDEVICE 返回 1 表示支持彩色
                var color = DeviceCapabilities(printerName, port, DC_COLORDEVICE, IntPtr.Zero, IntPtr.Zero);
                result.SupportsColor = color == 1;

                // 双面：驱动可能报支持（DM_DUPLEX），但本服务的打印路径固定单面输出
                // （PDF/PWG/URF 渲染都走 PrintDocument 默认设置），声明双面属于虚假能力，
                // 客户端会以为能双面而实际只出单面。等实现了按作业设置 DEVMODE 再开启。
                result.CanDuplex = false;

                // 纸张：本服务不按作业切换纸盒/纸张，实际总是用打印机的默认纸。
                // 因此只声明默认纸张（比声明"驱动支持的所有尺寸"更诚实）。
                var defaultPaper = GetDefaultPaperKeyword(printerName);
                if (defaultPaper != null)
                {
                    result.MediaKeywords = new List<string> { defaultPaper };
                }

                // 分辨率：DC_ENUMRESOLUTIONS → LONG 对（x, y）
                var resCount = DeviceCapabilities(printerName, port, DC_ENUMRESOLUTIONS, IntPtr.Zero, IntPtr.Zero);
                var resolutions = new List<KeyValuePair<int, int>>();
                if (resCount > 0)
                {
                    var buffer = Marshal.AllocHGlobal(resCount * 8);
                    try
                    {
                        var written = DeviceCapabilities(printerName, port, DC_ENUMRESOLUTIONS, buffer, IntPtr.Zero);
                        if (written > 0)
                        {
                            for (var i = 0; i < written; i++)
                            {
                                var x = Marshal.ReadInt32(buffer, i * 8);
                                var y = Marshal.ReadInt32(buffer, i * 8 + 4);
                                // 过滤垃圾值（GDI 驱动会返回 88dpi 之类）
                                if (IsPlausibleDpi(x) && IsPlausibleDpi(y))
                                {
                                    resolutions.Add(new KeyValuePair<int, int>(x, y));
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }

                if (resolutions.Count > 0)
                {
                    result.Resolutions = resolutions;
                }
            }
            catch
            {
                return PrinterCapabilities.CreateDefault();
            }

            return result;
        }

        /// <summary>已知的常见打印分辨率（GDI 驱动会返回 88dpi 这类无效值，用白名单过滤）</summary>
        private static readonly int[] KnownDpi = { 72, 96, 150, 200, 300, 600, 1200, 2400, 4800 };

        private static bool IsPlausibleDpi(int dpi)
        {
            foreach (var known in KnownDpi)
            {
                if (known == dpi)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>把打印机默认纸张映射为 PWG 介质关键字</summary>
        private static string GetDefaultPaperKeyword(string printerName)
        {
            try
            {
                var settings = new System.Drawing.Printing.PrinterSettings { PrinterName = printerName };
                if (settings.IsValid)
                {
                    var size = settings.DefaultPageSettings.PaperSize;
                    if (size != null)
                    {
                        var id = (short)size.RawKind;
                        var byId = MapPaperIdToPwg(id);
                        if (byId != null)
                        {
                            return byId;
                        }
                    }
                }
            }
            catch
            {
                // 忽略
            }

            return "iso_a4_210x297mm";
        }
        /// <summary>从注册表读取打印机端口（DeviceCapabilities 需要）</summary>
        private static string GetPrinterPort(string printerName)
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\Print\Printers\" + printerName))
                {
                    return key?.GetValue("Port") as string ?? string.Empty;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>DMPAPER_* 常量 → PWG 介质关键字</summary>
        private static string MapPaperIdToPwg(short id)
        {
            switch (id)
            {
                case 1: return "na_letter_8.5x11in";
                case 5: return "na_legal_8.5x14in";
                case 7: return "na_executive_7.25x10.5in";
                case 8: return "iso_a3_297x420mm";
                case 9: return "iso_a4_210x297mm";
                case 11: return "iso_a5_148x210mm";
                case 13: return "iso_b5_176x250mm";
                case 43: return "iso_b4_250x353mm";
                case 70: return "iso_a6_105x148mm";
                case 20: return "na_number-10_4.125x9.5in";
                case 27: return "iso_dl_110x220mm";
                case 28: return "iso_c5_162x229mm";
                default: return null;
            }
        }

        // ---------------- Win32 ----------------

        private const short DC_PAPERS = 2;
        private const short DC_DUPLEX = 7;
        private const short DC_ENUMRESOLUTIONS = 13;
        private const short DC_COLORDEVICE = 32;

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int DeviceCapabilities(
            string pDevice,
            string pPort,
            short fwCapability,
            IntPtr pOutput,
            IntPtr pDevMode);
    }
}
