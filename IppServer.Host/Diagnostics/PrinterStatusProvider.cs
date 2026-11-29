using System;
using System.Collections.Generic;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 打印机实时状态快照，用于上报给 IPP 客户端的 printer-state / printer-state-reasons。
    ///
    /// 之前这两个属性是"永远 idle + none"，即使缺纸、卡纸、脱机，客户端也以为一切正常。
    /// 现在通过 Windows spooler 的 PRINTER_INFO_2.Status 位标志映射成 IPP 状态。
    /// </summary>
    internal sealed class PrinterStatusSnapshot
    {
        /// <summary>3 = idle，4 = processing，5 = stopped</summary>
        public int State { get; set; } = 3;

        /// <summary>IPP printer-state-reasons 关键字</summary>
        public List<string> Reasons { get; set; } = new List<string> { "none" };

        public string ReasonsText => string.Join(",", Reasons);

        public static PrinterStatusSnapshot Idle()
        {
            return new PrinterStatusSnapshot();
        }
    }

    internal static class PrinterStatusProvider
    {
        /// <summary>缓存时间：状态查询要访问 spooler，太频繁没必要</summary>
        private const int CacheSeconds = 15;

        private sealed class CacheEntry
        {
            public PrinterStatusSnapshot Value;
            public DateTime UpdatedAt;
        }

        private static readonly Dictionary<string, CacheEntry> Cache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly object CacheLock = new object();

        internal static PrinterStatusSnapshot Get(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return PrinterStatusSnapshot.Idle();
            }

            lock (CacheLock)
            {
                if (Cache.TryGetValue(printerName, out var cached)
                    && (DateTime.Now - cached.UpdatedAt).TotalSeconds < CacheSeconds)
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

        private static PrinterStatusSnapshot Detect(string printerName)
        {
            var snapshot = PrinterStatusSnapshot.Idle();

            try
            {
                var status = Printing.WindowsPrinterDispatcher.QueryPrinterStatus(printerName);
                if (status == 0)
                {
                    // 查询失败或没有特殊标志：按空闲处理
                    return snapshot;
                }

                var reasons = new List<string>();

                if ((status & Printing.WindowsPrinterDispatcher.PrinterStatusOffline) != 0)
                {
                    reasons.Add("offline");
                }

                if ((status & Printing.WindowsPrinterDispatcher.PrinterStatusPaperOut) != 0)
                {
                    reasons.Add("media-empty");
                }

                if ((status & Printing.WindowsPrinterDispatcher.PrinterStatusPaperJam) != 0)
                {
                    reasons.Add("media-jam");
                }

                if ((status & Printing.WindowsPrinterDispatcher.PrinterStatusDoorOpen) != 0)
                {
                    reasons.Add("door-open");
                }

                if ((status & Printing.WindowsPrinterDispatcher.PrinterStatusUserIntervention) != 0)
                {
                    reasons.Add("attn-required");
                }

                if (reasons.Count == 0
                    && (status & Printing.WindowsPrinterDispatcher.PrinterStatusError) != 0)
                {
                    reasons.Add("other");
                }

                if (reasons.Count > 0)
                {
                    snapshot.State = 5;   // stopped
                    snapshot.Reasons = reasons;
                }
            }
            catch
            {
                // 查询异常时保持 idle，不影响正常打印
            }

            return snapshot;
        }
    }
}
