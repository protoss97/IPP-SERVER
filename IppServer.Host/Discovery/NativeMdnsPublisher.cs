using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace IppServer.Host.Discovery
{
    /// <summary>
    /// 内置 mDNS（组播 DNS）响应器 —— 不依赖 Bonjour / dns-sd.exe。
    ///
    /// 为什么需要它：
    ///   服务器是动态 IP 时，客户端如果能用 "计算机名.local" 连接 IPP，
    ///   就再也不用因为 IP 变化而重新添加打印机。
    ///   而 "计算机名.local" 的解析必须有人回答 —— 本项目自己回答。
    ///
    /// 与旧实现的区别（旧实现为什么不可用）：
    ///   1. 旧实现只发送公告、**没有接收循环**，客户端查询时无人应答；
    ///   2. 旧实现用 BitConverter 写 16/32 位整数（小端），而 DNS 报文要求**大端**，
    ///      发出去的记录是字节序颠倒的；
    ///   3. 旧实现没有 A 记录，所以 hostname.local 根本解析不到 IP。
    ///
    /// 本实现提供：
    ///   - _ipp._tcp.local 的 PTR 记录
    ///   - 实例名的 SRV（端口 631）与 TXT（rp/ty/pdl/adminurl/UUID）
    ///   - 本机所有 IPv4 地址的 A 记录（hostname.local）
    ///   - 启动/定期公告、退出时发送 goodbye（TTL=0）
    ///   - **响应客户端查询**（这是让 .local 解析可用的关键）
    /// </summary>
    internal sealed class NativeMdnsPublisher : IDisposable
    {
        private const int MdnsPort = 5353;
        private const int PtrTtl = 4500;
        private const int HostTtl = 120;

        private static readonly IPAddress MdnsMulticastAddress = IPAddress.Parse("224.0.0.251");
        private static readonly IPEndPoint MdnsEndpoint = new IPEndPoint(MdnsMulticastAddress, MdnsPort);

        private const ushort TypeA = 1;
        private const ushort TypePtr = 12;
        private const ushort TypeTxt = 16;
        private const ushort TypeSrv = 33;
        private const ushort TypeAny = 255;
        private const ushort ClassIn = 1;

        private readonly string _instanceName;      // 例如 "HP1018"
        private readonly string _serviceType;       // _ipp._tcp.local
        private readonly string _subServiceType;    // _universal._sub._ipp._tcp.local（AirPrint 标记）
        private readonly string _hostName;          // win-pc.local
        private readonly string _queueName;
        private readonly string _printerName;
        private readonly int _port;
        private readonly string _txtRecord;
        private readonly Action<string> _log;

        private UdpClient _udp;
        private Thread _receiveThread;
        private Timer _announceTimer;
        private volatile bool _running;
        private bool _disposed;

        public NativeMdnsPublisher(
            string serviceName,
            string printerName,
            string queueName,
            int port,
            string txtRecord = null,
            Action<string> log = null)
        {
            _instanceName = SanitizeLabel(string.IsNullOrWhiteSpace(serviceName) ? "IPP-Printer" : serviceName);
            _serviceType = "_ipp._tcp.local";
            // AirPrint 专用子类型：macOS/iOS 靠它把打印机识别为 AirPrint（无驱动）打印机。
            // 没有这条 PTR 记录时，macOS 只提供通用 PostScript/PCL 驱动。
            _subServiceType = "_universal._sub._ipp._tcp.local";
            _hostName = SanitizeLabel(GetLocalHostName()) + ".local";
            _queueName = queueName ?? string.Empty;
            _printerName = printerName ?? string.Empty;
            _port = port <= 0 ? 631 : port;
            _txtRecord = txtRecord;
            _log = log;
        }

        /// <summary>完整服务实例名，如 "HP1018._ipp._tcp.local"</summary>
        public string FullServiceName => _instanceName + "." + _serviceType;

        /// <summary>本机 mDNS 主机名，如 "win-pc.local"</summary>
        public string HostName => _hostName;

        /// <summary>挑选用于组播的局域网 IPv4 地址（排除回环、169.254、虚拟网卡）</summary>
        private static IPAddress PickMulticastInterface()
        {
            try
            {
                var candidates = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up
                                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Where(n =>
                    {
                        var name = (n.Name + " " + n.Description).ToLowerInvariant();
                        return !name.Contains("vmware")
                               && !name.Contains("virtualbox")
                               && !name.Contains("vethernet")
                               && !name.Contains("tap")
                               && !name.Contains("vpn")
                               && !name.Contains("loopback")
                               && !name.Contains("bluetooth")
                               && !name.Contains("蓝牙");
                    })
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => new { Address = a.Address, Interface = n }))
                    .Where(x => !IPAddress.IsLoopback(x.Address)
                                && !x.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    .ToList();

                if (candidates.Count == 0)
                {
                    return null;
                }

                // 优先选择承载默认网关的网卡
                var withGateway = candidates
                    .Where(x => x.Interface.GetIPProperties().GatewayAddresses
                        .Any(g => g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork))
                    .ToList();

                return (withGateway.Count > 0 ? withGateway[0] : candidates[0]).Address;
            }
            catch
            {
                return null;
            }
        }
        public bool Start()
        {
            if (_running)
            {
                return true;
            }

            try
            {
                _udp = new UdpClient();
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udp.ExclusiveAddressUse = false;
                _udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                // 显式指定组播出口网卡：多网卡（VMware/VPN/蓝牙）环境下，
                // 不指定会让 Windows 选到虚拟网卡，导致局域网客户端收不到应答。
                var multicastInterface = PickMulticastInterface();
                if (multicastInterface != null)
                {
                    _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                        new MulticastOption(MdnsMulticastAddress, multicastInterface));
                    _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                        multicastInterface.GetAddressBytes());
                    _log?.Invoke($"[mDNS] 使用网卡 {multicastInterface} 发送组播");
                }
                else
                {
                    _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                        new MulticastOption(MdnsMulticastAddress));
                }
                _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                _udp.MulticastLoopback = true;

                _running = true;

                // 接收循环：回答客户端的查询（旧实现缺的就是这一段）
                _receiveThread = new Thread(ReceiveLoop)
                {
                    IsBackground = true,
                    Name = "mdns-" + _instanceName
                };
                _receiveThread.Start();

                // RFC 6762：启动时公告 2~3 次，间隔 1 秒
                Announce();
                // 之后每 60 秒重复公告（RFC 6762 建议）
                _announceTimer = new Timer(_ => Announce(), null, 1000, 60000);

                _log?.Invoke($"mDNS 已广播：{FullServiceName}（{_hostName}:{_port}，队列 '{_queueName}'）");
                return true;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"mDNS 启动失败：{ex.Message}（端口 {MdnsPort} 可能被占用）");
                Dispose();
                return false;
            }
        }

        public void Stop()
        {
            SendGoodbye();
            Dispose();
        }

        // ---------------- 接收与应答 ----------------

        private void ReceiveLoop()
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (_running)
            {
                try
                {
                    var data = _udp.Receive(ref any);
                    if (data == null || data.Length < 12)
                    {
                        continue;
                    }

                    HandleQuery(data, any);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (!_running)
                    {
                        break;
                    }
                }
                catch
                {
                    // 单条报文解析失败不影响后续
                }
            }
        }

        private void HandleQuery(byte[] data, IPEndPoint sender)
        {
            // 头部：ID(2) FLAGS(2) QD AN NS AR
            var flags = ReadU16(data, 2);
            if ((flags & 0x8000) != 0)
            {
                return;   // 这是响应，不是查询
            }

            var qdCount = ReadU16(data, 4);
            if (qdCount == 0)
            {
                return;
            }

            var offset = 12;
            var answers = new List<byte[]>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var q = 0; q < qdCount; q++)
            {
                string name;
                if (!TryReadName(data, ref offset, out name))
                {
                    return;
                }

                if (offset + 4 > data.Length)
                {
                    return;
                }

                var qType = ReadU16(data, offset);
                var qClass = ReadU16(data, offset + 2);
                offset += 4;

                var unicast = (qClass & 0x8000) != 0;

                // 诊断日志：只记录与打印发现相关的查询，避免被局域网其他 mDNS 流量刷屏
                var queryName = name.TrimEnd('.');
                var isPrintRelated = queryName.IndexOf("_ipp", StringComparison.OrdinalIgnoreCase) >= 0
                                     || queryName.IndexOf("_printer", StringComparison.OrdinalIgnoreCase) >= 0
                                     || queryName.IndexOf("_pdl-datastream", StringComparison.OrdinalIgnoreCase) >= 0
                                     || queryName.IndexOf("_universal", StringComparison.OrdinalIgnoreCase) >= 0
                                     || string.Equals(queryName, FullServiceName, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(queryName, _hostName, StringComparison.OrdinalIgnoreCase);
                LogQueryOnce($"{queryName}|{qType}", sender?.Address?.ToString(), isPrintRelated);

                foreach (var record in BuildAnswersFor(name, qType, sender))
                {
                    var key = record.Item1;
                    if (seen.Add(key))
                    {
                        answers.Add(record.Item2);
                    }
                }

                if (unicast)
                {
                    // 查询方要求单播应答
                    SendAnswers(answers, sender);
                    return;
                }
            }

            if (answers.Count > 0)
            {
                // 标准应答：组播
                SendAnswers(answers, MdnsEndpoint);

                // 额外单播回查询方：
                // 多网卡机器上组播可能从错误的接口发出，或路由器丢弃组播；
                // 单播回源地址是最可靠的方式（安卓打印服务依赖这一条）。
                if (sender != null
                    && !sender.Address.Equals(IPAddress.Any)
                    && !sender.Address.Equals(IPAddress.Loopback))
                {
                    SendAnswers(answers, sender);
                }
            }
        }

        private readonly ConcurrentDictionary<string, DateTime> _queryLogTimes = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>查询日志：打印相关查询 60 秒去重；其他 mDNS 流量 10 分钟去重</summary>
        private void LogQueryOnce(string key, string fromAddress, bool isPrintRelated)
        {
            try
            {
                var now = DateTime.Now;
                var windowSeconds = isPrintRelated ? 60 : 600;
                if (_queryLogTimes.TryGetValue(key, out var last) && (now - last).TotalSeconds < windowSeconds)
                {
                    return;
                }

                _queryLogTimes[key] = now;
                _log?.Invoke($"[mDNS] 收到查询：{key}（来源 {fromAddress ?? "?"}）");
            }
            catch
            {
                // 日志失败不影响应答
            }
        }
        /// <summary>根据查询名字与类型，返回可回答的资源记录（去重键 + 报文片段）</summary>
        private IEnumerable<Tuple<string, byte[]>> BuildAnswersFor(string name, ushort qType, IPEndPoint sender)
        {
            var results = new List<Tuple<string, byte[]>>();
            var normalized = name.TrimEnd('.');

            var isServiceType = string.Equals(normalized, _serviceType, StringComparison.OrdinalIgnoreCase);
            var isInstance = string.Equals(normalized, FullServiceName, StringComparison.OrdinalIgnoreCase);
            var isHost = string.Equals(normalized, _hostName, StringComparison.OrdinalIgnoreCase);
            var wantsAny = qType == TypeAny;

            if (isServiceType && (wantsAny || qType == TypePtr))
            {
                results.Add(Tuple.Create("ptr:" + FullServiceName, BuildPtrRecord()));

                // 同一条应答里附带 SRV / TXT / A：
                // Bonjour 客户端会自动再查询，但安卓（华为/小米默认打印服务、Mopria）
                // 的解析器要求"一条应答给全"，否则可能列不出打印机。
                results.Add(Tuple.Create("srv:" + FullServiceName, BuildSrvRecord()));
                results.Add(Tuple.Create("txt:" + FullServiceName, BuildTxtRecord()));

                var addressIndex = 0;
                foreach (var answerIp in GetAnswerAddresses(sender))
                {
                    results.Add(Tuple.Create("a:" + answerIp, BuildARecord(answerIp, HostTtl)));
                    addressIndex++;
                    if (addressIndex > 8)
                    {
                        break;
                    }
                }
            }

            // AirPrint 子类型查询（macOS/iOS 会主动查这个）
            if (string.Equals(normalized, _subServiceType, StringComparison.OrdinalIgnoreCase)
                && (wantsAny || qType == TypePtr))
            {
                results.Add(Tuple.Create("ptr:sub:" + FullServiceName, BuildPtrRecord(PtrTtl, _subServiceType)));
                results.Add(Tuple.Create("srv:" + FullServiceName, BuildSrvRecord()));
                results.Add(Tuple.Create("txt:" + FullServiceName, BuildTxtRecord()));

                var subAddressIndex = 0;
                foreach (var answerIp in GetAnswerAddresses(sender))
                {
                    results.Add(Tuple.Create("a:" + answerIp, BuildARecord(answerIp, HostTtl)));
                    subAddressIndex++;
                    if (subAddressIndex > 8)
                    {
                        break;
                    }
                }
            }

            if (isInstance && (wantsAny || qType == TypeSrv))
            {
                results.Add(Tuple.Create("srv:" + FullServiceName, BuildSrvRecord()));
            }

            if (isInstance && (wantsAny || qType == TypeTxt))
            {
                results.Add(Tuple.Create("txt:" + FullServiceName, BuildTxtRecord()));
            }

            if (isHost && (wantsAny || qType == TypeA))
            {
                var i = 0;
                foreach (var ip in GetAnswerAddresses(sender))
                {
                    results.Add(Tuple.Create("a:" + ip, BuildARecord(ip, HostTtl)));
                    i++;
                    if (i > 8)
                    {
                        break;
                    }
                }
            }

            return results;
        }

        // ---------------- 公告 ----------------

        private void Announce()
        {
            if (!_running)
            {
                return;
            }

            try
            {
                var records = new List<byte[]>
                {
                    BuildPtrRecord(),
                    BuildPtrRecord(PtrTtl, _subServiceType),
                    BuildSrvRecord(),
                    BuildTxtRecord()
                };

                foreach (var ip in GetLocalIPv4Addresses())
                {
                    records.Add(BuildARecord(ip, HostTtl));
                }

                SendAnswers(records, MdnsEndpoint);
            }
            catch
            {
                // 公告失败不影响服务
            }
        }

        private void SendGoodbye()
        {
            if (!_running)
            {
                return;
            }

            try
            {
                // 同一条记录但 TTL=0，表示"服务下线"
                var records = new List<byte[]>
                {
                    BuildPtrRecord(0),
                    BuildPtrRecord(0, _subServiceType),
                    BuildSrvRecord(0),
                    BuildTxtRecord(0)
                };

                SendAnswers(records, MdnsEndpoint);
            }
            catch
            {
                // 忽略
            }
        }

        private void SendAnswers(List<byte[]> answers, IPEndPoint target)
        {
            if (_udp == null || answers.Count == 0)
            {
                return;
            }

            var message = new List<byte>();
            WriteU16(message, 0);          // ID = 0（mDNS 应答）
            WriteU16(message, 0x8400);     // QR=1, AA=1
            WriteU16(message, 0);          // QDCOUNT
            WriteU16(message, answers.Count); // ANCOUNT
            WriteU16(message, 0);          // NSCOUNT
            WriteU16(message, 0);          // ARCOUNT

            foreach (var record in answers)
            {
                message.AddRange(record);
            }

            _udp.Send(message.ToArray(), message.Count, target);
        }

        // ---------------- 资源记录构造 ----------------

        private byte[] BuildPtrRecord(uint ttl = PtrTtl, string ownerName = null)
        {
            var record = new List<byte>();
            WriteName(record, string.IsNullOrEmpty(ownerName) ? _serviceType : ownerName);
            WriteU16(record, TypePtr);
            WriteU16(record, 0x8001);      // IN + cache-flush
            WriteU32(record, ttl);

            var rdata = new List<byte>();
            WriteName(rdata, FullServiceName);
            WriteU16(record, rdata.Count);
            record.AddRange(rdata);
            return record.ToArray();
        }

        private byte[] BuildSrvRecord(uint ttl = PtrTtl)
        {
            var record = new List<byte>();
            WriteName(record, FullServiceName);
            WriteU16(record, TypeSrv);
            WriteU16(record, 0x8001);
            WriteU32(record, ttl);

            var rdata = new List<byte>();
            WriteU16(rdata, 0);            // priority
            WriteU16(rdata, 0);            // weight
            WriteU16(rdata, _port);        // port
            WriteName(rdata, _hostName);   // target
            WriteU16(record, rdata.Count);
            record.AddRange(rdata);
            return record.ToArray();
        }

        private byte[] BuildTxtRecord(uint ttl = PtrTtl)
        {
            var record = new List<byte>();
            WriteName(record, FullServiceName);
            WriteU16(record, TypeTxt);
            WriteU16(record, 0x8001);
            WriteU32(record, ttl);

            var rdata = new List<byte>();
            foreach (var entry in BuildTxtEntries())
            {
                var bytes = Encoding.UTF8.GetBytes(entry);
                if (bytes.Length > 255)
                {
                    continue;
                }

                rdata.Add((byte)bytes.Length);
                rdata.AddRange(bytes);
            }

            if (rdata.Count == 0)
            {
                rdata.Add(0);
            }

            WriteU16(record, rdata.Count);
            record.AddRange(rdata);
            return record.ToArray();
        }

        private List<string> BuildTxtEntries()
        {
            if (!string.IsNullOrEmpty(_txtRecord))
            {
                // 调用方给了完整 TXT（空格分隔的 key=value）
                return new List<string>(_txtRecord.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            }

            // 标准 Bonjour 打印机 TXT 键（RFC 6763 / Bonjour Printing Specification）。
            // txtvers 与 qtotal 是必需项：缺少它们时，部分发现界面（例如麒麟控制中心的
            // 打印机面板）会直接忽略该服务，表现为"发现不到打印机"。
            var entries = new List<string>
            {
                "txtvers=1",                                     // 必需：TXT 记录版本
                "qtotal=1",                                      // 必需：该服务对应的队列数量
                "rp=printers/" + _queueName,
                "ty=" + _printerName,
                "product=(" + _printerName + ")",
                "pdl=application/pdf,image/pwg-raster,image/urf,application/octet-stream", // 声明 PDF/PWG/URF：各平台无驱动发现据此选择格式
                "URF=W8,SRGB24,CP1,IS1,MT1-3-4-5-8,OB10,PQ3-4-5,RS300,V1.4", // macOS/iOS 靠 URF 键识别 AirPrint
                "adminurl=http://" + _hostName + ":" + _port + "/",
                "UUID=" + BuildStableUuid(),
                "note=IPP Server",
                "printer-state=3",                               // 3 = idle
                "usb_MFG=" + ResolveVendor(),
                "usb_MDL=" + _printerName,
                "PaperMax=legal-A4"
            };

            return entries;
        }

        /// <summary>
        /// 从打印机驱动名推断厂商（"HP LaserJet 1018" → "HP"）。
        /// macOS 在添加打印机时用 usb_MFG + usb_MDL 命名驱动，
        /// 写死 "IPP Server" 会显示成 "IPP Server HP1018"，不够直观。
        /// </summary>
        private string ResolveVendor()
        {
            try
            {
                var driver = Printing.PrintDriverInfo.GetDriverName(_printerName);
                if (!string.IsNullOrWhiteSpace(driver))
                {
                    var token = driver.Trim().Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);
                    if (token.Length > 0 && token[0].Length >= 2 && token[0].Length <= 16)
                    {
                        return token[0];
                    }
                }
            }
            catch
            {
                // 忽略
            }

            return "IPP Server";
        }
        private byte[] BuildARecord(IPAddress ip, uint ttl)
        {
            var record = new List<byte>();
            WriteName(record, _hostName);
            WriteU16(record, TypeA);
            WriteU16(record, 0x8001);
            WriteU32(record, ttl);

            var bytes = ip.GetAddressBytes();
            WriteU16(record, bytes.Length);
            record.AddRange(bytes);
            return record.ToArray();
        }

        private string BuildStableUuid()
        {
            // 用主机名+队列名生成稳定 UUID（同一台机器同一队列始终一致）
            var seed = (_hostName + "/" + _queueName).ToLowerInvariant();
            var bytes = Encoding.UTF8.GetBytes(seed);
            var hash = System.Security.Cryptography.MD5.Create().ComputeHash(bytes);
            return new Guid(hash).ToString();
        }

        // ---------------- 工具方法 ----------------

        private static string GetLocalHostName()
        {
            try
            {
                var name = Dns.GetHostName();
                return string.IsNullOrWhiteSpace(name) ? "ipp-server" : name;
            }
            catch
            {
                return "ipp-server";
            }
        }

        /// <summary>DNS 标签只允许字母数字和连字符，空格等替换为连字符</summary>
        private static string SanitizeLabel(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "ipp-server";
            }

            var sb = new StringBuilder();
            foreach (var ch in value)
            {
                if (char.IsLetterOrDigit(ch) || ch == '-')
                {
                    sb.Append(ch);
                }
                else if (ch == ' ' || ch == '_' || ch == '.')
                {
                    sb.Append('-');
                }
            }

            var result = sb.ToString().Trim('-');
            return string.IsNullOrEmpty(result) ? "ipp-server" : result;
        }

        /// <summary>
        /// 选择用于应答的 IPv4 地址：优先只返回与查询方同一 /24 网段的地址，
        /// 避免客户端拿到虚拟网卡（VMware/Hyper-V）的地址而连不上。
        /// </summary>
        private static List<IPAddress> GetAnswerAddresses(IPEndPoint sender)
        {
            var all = GetLocalIPv4Addresses();
            if (sender == null || all.Count <= 1)
            {
                return all;
            }

            var senderBytes = sender.Address.GetAddressBytes();
            var matched = new List<IPAddress>();
            foreach (var address in all)
            {
                var bytes = address.GetAddressBytes();
                if (bytes.Length == 4 && senderBytes.Length == 4
                    && bytes[0] == senderBytes[0] && bytes[1] == senderBytes[1] && bytes[2] == senderBytes[2])
                {
                    matched.Add(address);
                }
            }

            return matched.Count > 0 ? matched : all;
        }

        private static List<IPAddress> GetLocalIPv4Addresses()
        {
            var list = new List<IPAddress>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                        {
                            continue;
                        }

                        if (IPAddress.IsLoopback(addr.Address))
                        {
                            continue;
                        }

                        if (!list.Contains(addr.Address))
                        {
                            list.Add(addr.Address);
                        }
                    }
                }
            }
            catch
            {
                // 枚举失败时返回空列表
            }

            return list;
        }

        private static void WriteU16(List<byte> buffer, int value)
        {
            buffer.Add((byte)((value >> 8) & 0xFF));
            buffer.Add((byte)(value & 0xFF));
        }

        private static void WriteU32(List<byte> buffer, uint value)
        {
            buffer.Add((byte)((value >> 24) & 0xFF));
            buffer.Add((byte)((value >> 16) & 0xFF));
            buffer.Add((byte)((value >> 8) & 0xFF));
            buffer.Add((byte)(value & 0xFF));
        }

        private static ushort ReadU16(byte[] data, int offset)
        {
            if (offset + 1 >= data.Length)
            {
                return 0;
            }

            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        /// <summary>写 DNS 名字（label 序列，以 0 结尾）。不做压缩，保证可读与兼容。</summary>
        private static void WriteName(List<byte> buffer, string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                buffer.Add(0);
                return;
            }

            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                if (bytes.Length == 0 || bytes.Length > 63)
                {
                    continue;
                }

                buffer.Add((byte)bytes.Length);
                buffer.AddRange(bytes);
            }

            buffer.Add(0);
        }

        private static bool TryReadName(byte[] data, ref int offset, out string name)
        {
            name = string.Empty;
            var labels = new List<string>();
            var guard = 0;

            while (offset < data.Length && guard++ < 64)
            {
                var length = data[offset];

                if (length == 0)
                {
                    offset++;
                    name = string.Join(".", labels);
                    return true;
                }

                // 压缩指针
                if ((length & 0xC0) == 0xC0)
                {
                    if (offset + 1 >= data.Length)
                    {
                        return false;
                    }

                    var pointer = ((length & 0x3F) << 8) | data[offset + 1];
                    offset += 2;

                    var pointerOffset = pointer;
                    string pointed;
                    if (TryReadName(data, ref pointerOffset, out pointed) && !string.IsNullOrEmpty(pointed))
                    {
                        labels.Add(pointed);
                    }

                    name = string.Join(".", labels);
                    return true;
                }

                offset++;
                if (offset + length > data.Length)
                {
                    return false;
                }

                labels.Add(Encoding.UTF8.GetString(data, offset, length));
                offset += length;
            }

            return false;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _running = false;

            try { _announceTimer?.Dispose(); } catch { }
            _announceTimer = null;

            try { _udp?.Close(); } catch { }
            _udp = null;

            try
            {
                if (_receiveThread != null && _receiveThread.IsAlive)
                {
                    _receiveThread.Join(500);
                }
            }
            catch
            {
                // 忽略
            }

            _receiveThread = null;
        }
    }
}
