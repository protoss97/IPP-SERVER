using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// 客户端信息识别：IP、MAC、计算机名、操作系统。
    ///
    /// 用途是让日志里每个作业都能看清楚"谁、从哪台机器、用什么系统、打了什么文档"，
    /// 排查问题时不用再去对比 IP。结果按 IP 缓存，避免每个作业都做一次 ARP/DNS。
    /// </summary>
    internal static class ClientInfo
    {
        private const int CacheMinutes = 10;

        private sealed class Entry
        {
            public string Mac;
            public string HostName;
            public DateTime UpdatedAt;
        }

        private static readonly Dictionary<string, Entry> Cache =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private static readonly object CacheLock = new object();

        /// <summary>
        /// 生成一行客户端描述，例如：
        /// 192.168.1.88 | MAC 00-1A-2B-3C-4D-5E | 主机 WIN11 | 系统 Windows 10
        /// </summary>
        internal static string Describe(string ip, string userAgent)
        {
            if (string.IsNullOrWhiteSpace(ip))
            {
                return "(未知客户端)";
            }

            var entry = GetEntry(ip);
            var parts = new List<string> { ip };

            if (!string.IsNullOrEmpty(entry.Mac))
            {
                parts.Add("MAC " + entry.Mac);
            }

            if (!string.IsNullOrEmpty(entry.HostName))
            {
                parts.Add("主机 " + entry.HostName);
            }

            var os = DescribeOperatingSystem(userAgent);
            if (!string.IsNullOrEmpty(os))
            {
                parts.Add("系统 " + os);
            }

            return string.Join(" | ", parts);
        }

        /// <summary>清空缓存（服务重启/配置变更时调用）</summary>
        internal static void Clear()
        {
            lock (CacheLock)
            {
                Cache.Clear();
            }
        }

        private static Entry GetEntry(string ip)
        {
            lock (CacheLock)
            {
                if (Cache.TryGetValue(ip, out var cached)
                    && (DateTime.Now - cached.UpdatedAt).TotalMinutes < CacheMinutes)
                {
                    return cached;
                }
            }

            // 先占位，避免并发时多个线程同时解析同一个 IP
            var entry = new Entry { UpdatedAt = DateTime.Now };
            lock (CacheLock)
            {
                Cache[ip] = entry;
            }

            try
            {
                entry.Mac = ResolveMac(ip);
            }
            catch
            {
                // 忽略
            }

            try
            {
                // 反向 DNS 可能较慢，给 1.5 秒上限，超时就留空（下次作业会重试）
                var task = Task.Run(() => Dns.GetHostEntry(ip).HostName);
                if (task.Wait(1500) && !string.IsNullOrWhiteSpace(task.Result))
                {
                    var name = task.Result.Trim();
                    // 去掉 .local / 域名后缀，只留主机名
                    var dot = name.IndexOf('.');
                    entry.HostName = dot > 0 ? name.Substring(0, dot) : name;
                }
            }
            catch
            {
                // 忽略
            }

            entry.UpdatedAt = DateTime.Now;
            return entry;
        }

        /// <summary>通过 ARP 表获取 MAC（仅 IPv4；IPv6 链路本地地址无法直接取）</summary>
        private static string ResolveMac(string ip)
        {
            if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return null;
            }

            var bytes = address.GetAddressBytes();

            // SendARP 的 IPAddr 参数按"网络字节序"存放：内存中必须是 A.B.C.D 的原始顺序，
            // 因此这里用低位在前的方式组装小端 int（写成大端会得到错误的地址而返回失败）。
            var dest = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);

            var mac = new byte[6];
            var length = mac.Length;

            var result = SendARP(dest, 0, mac, ref length);
            if (result != 0 || length <= 0)
            {
                return null;
            }

            return string.Join("-", mac.Take(6).Select(b => b.ToString("X2")));
        }

        /// <summary>从 User-Agent / IPP 客户端标识推断操作系统</summary>
        private static string DescribeOperatingSystem(string userAgent)
        {
            if (string.IsNullOrWhiteSpace(userAgent))
            {
                return null;
            }

            var ua = userAgent;

            // Windows 自带的 IPP 客户端固定发送 "Internet Print Provider"（不含 Windows 字样），
            // 必须显式识别，否则会显示成 UA 原文。
            if (Contains(ua, "Internet Print")
                || Contains(ua, "InternetPrint")
                || Contains(ua, "Microsoft")
                || Contains(ua, "WinHTTP")
                || Contains(ua, "MSIPP"))
            {
                return "Windows";
            }

            if (Contains(ua, "Windows"))
            {
                var version = System.Text.RegularExpressions.Regex.Match(ua, @"Windows\s*(?:NT\s*)?([0-9]+(?:\.[0-9]+)?)");
                if (version.Success)
                {
                    switch (version.Groups[1].Value.Split('.')[0])
                    {
                        case "10": return "Windows 10/11";
                        case "6": return "Windows 7/8";
                        case "5": return "Windows XP";
                    }
                }

                return "Windows";
            }

            if (Contains(ua, "Darwin")
                || Contains(ua, "Mac OS X")
                || Contains(ua, "Macintosh"))
            {
                return "macOS";
            }

            if (Contains(ua, "Linux"))
            {
                return "Linux";
            }

            if (Contains(ua, "CUPS"))
            {
                // CUPS 但没带平台信息（部分旧版本），只能标为 CUPS
                return "CUPS（Linux/macOS）";
            }

            if (Contains(ua, "curl"))
            {
                return "命令行工具（curl）";
            }

            if (Contains(ua, "ipptool"))
            {
                return "命令行工具（ipptool）";
            }

            // 不可识别时截断后原样保留，便于人工判断
            var trimmed = ua.Trim();
            return trimmed.Length > 40 ? trimmed.Substring(0, 40) + "…" : trimmed;
        }

        private static bool Contains(string text, string value)
        {
            return text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(int destIp, int srcIp, byte[] macAddr, ref int phyAddrLen);
    }
}
