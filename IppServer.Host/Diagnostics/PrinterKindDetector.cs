using System;
using System.Collections.Generic;
using System.Management;
using System.Text;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 精确判断打印机类型（主机型/GDI 与 标准打印语言）。
    ///
    /// 主机型（GDI/host-based）打印机的数据是驱动私有的光栅流，客户端 RAW 端口监视器
    /// 在作业收尾时会异常关闭连接（实测：对真实打印设备发 FIN，对软件服务端发 RST），
    /// 导致客户端永远判定作业失败并反复重试。这是客户端侧行为，服务端无法修正。
    /// 因此这类打印机不能用 RAW 9100，应使用 IPP。
    ///
    /// 判断依据（多信号，越靠前越可靠）：
    ///   1. 打印处理器（PrintProcessor）不是 winprint —— 厂商私有的打印处理器（如 HP1020PrintProc）几乎等于主机型
    ///   2. 支持的数据类型里没有 RAW —— 主机型驱动通常只提供 IMF 等私有类型
    ///   3. 型号/驱动名命中已知的主机型列表 —— 兜底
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

        public static Result Detect(string printerName)
        {
            var result = new Result();
            if (string.IsNullOrWhiteSpace(printerName))
            {
                result.Reason = "打印机名为空";
                return result;
            }

            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT Name, DriverName, PortName, PrintProcessor, Datatype FROM Win32_Printer"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        var name = Convert.ToString(mo["Name"]);
                        if (!string.Equals(name, printerName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        result.DriverName = Convert.ToString(mo["DriverName"]) ?? string.Empty;
                        result.PortName = Convert.ToString(mo["PortName"]) ?? string.Empty;
                        result.PrintProcessor = Convert.ToString(mo["PrintProcessor"]) ?? string.Empty;
                        result.Datatype = Convert.ToString(mo["Datatype"]) ?? string.Empty;
                        break;
                    }
                }
            }
            catch
            {
                // 查询失败时返回"无法判定"，调用方按非主机型处理，避免误伤
                result.Reason = "无法读取打印机信息";
                return result;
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
    }
}
