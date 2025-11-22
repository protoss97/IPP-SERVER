using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WsdTestService.Discovery;
using WsdTestService.Metadata;

namespace WsdTestService
{
    /// <summary>
    /// WSD测试服务程序
    /// 用于验证Windows"添加设备"能否发现WSD打印机
    /// </summary>
    class Program
    {
        private static WsdDiscoveryService _discoveryService;
        private static WsdMetadataService _metadataService;
        private static HttpListener _httpListener;
        private static CancellationTokenSource _cancellationTokenSource;

        static void Main(string[] args)
        {
            Console.WriteLine("==========================================");
            Console.WriteLine("WSD 测试服务程序");
            Console.WriteLine("用于验证Windows能否发现WSD打印机");
            Console.WriteLine("==========================================");
            Console.WriteLine();

            _cancellationTokenSource = new CancellationTokenSource();

            try
            {
                // 获取本机IP地址（优先使用局域网IP）
                var localIp = GetLocalIpAddress();
                var port = 8080; // HTTP Metadata端点端口

                Console.WriteLine($"检测到的IP地址列表：");
                try
                {
                    var hostEntry = Dns.GetHostEntry(Dns.GetHostName());
                    foreach (var ip in hostEntry.AddressList)
                    {
                        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(ip))
                        {
                            var ipString = ip.ToString();
                            var isSelected = ipString == localIp ? " ← 已选择（局域网IP）" : "";
                            Console.WriteLine($"  • {ipString}{isSelected}");
                        }
                    }
                }
                catch { }
                Console.WriteLine();
                Console.WriteLine($"使用的IP地址: {localIp}");
                Console.WriteLine($"HTTP端口: {port}");
                Console.WriteLine();

                // 设备信息（模拟打印机）
                var deviceUuid = "550e8400-e29b-41d4-a716-446655440000"; // 测试用的固定UUID
                var printerName = "测试IPP打印机";
                var printerUri = $"http://{localIp}:{port}/ipp/printers/test-printer";

                Console.WriteLine($"设备UUID: {deviceUuid}");
                Console.WriteLine($"打印机名称: {printerName}");
                Console.WriteLine($"打印机URI: {printerUri}");
                Console.WriteLine();

                // 1. 启动WSD发现服务（UDP 3702）
                Console.WriteLine("正在启动WSD发现服务（UDP 3702）...");
                _discoveryService = new WsdDiscoveryService(deviceUuid, printerName, localIp, port);
                if (_discoveryService.Start())
                {
                    Console.WriteLine("✓ WSD发现服务已启动");
                }
                else
                {
                    Console.WriteLine("✗ WSD发现服务启动失败");
                    return;
                }
                Console.WriteLine();

                // 2. 启动HTTP Metadata服务
                Console.WriteLine("正在启动HTTP Metadata服务...");
                _metadataService = new WsdMetadataService(deviceUuid, printerName, localIp, port, printerUri);
                _httpListener = new HttpListener();
                _httpListener.Prefixes.Add($"http://{localIp}:{port}/");
                _httpListener.Prefixes.Add($"http://localhost:{port}/");
                _httpListener.Start();
                Console.WriteLine($"✓ HTTP Metadata服务已启动（端口 {port}）");
                Console.WriteLine();

                // 3. 启动HTTP监听循环
                var httpTask = Task.Run(() => HttpListenerLoop(_httpListener, _cancellationTokenSource.Token));
                Console.WriteLine("✓ HTTP请求监听已启动");
                Console.WriteLine();

                Console.WriteLine("==========================================");
                Console.WriteLine("服务运行中...");
                Console.WriteLine($"请在Windows客户端打开'添加设备'，查看是否能发现：'{printerName}'");
                Console.WriteLine("按 Ctrl+C 停止服务");
                Console.WriteLine("==========================================");
                Console.WriteLine();

                // 4. 发送Hello消息（设备上线公告）
                // 注意：Hello消息会在启动后1秒自动发送，然后每30秒定期发送
                // 这里手动发送一次以确保立即宣告设备存在
                Console.WriteLine("正在发送WSD Hello消息（设备上线公告）...");
                _discoveryService.SendHello();
                Console.WriteLine("✓ Hello消息已发送（后续将每30秒自动发送）");
                Console.WriteLine();

                // 等待退出信号
                Console.CancelKeyPress += (sender, e) =>
                {
                    e.Cancel = true;
                    _cancellationTokenSource.Cancel();
                    Console.WriteLine();
                    Console.WriteLine("正在停止服务...");
                };

                // 保持运行
                _cancellationTokenSource.Token.WaitHandle.WaitOne();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"错误: {ex.Message}");
                Console.WriteLine($"堆栈跟踪: {ex.StackTrace}");
            }
            finally
            {
                Cleanup();
            }
        }

        private static async Task HttpListenerLoop(HttpListener listener, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var context = await listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _metadataService.HandleRequestAsync(context.Request, context.Response).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"处理HTTP请求时发生错误: {ex.Message}");
                        }
                    }, cancellationToken);
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 995)
                {
                    // 正常关闭
                    break;
                }
                catch (ObjectDisposedException)
                {
                    // 正常关闭
                    break;
                }
                catch (Exception ex)
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        Console.WriteLine($"HTTP监听错误: {ex.Message}");
                    }
                }
            }
        }

        private static string GetLocalIpAddress()
        {
            try
            {
                var hostEntry = Dns.GetHostEntry(Dns.GetHostName());
                var localIps = new List<IPAddress>();
                
                foreach (var ip in hostEntry.AddressList)
                {
                    if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ip))
                    {
                        localIps.Add(ip);
                    }
                }
                
                // 优先选择局域网IP地址（192.168.x.x, 10.x.x.x, 172.16-31.x.x）
                // 排除虚拟网卡、VPN等
                foreach (var ip in localIps)
                {
                    var ipBytes = ip.GetAddressBytes();
                    var ipString = ip.ToString();
                    
                    // 192.168.x.x
                    if (ipBytes[0] == 192 && ipBytes[1] == 168)
                    {
                        return ipString;
                    }
                    // 10.x.x.x
                    if (ipBytes[0] == 10)
                    {
                        return ipString;
                    }
                    // 172.16.x.x - 172.31.x.x
                    if (ipBytes[0] == 172 && ipBytes[1] >= 16 && ipBytes[1] <= 31)
                    {
                        return ipString;
                    }
                }
                
                // 如果没有找到局域网IP，返回第一个非回环IP
                if (localIps.Count > 0)
                {
                    return localIps[0].ToString();
                }
                
                return "127.0.0.1";
            }
            catch
            {
                return "127.0.0.1";
            }
        }

        private static void Cleanup()
        {
            try
            {
                _discoveryService?.Stop();
                _discoveryService?.Dispose();
            }
            catch { }

            try
            {
                _httpListener?.Stop();
                _httpListener?.Close();
            }
            catch { }

            try
            {
                _metadataService?.Dispose();
            }
            catch { }

            Console.WriteLine("服务已停止");
        }
    }
}

