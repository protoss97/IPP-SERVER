using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WsdTestService.Discovery
{
    /// <summary>
    /// WSD发现服务（WS-Discovery协议）
    /// 监听UDP 3702端口，响应Windows客户端的Probe请求
    /// </summary>
    public class WsdDiscoveryService : IDisposable
    {
        private const int WsdPort = 3702;
        private static readonly IPAddress WsdMulticastAddress = IPAddress.Parse("239.255.255.250");
        private static readonly IPEndPoint WsdMulticastEndpoint = new IPEndPoint(WsdMulticastAddress, WsdPort);

        private UdpClient _udpClient;
        private bool _isDisposed;
        private bool _isRunning;
        private CancellationTokenSource _helloCancellationTokenSource;
        private Task _helloTask;

        private readonly string _deviceUuid;
        private readonly string _printerName;
        private readonly string _localIp;
        private readonly int _httpPort;

        public WsdDiscoveryService(string deviceUuid, string printerName, string localIp, int httpPort)
        {
            _deviceUuid = deviceUuid;
            _printerName = printerName;
            _localIp = localIp;
            _httpPort = httpPort;
        }

        /// <summary>
        /// 启动WSD发现服务
        /// </summary>
        public bool Start()
        {
            if (_isRunning)
                return true;

            try
            {
                _udpClient = new UdpClient();
                _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                
                // 设置广播选项（重要：发送多播消息需要）
                _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);

                // 绑定到本地端口3702
                _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, WsdPort));
                Console.WriteLine($"[WSD] UDP客户端已绑定到端口 {WsdPort}");

                // 加入多播组（重要：需要指定网络接口才能发送多播消息）
                // 获取本地IP地址对应的网络接口
                IPAddress localIpAddr = IPAddress.Parse(_localIp);
                Console.WriteLine($"[WSD] 准备加入多播组 {WsdMulticastAddress}:{WsdPort}，使用网络接口 {localIpAddr}");
                try
                {
                    _udpClient.JoinMulticastGroup(WsdMulticastAddress, localIpAddr);
                    Console.WriteLine($"[WSD] ✓ 成功加入多播组，网络接口：{localIpAddr}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WSD] ✗ 加入多播组失败: {ex.Message}");
                    throw;
                }

                // 设置多播TTL
                _udpClient.Ttl = 255;
                Console.WriteLine($"[WSD] 多播TTL已设置为 255");

                // 设置多播环回（允许接收自己发送的消息，用于测试）
                _udpClient.MulticastLoopback = true;

                // 启动异步接收循环
                _ = Task.Run(ReceiveLoop);

                // 先设置运行标志，这样SendHelloPeriodically才能执行
                _isRunning = true;

                // 启动定期发送Hello消息的任务（在_isRunning设置为true之后）
                _helloCancellationTokenSource = new CancellationTokenSource();
                _helloTask = Task.Run(() => SendHelloPeriodically(_helloCancellationTokenSource.Token));
                Console.WriteLine($"[WSD] 已加入多播组 {WsdMulticastAddress}:{WsdPort}");
                Console.WriteLine($"[WSD] 已启动定期Hello消息发送（每30秒）");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSD] 启动失败: {ex.Message}");
                Dispose();
                return false;
            }
        }

        /// <summary>
        /// 停止WSD发现服务
        /// </summary>
        public void Stop()
        {
            if (!_isRunning)
                return;

            // 停止定期Hello消息发送
            try
            {
                _helloCancellationTokenSource?.Cancel();
                _helloTask?.Wait(TimeSpan.FromSeconds(1));
            }
            catch { }

            try
            {
                // 发送Bye消息（设备下线）
                SendBye();
            }
            catch { }

            _isRunning = false;
            Dispose();
        }

        /// <summary>
        /// 发送Hello消息（设备上线公告）
        /// Hello消息通过UDP多播发送到239.255.255.250:3702
        /// </summary>
        public void SendHello()
        {
            try
            {
                if (_udpClient == null || !_isRunning)
                {
                    Console.WriteLine($"[WSD] 无法发送Hello消息：UDP客户端未就绪或服务未运行");
                    return;
                }

                var helloMessage = BuildHelloMessage();
                var bytes = Encoding.UTF8.GetBytes(helloMessage);
                
                // 发送到多播地址（239.255.255.250:3702）
                Console.WriteLine($"[WSD] 正在发送Hello消息到多播地址 {WsdMulticastEndpoint}...");
                Console.WriteLine($"[WSD] UDP客户端状态：_udpClient={_udpClient != null}, _isRunning={_isRunning}");
                Console.WriteLine($"[WSD] 消息长度：{bytes.Length} 字节");
                
                int bytesSent = _udpClient.Send(bytes, bytes.Length, WsdMulticastEndpoint);
                
                if (bytesSent == bytes.Length)
                {
                    Console.WriteLine($"[WSD] ✓ Hello消息已成功发送（{bytesSent}/{bytes.Length} 字节）到 {WsdMulticastEndpoint}");
                }
                else
                {
                    Console.WriteLine($"[WSD] ⚠ Hello消息部分发送（{bytesSent}/{bytes.Length} 字节）到 {WsdMulticastEndpoint}");
                }
                Console.WriteLine($"[WSD] Hello消息内容：");
                Console.WriteLine(helloMessage);
                Console.WriteLine($"[WSD] --- Hello消息结束 ---");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSD] 发送Hello消息失败: {ex.Message}");
                Console.WriteLine($"[WSD] 堆栈跟踪: {ex.StackTrace}");
            }
        }

        /// <summary>
        /// 定期发送Hello消息（每30秒发送一次）
        /// Hello消息用于主动宣告设备存在，帮助Windows客户端发现设备
        /// 这是WSD协议中打印机发现的关键机制
        /// </summary>
        private async Task SendHelloPeriodically(CancellationToken cancellationToken)
        {
            // 等待UDP客户端和服务完全就绪
            await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
            
            // 启动时立即发送一次
            if (!cancellationToken.IsCancellationRequested && _isRunning && _udpClient != null)
            {
                Console.WriteLine($"[WSD] 正在发送初始Hello消息...");
                SendHello();
            }

            // 然后每30秒发送一次
            while (!cancellationToken.IsCancellationRequested && _isRunning)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                    if (!cancellationToken.IsCancellationRequested && _isRunning && _udpClient != null)
                    {
                        Console.WriteLine($"[WSD] 定期发送Hello消息（每30秒）...");
                        SendHello();
                    }
                }
                catch (TaskCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_isRunning)
                    {
                        Console.WriteLine($"[WSD] 定期发送Hello消息时发生错误: {ex.Message}");
                        Console.WriteLine($"[WSD] 堆栈跟踪: {ex.StackTrace}");
                    }
                }
            }
        }

        /// <summary>
        /// 发送Bye消息（设备下线）
        /// </summary>
        private void SendBye()
        {
            try
            {
                var byeMessage = BuildByeMessage();
                var bytes = Encoding.UTF8.GetBytes(byeMessage);
                _udpClient?.Send(bytes, bytes.Length, WsdMulticastEndpoint);
                Console.WriteLine($"[WSD] Bye消息已发送");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSD] 发送Bye消息失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 接收循环
        /// </summary>
        private async Task ReceiveLoop()
        {
            while (_isRunning && !_isDisposed && _udpClient != null)
            {
                try
                {
                    var result = await _udpClient.ReceiveAsync();
                    var message = Encoding.UTF8.GetString(result.Buffer);
                    var remoteEndpoint = result.RemoteEndPoint;

                    Console.WriteLine($"[WSD] 收到来自 {remoteEndpoint} 的消息（{result.Buffer.Length} 字节）");

                    // 解析消息类型
                    if (IsProbeMessage(message))
                    {
                        Console.WriteLine($"[WSD] 检测到Probe请求，正在响应...");
                        var probeMatch = SendProbeMatch(message, remoteEndpoint);
                        Console.WriteLine($"[WSD] ProbeMatch完整响应内容：");
                        Console.WriteLine(probeMatch);
                        Console.WriteLine($"[WSD] ProbeMatch响应结束（{probeMatch.Length} 字符）");
                    }
                    else if (IsResolveMessage(message))
                    {
                        Console.WriteLine($"[WSD] 检测到Resolve请求，正在响应...");
                        var resolveMatch = SendResolveMatch(message, remoteEndpoint);
                        Console.WriteLine($"[WSD] ResolveMatch完整响应内容：");
                        Console.WriteLine(resolveMatch);
                        Console.WriteLine($"[WSD] ResolveMatch响应结束（{resolveMatch.Length} 字符）");
                    }
                    else
                    {
                        Console.WriteLine($"[WSD] 未知消息类型，前100字符：{message.Substring(0, Math.Min(100, message.Length))}");
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_isRunning)
                    {
                        Console.WriteLine($"[WSD] 接收消息时发生错误: {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// 检查是否是Probe消息
        /// </summary>
        private bool IsProbeMessage(string message)
        {
            var upperMessage = message.ToUpperInvariant();
            return upperMessage.IndexOf("PROBE", StringComparison.Ordinal) >= 0 &&
                   upperMessage.IndexOf("HTTP://SCHEMAS.XMLSOAP.ORG/WS/2005/04/DISCOVERY", StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// 检查是否是Resolve消息
        /// </summary>
        private bool IsResolveMessage(string message)
        {
            var upperMessage = message.ToUpperInvariant();
            return upperMessage.IndexOf("RESOLVE", StringComparison.Ordinal) >= 0 &&
                   upperMessage.IndexOf("HTTP://SCHEMAS.XMLSOAP.ORG/WS/2005/04/DISCOVERY", StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// 发送ProbeMatch响应
        /// </summary>
        private string SendProbeMatch(string probeMessage, IPEndPoint clientEndpoint)
        {
            try
            {
                var messageId = ExtractMessageId(probeMessage);
                var probeMatch = BuildProbeMatchMessage(messageId);
                var bytes = Encoding.UTF8.GetBytes(probeMatch);

                // 直接发送到客户端（单播），而不是多播
                _udpClient.Send(bytes, bytes.Length, clientEndpoint);
                Console.WriteLine($"[WSD] ProbeMatch响应已发送到 {clientEndpoint}");
                return probeMatch;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSD] 发送ProbeMatch响应失败: {ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>
        /// 发送ResolveMatch响应
        /// </summary>
        private string SendResolveMatch(string resolveMessage, IPEndPoint clientEndpoint)
        {
            try
            {
                var messageId = ExtractMessageId(resolveMessage);
                var resolveMatch = BuildResolveMatchMessage(messageId);
                var bytes = Encoding.UTF8.GetBytes(resolveMatch);

                _udpClient.Send(bytes, bytes.Length, clientEndpoint);
                Console.WriteLine($"[WSD] ResolveMatch响应已发送到 {clientEndpoint}");
                return resolveMatch;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WSD] 发送ResolveMatch响应失败: {ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>
        /// 从SOAP消息中提取MessageID
        /// </summary>
        private string ExtractMessageId(string soapMessage)
        {
            try
            {
                // 查找 <a:MessageID>...</a:MessageID> 或 <MessageID>...</MessageID>
                var startTag = soapMessage.IndexOf("<a:MessageID>", StringComparison.Ordinal);
                if (startTag < 0)
                    startTag = soapMessage.IndexOf("<a:MessageID>", StringComparison.OrdinalIgnoreCase);
                if (startTag < 0)
                    startTag = soapMessage.IndexOf("<MessageID>", StringComparison.Ordinal);
                
                if (startTag >= 0)
                {
                    startTag = soapMessage.IndexOf(">", startTag) + 1;
                    var endTag = soapMessage.IndexOf("</", startTag);
                    if (endTag > startTag)
                    {
                        return soapMessage.Substring(startTag, endTag - startTag);
                    }
                }
            }
            catch { }

            // 如果无法提取，生成一个新的
            return $"uuid:{Guid.NewGuid():D}";
        }

        /// <summary>
        /// 构建Hello消息（设备上线公告）
        /// Hello消息应该在启动时和定期发送，以宣告设备存在
        /// </summary>
        private string BuildHelloMessage()
        {
            var hostname = Dns.GetHostName();
            var messageId = $"uuid:{Guid.NewGuid():D}";
            // 与ProbeMatch保持一致，使用标准路径：/wsd/device/metadata
            var xaddrs = $"http://{_localIp}:{_httpPort}/wsd/device/metadata";

            return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<s:Envelope xmlns:s=""http://www.w3.org/2003/05/soap-envelope""
            xmlns:a=""http://schemas.xmlsoap.org/ws/2004/08/addressing""
            xmlns:d=""http://schemas.xmlsoap.org/ws/2005/04/discovery""
            xmlns:pws=""http://schemas.microsoft.com/windows/2006/08/wdp/print"">
    <s:Header>
        <a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Hello</a:Action>
        <a:MessageID>{messageId}</a:MessageID>
        <a:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</a:To>
    </s:Header>
    <s:Body>
        <d:Hello>
            <a:EndpointReference>
                <a:Address>urn:uuid:{_deviceUuid}</a:Address>
            </a:EndpointReference>
            <d:Types>pws:PrintDeviceType</d:Types>
            <d:XAddrs>{xaddrs}</d:XAddrs>
            <d:MetadataVersion>1</d:MetadataVersion>
        </d:Hello>
    </s:Body>
</s:Envelope>";
        }

        /// <summary>
        /// 构建Bye消息
        /// </summary>
        private string BuildByeMessage()
        {
            var messageId = $"uuid:{Guid.NewGuid():D}";

            return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<s:Envelope xmlns:s=""http://www.w3.org/2003/05/soap-envelope""
            xmlns:a=""http://schemas.xmlsoap.org/ws/2004/08/addressing""
            xmlns:d=""http://schemas.xmlsoap.org/ws/2005/04/discovery"">
    <s:Header>
        <a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Bye</a:Action>
        <a:MessageID>{messageId}</a:MessageID>
        <a:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</a:To>
    </s:Header>
    <s:Body>
        <d:Bye>
            <a:EndpointReference>
                <a:Address>urn:uuid:{_deviceUuid}</a:Address>
            </a:EndpointReference>
        </d:Bye>
    </s:Body>
</s:Envelope>";
        }

        /// <summary>
        /// 构建ProbeMatch响应消息
        /// </summary>
        private string BuildProbeMatchMessage(string relatesToMessageId)
        {
            var hostname = Dns.GetHostName();
            var messageId = $"uuid:{Guid.NewGuid():D}";
            // Windows期望Metadata URL，标准路径：/wsd/device/metadata
            // 也可以尝试：/metadatabroker 或 /wsd/metadata
            var xaddrs = $"http://{_localIp}:{_httpPort}/wsd/device/metadata";

            return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<s:Envelope xmlns:s=""http://www.w3.org/2003/05/soap-envelope""
            xmlns:a=""http://schemas.xmlsoap.org/ws/2004/08/addressing""
            xmlns:d=""http://schemas.xmlsoap.org/ws/2005/04/discovery""
            xmlns:pws=""http://schemas.microsoft.com/windows/2006/08/wdp/print"">
    <s:Header>
        <a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/ProbeMatches</a:Action>
        <a:MessageID>{messageId}</a:MessageID>
        <a:RelatesTo>{relatesToMessageId}</a:RelatesTo>
        <a:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:To>
    </s:Header>
    <s:Body>
        <d:ProbeMatches>
            <d:ProbeMatch>
                <a:EndpointReference>
                    <a:Address>urn:uuid:{_deviceUuid}</a:Address>
                </a:EndpointReference>
                <d:Types>pws:PrintDeviceType</d:Types>
                <d:Scopes />
                <d:XAddrs>{xaddrs}</d:XAddrs>
                <d:MetadataVersion>1</d:MetadataVersion>
            </d:ProbeMatch>
        </d:ProbeMatches>
    </s:Body>
</s:Envelope>";
        }

        /// <summary>
        /// 构建ResolveMatch响应消息
        /// </summary>
        private string BuildResolveMatchMessage(string relatesToMessageId)
        {
            var hostname = Dns.GetHostName();
            var messageId = $"uuid:{Guid.NewGuid():D}";
            // Windows期望Metadata URL，标准路径：/wsd/device/metadata
            var xaddrs = $"http://{_localIp}:{_httpPort}/wsd/device/metadata";

            return $@"<?xml version=""1.0"" encoding=""utf-8""?>
<s:Envelope xmlns:s=""http://www.w3.org/2003/05/soap-envelope""
            xmlns:a=""http://schemas.xmlsoap.org/ws/2004/08/addressing""
            xmlns:d=""http://schemas.xmlsoap.org/ws/2005/04/discovery""
            xmlns:pws=""http://schemas.microsoft.com/windows/2006/08/wdp/print"">
    <s:Header>
        <a:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/ResolveMatches</a:Action>
        <a:MessageID>{messageId}</a:MessageID>
        <a:RelatesTo>{relatesToMessageId}</a:RelatesTo>
        <a:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:To>
    </s:Header>
    <s:Body>
        <d:ResolveMatches>
            <d:ResolveMatch>
                <a:EndpointReference>
                    <a:Address>urn:uuid:{_deviceUuid}</a:Address>
                </a:EndpointReference>
                <d:Types>pws:PrintDeviceType</d:Types>
                <d:Scopes />
                <d:XAddrs>{xaddrs}</d:XAddrs>
                <d:MetadataVersion>1</d:MetadataVersion>
            </d:ResolveMatch>
        </d:ResolveMatches>
    </s:Body>
</s:Envelope>";
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            _isRunning = false;

            // 停止定期Hello消息发送
            try
            {
                _helloCancellationTokenSource?.Cancel();
                _helloTask?.Wait(TimeSpan.FromSeconds(2));
                _helloCancellationTokenSource?.Dispose();
            }
            catch { }

            try
            {
                if (_udpClient != null)
                {
                    // .NET Framework 的 DropMulticastGroup 只接受一个参数（多播地址）
                    _udpClient.DropMulticastGroup(WsdMulticastAddress);
                }
            }
            catch { }

            try
            {
                _udpClient?.Close();
            }
            catch { }

            _udpClient?.Dispose();
            _udpClient = null;
        }
    }
}

