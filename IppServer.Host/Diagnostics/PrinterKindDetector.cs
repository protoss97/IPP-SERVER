using System;
using System.Collections.Concurrent;
using System.Management;
using System.Runtime.InteropServices;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 精确判断打印机类型（主机型/GDI 与 标准打印语言）。
    ///
    /// 主机型（GDI/host-based）打印机的数据是驱动私有的光栅流，客户端 RAW 端口监视器
    /// 在作业收尾时会异常关闭连接，导致客户端永远判定作业失败并反复重试。
    ///
    /// 判断依据（多信号，越靠前越可靠）：
    ///   1. 打印处理器（PrintProcessor）不是 winprint —— 厂商私有的打印处理器（如 HP1020PrintProc）几乎等于主机型
    ///   2. 支持的数据类型里没有 RAW
    ///   3. 型号/驱动名命中已知的主机型列表 —— 兜底
    ///
    /// 数据来源：**优先 winspool API（GetPrinter level 2）**，其次 WMI。
    /// 原因：实测 System.Management 的 WMI 查询在本进程的多个线程上都会失败
    /// （返回"无法读取打印机信息"），而 PowerShell 里同样的查询正常；
    /// winspool 不依赖 COM，任何线程都可靠，而且快一个数量级。
    /// </summary>
    internal static class PrinterKindDetector
    {
        internal sealed class Result
        {
            public bool IsHostBased { get; set; }
            public string Reason { get; set; }
            public string DriverName { get; set; }
            public string PrintProcessor { get; set; }
            public string Datatype { get; set; }
            public string PortName { get; set; }
        }

        private static readonly string[] KnownHostBasedModels =
        {
            "laserjet 1000", "laserjet 1010", "laserjet 1012", "laserjet 1015",
            "laserjet 1018", "laserjet 1020", "laserjet 1022",
            "laserjet p1005", "laserjet p1006", "laserjet p1007", "laserjet p1008",
            "laserjet p1102", "laserjet p1108",
            "laserjet m1005", "laserjet m1136", "laserjet m1132",
            "canon lbp2900", "canon lbp3000", "canon lbp7200", "canon lbp3018",
            "canon l11121e", "canon mf4010", "canon mf4410"
        };

        // WMI 在某些线程上不可用，结果按打印机名缓存；失败结果不缓存，避免固化错误判断。
        private static readonly ConcurrentDictionary<string, Result> Cache =
            new ConcurrentDictionary<string, Result>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 标准打印语言标记：驱动名/型号中出现这些词，说明设备支持 PCL/PS 等设备级语言，
        /// 客户端用同款驱动即可走 RAW 9100，不应按主机型(GDI)拦截。
        /// 注意：只匹配 "PCL6/PCL 6/PCL5/PCL-XL/PCL3/PostScript" 这类明确写法，避免误伤。
        /// </summary>
        private static readonly string[] StandardPdlMarkers =
        {
            "pcl6", "pcl 6", "pcl5", "pcl 5", "pcl-xl", "pclxl", "pcl3",
            "postscript", "ps level", "ps3"
        };

        /// <summary>驱动名/型号是否表明支持标准打印语言（PCL/PS）</summary>
        internal static bool HasStandardPdlMarker(string printerName, string driverName)
        {
            var text = ((driverName ?? string.Empty) + " " + (printerName ?? string.Empty)).ToLowerInvariant();
            foreach (var marker in StandardPdlMarkers)
            {
                if (text.IndexOf(marker, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        public static Result DetectCached(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return Detect(printerName);
            }

            Result cached;
            if (Cache.TryGetValue(printerName, out cached))
            {
                return cached;
            }

            var fresh = Detect(printerName);
            if (!string.IsNullOrEmpty(fresh.Reason) && fresh.Reason != "无法读取打印机信息")
            {
                Cache[printerName] = fresh;
            }

            return fresh;
        }

        public static void Invalidate()
        {
            Cache.Clear();
        }

        public static Result Detect(string printerName)
        {
            var result = new Result();
            if (string.IsNullOrWhiteSpace(printerName))
            {
                result.Reason = "打印机名为空";
                return result;
            }

            // 优先 winspool（可靠、快）
            var read = TryReadViaWinspool(printerName, result);
            if (!read)
            {
                read = TryReadViaWmi(printerName, result);
            }

            if (!read)
            {
                // 查不到信息时不能断言类型：保守返回"非主机型"会错误声明 PCL/PS，
                // 因此这里明确标记为无法判定，由调用方决定策略。
                result.Reason = "无法读取打印机信息";
                return result;
            }

            // 信号 0（最强，压过其余信号）：驱动名/型号表明是标准打印语言（PCL/PS）
            // 修复：HP UPD PCL6 这类驱动自带厂商打印处理器，旧逻辑会误判为主机型并禁用 9100。
            if (HasStandardPdlMarker(printerName, result.DriverName))
            {
                result.IsHostBased = false;
                result.Reason = "驱动/型号表明支持标准打印语言（" + (string.IsNullOrEmpty(result.DriverName) ? printerName : result.DriverName) + "）";
                return result;
            }

            // 信号 0b：v4 类驱动（客户端发 XPS，本服务走 XPS_PASS 直通）同样不属于主机型
            try
            {
                if (Printing.PrintDriverInfo.IsV4Driver(printerName))
                {
                    result.IsHostBased = false;
                    result.Reason = "驱动为 v4 类驱动（支持 XPS 直通）";
                    return result;
                }
            }
            catch
            {
                // 查询失败时继续按后续信号判断
            }

            // 信号 1：打印处理器不是 winprint
            if (!string.IsNullOrEmpty(result.PrintProcessor)
                && !string.Equals(result.PrintProcessor.Trim(), "winprint", StringComparison.OrdinalIgnoreCase))
            {
                result.IsHostBased = true;
                result.Reason = "打印处理器为 " + result.PrintProcessor + "（非 winprint，厂商私有）";
                return result;
            }

            // 信号 2：支持的数据类型里没有 RAW
            if (!string.IsNullOrEmpty(result.Datatype)
                && result.Datatype.IndexOf("RAW", StringComparison.OrdinalIgnoreCase) < 0)
            {
                result.IsHostBased = true;
                result.Reason = "支持的数据类型不含 RAW（" + result.Datatype + "）";
                return result;
            }

            // 信号 3：已知型号兜底
            var haystack = ((result.DriverName ?? string.Empty) + " " + printerName).ToLowerInvariant();
            foreach (var model in KnownHostBasedModels)
            {
                if (haystack.Contains(model))
                {
                    result.IsHostBased = true;
                    result.Reason = "型号属于已知主机型打印机（" + result.DriverName + "）";
                    return result;
                }
            }

            result.Reason = "标准打印语言打印机（打印处理器 " + (string.IsNullOrEmpty(result.PrintProcessor) ? "未知" : result.PrintProcessor) + "）";
            return result;
        }

        // ---------------- winspool ----------------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PRINTER_INFO_2
        {
            public string pServerName;
            public string pPrinterName;
            public string pShareName;
            public string pPortName;
            public string pDriverName;
            public string pComment;
            public string pLocation;
            public IntPtr pDevMode;
            public string pSepFile;
            public string pPrintProcessor;
            public string pDatatype;
            public string pParameters;
            public IntPtr pSecurityDescriptor;
            public uint Attributes;
            public uint Priority;
            public uint DefaultPriority;
            public uint StartTime;
            public uint UntilTime;
            public uint Status;
            public uint cJobs;
            public uint AveragePPM;
        }

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetPrinter(IntPtr hPrinter, int level, IntPtr pPrinter, int cbBuf, ref int pcbNeeded);

        private static bool TryReadViaWinspool(string printerName, Result result)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                if (!OpenPrinter(printerName, out handle, IntPtr.Zero))
                {
                    return false;
                }

                var needed = 0;
                GetPrinter(handle, 2, IntPtr.Zero, 0, ref needed);
                if (needed <= 0)
                {
                    return false;
                }

                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!GetPrinter(handle, 2, buffer, needed, ref needed))
                    {
                        return false;
                    }

                    var info = (PRINTER_INFO_2)Marshal.PtrToStructure(buffer, typeof(PRINTER_INFO_2));
                    result.DriverName = info.pDriverName ?? string.Empty;
                    result.PortName = info.pPortName ?? string.Empty;
                    result.PrintProcessor = info.pPrintProcessor ?? string.Empty;
                    result.Datatype = info.pDatatype ?? string.Empty;
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    try { ClosePrinter(handle); } catch { }
                }
            }
        }

        // ---------------- WMI（备用） ----------------

        private static bool TryReadViaWmi(string printerName, Result result)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT Name, DriverName, PortName, PrintProcessor, Datatype FROM Win32_Printer"))
                {
                    foreach (ManagementObject printer in searcher.Get())
                    {
                        var name = Convert.ToString(printer["Name"]);
                        if (!string.Equals(name, printerName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        result.DriverName = Convert.ToString(printer["DriverName"]) ?? string.Empty;
                        result.PortName = Convert.ToString(printer["PortName"]) ?? string.Empty;
                        result.PrintProcessor = Convert.ToString(printer["PrintProcessor"]) ?? string.Empty;
                        result.Datatype = Convert.ToString(printer["Datatype"]) ?? string.Empty;
                        return true;
                    }
                }
            }
            catch
            {
                // WMI 不可用
            }

            return false;
        }
    }
}
