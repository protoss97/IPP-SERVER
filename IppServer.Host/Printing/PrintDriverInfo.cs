using System;
using System.Collections.Generic;
using System.Management;
using Microsoft.Win32;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 打印机驱动的能力信息（驱动名 / 是否 v4 驱动）。
    ///
    /// 为什么需要它：
    ///   XPS_PASS 这种数据类型必须由 **v4 驱动**的过滤管线渲染；v3 驱动（绝大多数老打印机）
    ///   根本不支持，提交必然失败。所以"自动"模式必须先知道驱动版本，否则会做无意义的尝试，
    ///   甚至把 XPS 数据当 RAW 塞给打印机（打出一堆乱码）。
    ///
    /// 判定方式：
    ///   v4 驱动注册在 HKLM\SYSTEM\CurrentControlSet\Control\Print\Environments\{环境}\Drivers\Version-4 下，
    ///   v3 驱动注册在 Version-3 下。按驱动名在 Version-4 中是否存在来判断，稳定可靠。
    /// </summary>
    internal static class PrintDriverInfo
    {
        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<string, string> DriverNameCache =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, bool> V4Cache =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] Environments =
        {
            "Windows x64",
            "Windows NT x86",
            "Windows ARM64"
        };

        /// <summary>读取打印机使用的驱动名（失败返回空串）</summary>
        public static string GetDriverName(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return string.Empty;
            }

            lock (SyncRoot)
            {
                string cached;
                if (DriverNameCache.TryGetValue(printerName, out cached))
                {
                    return cached;
                }
            }

            var driverName = string.Empty;
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT Name, DriverName FROM Win32_Printer"))
                {
                    foreach (ManagementObject printer in searcher.Get())
                    {
                        var name = Convert.ToString(printer["Name"]);
                        if (!string.Equals(name, printerName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        driverName = Convert.ToString(printer["DriverName"]) ?? string.Empty;
                        break;
                    }
                }
            }
            catch
            {
                // 查询失败按未知处理
            }

            lock (SyncRoot)
            {
                DriverNameCache[printerName] = driverName;
            }

            return driverName;
        }

        /// <summary>判断打印机的驱动是否为 v4 驱动（只有 v4 才支持 XPS_PASS）</summary>
        public static bool IsV4Driver(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return false;
            }

            lock (SyncRoot)
            {
                bool cached;
                if (V4Cache.TryGetValue(printerName, out cached))
                {
                    return cached;
                }
            }

            var driverName = GetDriverName(printerName);
            var isV4 = IsDriverNameInVersion4(driverName);

            lock (SyncRoot)
            {
                V4Cache[printerName] = isV4;
            }

            return isV4;
        }

        /// <summary>驱动名是否注册在 Version-4 下</summary>
        public static bool IsDriverNameInVersion4(string driverName)
        {
            if (string.IsNullOrWhiteSpace(driverName))
            {
                return false;
            }

            foreach (var environment in Environments)
            {
                var path = "SYSTEM\\CurrentControlSet\\Control\\Print\\Environments\\"
                           + environment + "\\Drivers\\Version-4";

                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(path))
                    {
                        if (key == null)
                        {
                            continue;
                        }

                        foreach (var subKeyName in key.GetSubKeyNames())
                        {
                            if (string.Equals(subKeyName, driverName, StringComparison.OrdinalIgnoreCase))
                            {
                                return true;
                            }
                        }
                    }
                }
                catch
                {
                    // 无权访问或环境不存在时跳过
                }
            }

            return false;
        }

        /// <summary>清空缓存（驱动变更后调用）</summary>
        public static void Invalidate()
        {
            lock (SyncRoot)
            {
                DriverNameCache.Clear();
                V4Cache.Clear();
            }
        }
    }
}
