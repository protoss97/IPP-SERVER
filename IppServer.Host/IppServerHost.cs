using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IppServer.Host.Ipp;
using IppServer.Host.Printing;

namespace IppServer.Host
{
    internal sealed class IppServerHost : IDisposable
    {
        private const int MaxJobSizeBytes = 200 * 1024 * 1024; // 200 MB
        private static readonly TimeSpan PrintJobTimeout = TimeSpan.FromMinutes(3);
        private const int CompletedJobVisibleSeconds = 10;
        private const int CompletedJobRetentionSeconds = 20;
        private const int ProcessingStateHoldMilliseconds = 10000;
        
        private readonly HttpListener _listener = new HttpListener();
        private readonly ServerConfig _config;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Action<string> _logCallback;
        private Task _listenerLoop = Task.CompletedTask;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _queueLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        // 作业跟踪：记录最近完成的作业（用于 Get-Jobs 响应）
        private readonly ConcurrentDictionary<string, List<CompletedJob>> _completedJobs = new ConcurrentDictionary<string, List<CompletedJob>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _queueProcessingHold = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        // mDNS服务发现管理器
        private Discovery.MdnsServiceDiscovery _mdnsDiscovery;
        
        private class CompletedJob
        {
            public int JobId { get; set; }
            public int JobState { get; set; } = 3; // processing -> completed
            public string JobUri { get; set; }
            public string JobName { get; set; }
            public DateTime CompletedTime { get; set; }
            public DateTime CreatedTime { get; set; }
            public DateTime ProcessingHoldUntil { get; set; } = DateTime.MinValue;
        }
        
        private int _nextJobId = 1; // 作业ID计数器

        public IppServerHost(ServerConfig config, Action<string> logCallback = null)
        {
            _config = config;
            _logCallback = logCallback;
            _listener.Prefixes.Add(config.BasePrefix);
        }

        public void Start()
        {
            _listener.Start();
            _listenerLoop = Task.Run(ListenLoopAsync);
            
            // 获取本机IP地址
            var localIps = GetLocalIpAddresses();
            var port = ExtractPortFromPrefix(_config.BasePrefix);
            var path = ExtractPathFromPrefix(_config.BasePrefix);
            
            Log("=".PadRight(60, '='));
            Log("IPP 服务器已启动");
            Log("=".PadRight(60, '='));
            
            if (localIps.Count > 0)
            {
                Log($"监听地址（客户端可使用以下任一地址连接）：");
                foreach (var ip in localIps)
                {
                    Log($"  • http://{ip}:{port}{path}");
                    Log($"  • ipp://{ip}:{port}{path}");
                }
            }
            else
            {
                Log($"监听地址：{_config.BasePrefix}");
            }
            
            if (_config.QueueToPrinter.Count > 0)
            {
                Log($"已共享的打印机队列：");
                foreach (var kvp in _config.QueueToPrinter)
                {
                    Log($"  • {kvp.Key} -> {kvp.Value}");
                    if (localIps.Count > 0)
                    {
                        // 显示所有IP地址的URL，每个URL单独一行
                        foreach (var ip in localIps)
                        {
                            Log($"    http://{ip}:{port}{path}{kvp.Key}");
                        }
                    }
                }
            }
            else
            {
                Log("警告：当前没有配置任何打印机队列");
            }
            Log("=".PadRight(60, '='));
            
            // 异步启动mDNS服务发现（避免阻塞UI线程）
            Task.Run(() => StartMdnsDiscovery(localIps, port, path));
        }
        
        /// <summary>
        /// 启动mDNS服务发现（在后台线程执行，避免阻塞UI）
        /// </summary>
        private void StartMdnsDiscovery(List<string> localIps, int port, string path)
        {
            try
            {
                // 准备打印机服务信息
                var printerServices = new List<Discovery.MdnsServiceDiscovery.PrinterServiceInfo>();
                foreach (var kvp in _config.QueueToPrinter)
                {
                    printerServices.Add(new Discovery.MdnsServiceDiscovery.PrinterServiceInfo
                    {
                        ServiceName = $"{kvp.Value} ({kvp.Key})",
                        QueueName = kvp.Key,
                        PrinterName = kvp.Value
                    });
                }
                
                // 创建并启动mDNS服务发现
                _mdnsDiscovery = new Discovery.MdnsServiceDiscovery(_logCallback);
                if (printerServices.Count > 0)
                {
                    _mdnsDiscovery.Start(printerServices, port, _logCallback);
                }
            }
            catch (Exception ex)
            {
                Log($"启动mDNS服务发现时发生错误：{ex.Message}");
            }
        }
        
        private static int ExtractPortFromPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return 8631;
            }

            try
            {
                // 优先使用正则表达式直接从字符串中提取端口号（更可靠，不受URI解析影响）
                // 支持格式：http://+:8631/printers/ 或 http://192.168.1.1:8631/printers/
                var match = System.Text.RegularExpressions.Regex.Match(prefix, @":(\d+)/");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedPort) && parsedPort > 0)
                {
                    return parsedPort;
                }
                
                // 如果正则表达式失败，尝试使用 Uri 解析
                var uri = new Uri(prefix);
                // Uri.Port 如果明确指定了端口（包括80和443），会返回实际端口号
                // 如果未指定端口，返回 -1（对于http默认80，https默认443，但Port属性返回-1）
                if (uri.Port > 0)
                {
                    return uri.Port;
                }
                
                // 如果 Uri.Port 返回 -1，说明使用的是默认端口，但我们配置的应该总是明确指定端口
                // 尝试从原始字符串中再次提取
                match = System.Text.RegularExpressions.Regex.Match(prefix, @":(\d+)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out parsedPort) && parsedPort > 0)
                {
                    return parsedPort;
                }
                
                return 8631; // 默认值
            }
            catch
            {
                // 如果解析失败，尝试从字符串中提取端口号
                try
                {
                    var match = System.Text.RegularExpressions.Regex.Match(prefix, @":(\d+)/");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedPort) && parsedPort > 0)
                    {
                        return parsedPort;
                    }
                }
                catch
                {
                    // 忽略
                }
                
                return 8631;
            }
        }
        
        private static string ExtractPathFromPrefix(string prefix)
        {
            try
            {
                var uri = new Uri(prefix);
                return uri.AbsolutePath;
            }
            catch
            {
                return "/printers/";
            }
        }
        
        private static List<string> GetLocalIpAddresses()
        {
            var ips = new List<string>();
            try
            {
                var hostName = Dns.GetHostName();
                var hostEntry = Dns.GetHostEntry(hostName);
                
                foreach (var ip in hostEntry.AddressList)
                {
                    // 只返回 IPv4 地址，排除回环地址
                    if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && 
                        !IPAddress.IsLoopback(ip))
                    {
                        ips.Add(ip.ToString());
                    }
                }
            }
            catch
            {
                // 忽略错误
            }
            return ips;
        }

        private async Task ListenLoopAsync()
        {
            var token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                HttpListenerContext context = null;

                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 995)
                {
                    // 正常关闭，不记录日志
                    break;
                }
                catch (ObjectDisposedException)
                {
                    // 正常关闭，不记录日志
                    break;
                }
                catch (Exception ex)
                {
                    Log($"接受连接失败：{ex.Message}");
                }

                if (context != null)
                {
                    _ = Task.Run(() => HandleRequestAsync(context, token), token);
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken token)
        {
            var request = context.Request;
            var response = context.Response;

            try
            {
                if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    var queueNameForGet = ExtractQueueName(request.Url);
                    var isTest = string.Equals(request.QueryString["test"], "1", StringComparison.OrdinalIgnoreCase);

                    if (isTest && !string.IsNullOrEmpty(queueNameForGet) &&
                        _config.QueueToPrinter.TryGetValue(queueNameForGet, out var printerForTest))
                    {
                        await HandleWebTestPrintAsync(response, printerForTest, queueNameForGet, token).ConfigureAwait(false);
                        return;
                    }

                    await WriteStatusPageAsync(response).ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    await WritePlainResponse(response, HttpStatusCode.MethodNotAllowed, "仅支持 POST 请求。").ConfigureAwait(false);
                    return;
                }

                var clientIp = request.RemoteEndPoint?.Address?.ToString() ?? "未知";
                var queueName = ExtractQueueName(request.Url);
                
                if (!_config.QueueToPrinter.TryGetValue(queueName, out var printerName))
                {
                    Log($"[{clientIp}] 访问未知队列：{queueName}");
                    await WritePlainResponse(response, HttpStatusCode.NotFound, $"未知的打印队列：{queueName}").ConfigureAwait(false);
                    return;
                }

                var payload = await ReadBodyAsync(request.InputStream).ConfigureAwait(false);
                var ippRequest = IppRequestParser.Parse(payload);

                // 诊断日志：记录收到的请求
                Log($"[{clientIp}] 收到 IPP 请求：操作={ippRequest.Operation} (0x{(ushort)ippRequest.Operation:X4}), 请求ID={ippRequest.RequestId}, 版本={ippRequest.Version >> 8}.{ippRequest.Version & 0xFF}, 队列={queueName}");
                
                // 记录所有请求的详细信息（用于诊断 Windows 客户端行为）
                if (ippRequest.Operation == IppOperation.PrintJob || ippRequest.Operation == IppOperation.GetJobs || ippRequest.Operation == IppOperation.GetJobAttributes)
                {
                    var requestDetails = new StringBuilder();
                    requestDetails.AppendLine($"[{clientIp}] 请求详情：");
                    requestDetails.AppendLine($"  操作：{ippRequest.Operation}");
                    requestDetails.AppendLine($"  请求ID：{ippRequest.RequestId}");
                    requestDetails.AppendLine($"  版本：{ippRequest.Version >> 8}.{ippRequest.Version & 0xFF}");
                    requestDetails.AppendLine($"  队列：{queueName}");
                    if (ippRequest.Operation == IppOperation.PrintJob)
                    {
                        var jobName = ExtractAttributeValue(ippRequest, "job-name");
                        requestDetails.AppendLine($"  作业名称：{jobName ?? "(未指定)"}");
                    }
                    Log(requestDetails.ToString());
                }
                
                // 如果是 Get-Job-Attributes 请求，记录请求的属性
                if (ippRequest.Operation == IppOperation.GetJobAttributes)
                {
                    var requestedJobId = ExtractAttributeValue(ippRequest, "job-id");
                    var requestedAttributes = ExtractRequestedAttributes(ippRequest);
                    Log($"[{clientIp}] Get-Job-Attributes 详情：job-id={requestedJobId ?? "(未指定)"}, requested-attributes={string.Join(", ", requestedAttributes ?? new List<string> { "all" })}");
                }

                // 构建打印机 URI（用于响应）
                var requestUri = request.Url;
                var printerUri = $"{requestUri.Scheme}://{requestUri.Host}:{requestUri.Port}{requestUri.AbsolutePath}";

                switch (ippRequest.Operation)
                {
                    case IppOperation.PrintJob:
                        await HandlePrintJobAsync(response, ippRequest, printerName, queueName, clientIp, printerUri, token).ConfigureAwait(false);
                        break;
                    case IppOperation.GetPrinterAttributes:
                        await HandleGetPrinterAttributesAsync(request, response, ippRequest, printerName, queueName).ConfigureAwait(false);
                        break;
                    case IppOperation.ValidateJob:
                        await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0000).ConfigureAwait(false);
                        break;
                    case IppOperation.CreateJob:
                        await HandleCreateJobAsync(response, ippRequest, printerName, queueName).ConfigureAwait(false);
                        break;
                    case IppOperation.SendDocument:
                        await HandleSendDocumentAsync(response, ippRequest, printerName, queueName, clientIp, token).ConfigureAwait(false);
                        break;
                    case IppOperation.GetJobs:
                        await HandleGetJobsAsync(response, ippRequest, printerName, queueName, clientIp).ConfigureAwait(false);
                        break;
                    case IppOperation.GetJobAttributes:
                        await HandleGetJobAttributesAsync(response, ippRequest, printerName, queueName, clientIp).ConfigureAwait(false);
                        break;
                    case IppOperation.CancelJob:
                        await HandleCancelJobAsync(response, ippRequest, queueName, clientIp).ConfigureAwait(false);
                        break;
                    default:
                        await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0501).ConfigureAwait(false);
                        break;
                }
            }
            catch (InvalidDataException ex)
            {
                var clientIp = request?.RemoteEndPoint?.Address?.ToString() ?? "未知";
                Log($"[{clientIp}] 请求解析失败：{ex.Message}");
                await WritePlainResponse(response, HttpStatusCode.BadRequest, ex.Message).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var clientIp = request?.RemoteEndPoint?.Address?.ToString() ?? "未知";
                Log($"[{clientIp}] 打印任务被取消");
                await WritePlainResponse(response, HttpStatusCode.ServiceUnavailable, "打印任务已取消。").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var clientIp = request?.RemoteEndPoint?.Address?.ToString() ?? "未知";
                Log($"[{clientIp}] 处理请求失败：{ex.GetType().Name} - {ex.Message}");
                response.StatusCode = (int)HttpStatusCode.InternalServerError;
                try
                {
                    await WritePlainResponse(response, HttpStatusCode.InternalServerError, $"服务器错误：{ex.Message}").ConfigureAwait(false);
                }
                catch
                {
                    // 忽略响应写入错误
                }
            }
            finally
            {
                response.Close();
            }
        }

        private async Task HandlePrintJobAsync(HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName, string clientIp, string printerUri, CancellationToken token)
        {
            // 检查文档数据
            if (ippRequest.DocumentData == null || ippRequest.DocumentData.Length == 0)
            {
                Log($"[{clientIp}] 打印任务失败：队列 '{queueName}' -> 打印机 '{printerName}'，原因：文档数据为空");
                await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0409).ConfigureAwait(false);
                return;
            }
            
            if (ippRequest.DocumentData.Length > MaxJobSizeBytes)
            {
                var limitStr = FormatFileSize(MaxJobSizeBytes);
                Log($"[{clientIp}] 打印任务被拒绝：队列 '{queueName}' -> 打印机 '{printerName}'，原因：文件过大（超过 {limitStr}）");
                await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0409).ConfigureAwait(false);
                return;
            }

            // 提取文档信息
            var docFormat = ExtractAttributeValue(ippRequest, "document-format");
            // 如果未指定格式，尝试通过文件头识别
            if (string.IsNullOrEmpty(docFormat) || docFormat == "application/octet-stream")
            {
                docFormat = DetectFileFormat(ippRequest.DocumentData);
            }
            
            var jobName = ExtractAttributeValue(ippRequest, "job-name");
            var userName = ExtractAttributeValue(ippRequest, "requesting-user-name") ?? "未知用户";
            var fileSize = ippRequest.DocumentData.Length;
            var fileSizeStr = FormatFileSize(fileSize);
            
            // 记录打印任务信息
            Log($" 收到客户端{clientIp}的请求的打印任务：");
            Log($"  客户端IP：{clientIp}/客户端用户{userName}");
            Log($"  文档名：{jobName ?? "(未指定)"}");
            Log($"  文件大小：{fileSizeStr} ({fileSize:N0} 字节)");
            Log($"  文档格式：{docFormat}");
            Log($"  目标：队列 '{queueName}' -> 打印机 '{printerName}'");

            var queueLock = GetQueueLock(queueName);
            var lockAcquired = false;
            CancellationTokenSource timeoutCts = null;
            try
            {
                var docName = $"IPP Job {queueName} {DateTime.Now:yyyyMMddHHmmss}";
                var startTime = DateTime.Now;
                
                await queueLock.WaitAsync(token).ConfigureAwait(false);
                lockAcquired = true;

                timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(PrintJobTimeout);
                
                // 根据 IPP 规范和 SharpIppNext 的实现，Print-Job 响应应该返回 processing (5) 状态
                // 客户端会通过 Get-Jobs 或 Get-Job-Attributes 查询状态更新
                var jobId = System.Threading.Interlocked.Increment(ref _nextJobId);
                var job = new CompletedJob
                {
                    JobId = jobId,
                    JobState = 5, // processing - 符合 IPP 规范，表示作业正在处理中
                    JobUri = printerUri.TrimEnd('/') + $"/{jobId}",
                    JobName = jobName ?? "(未指定)",
                    CreatedTime = DateTime.Now,
                    CompletedTime = DateTime.MaxValue, // 使用 MaxValue 表示尚未完成
                    ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds)
                };
                var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                lock (jobList)
                {
                    jobList.Add(job);
                    CleanupCompletedJobs(jobList, DateTime.Now);
                    Log($"[{clientIp}] 创建打印作业：job-id={jobId}, 状态=processing, 队列 '{queueName}'");
                }
                ExtendQueueProcessingHold(queueName);
                
                // Print-Job 响应返回 processing (5) 状态，符合 IPP 规范
                // 客户端会通过 Get-Jobs 或 Get-Job-Attributes 查询状态，看到从 processing -> completed 的转换
                var payload = IppResponseWriter.CreatePrintJobResponse(ippRequest.RequestId, ippRequest.Version, jobId, 5, printerUri, jobName, "job-printing");
                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "application/ipp";
                response.ContentLength64 = payload.Length;
                await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                response.OutputStream.Close();
                
                // 诊断日志：记录完整响应内容的十六进制转储
                var hexDump = new StringBuilder();
                for (int i = 0; i < payload.Length; i++)
                {
                    if (i > 0 && i % 16 == 0) hexDump.AppendLine();
                    hexDump.Append($"{payload[i]:X2} ");
                }
                Log($"[{clientIp}] 发送 Print-Job 响应：状态码=0x0000, job-id={jobId}, job-state=processing, 大小={payload.Length} 字节");
                Log($"[{clientIp}] 响应内容（十六进制）：");
                Log(hexDump.ToString());
                
                // 异步执行打印（不阻塞响应）
                // 注意：timeoutCts 需要在异步任务中释放，因为 HTTP 响应发送后，外层的 finally 会执行
                // 但此时异步任务可能还在运行，所以不能在外层释放
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // 开始打印（作业状态是 processing (5)）
                        var printStartTime = DateTime.Now;
                        WindowsPrinterDispatcher.SendToPrinter(printerName, ippRequest.DocumentData, docName, timeoutCts.Token);
                        var duration = (DateTime.Now - printStartTime).TotalSeconds;

                        // 保持 processing 状态一段时间，确保客户端能看到正在打印
                        try
                        {
                            await Task.Delay(ProcessingStateHoldMilliseconds, timeoutCts.Token).ConfigureAwait(false);
                        }
                        catch (TaskCanceledException)
                        {
                            // 任务被取消，忽略延迟
                        }

                        var stateInfo = string.Empty;
                        lock (jobList)
                        {
                            if (job.JobState == 5)
                            {
                                job.JobState = 9; // completed
                                job.CompletedTime = DateTime.Now;
                                job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                                stateInfo = "processing -> completed";
                            }
                            else
                            {
                                stateInfo = $"stayed in state {job.JobState}";
                            }
                        }
                        ExtendQueueProcessingHold(queueName);

                        // 已完成作业只保留短时间，给客户端看到“已完成”状态
                        await Task.Delay(TimeSpan.FromSeconds(CompletedJobVisibleSeconds)).ConfigureAwait(false);
                        lock (jobList)
                        {
                            CleanupCompletedJobs(jobList, DateTime.Now);
                        }
                        
                        Log($"[{clientIp}] 打印任务完成：");
                        Log($"  文档名：{jobName ?? "(未指定)"}");
                        Log($"  打印机：{printerName}");
                        Log($"  作业ID：{jobId}");
                        Log($"  耗时：{duration:F2} 秒");
                        Log($"  状态已更新：{stateInfo}");
                    }
                    catch (OperationCanceledException)
                    {
                        // 更新作业状态为错误（超时或被取消）
                        lock (jobList)
                        {
                            job.JobState = 6; // processing-stopped (根据 IPP 规范，6=processing-stopped)
                            job.CompletedTime = DateTime.Now;
                            job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                        }
                        ExtendQueueProcessingHold(queueName);
                        Log($"[{clientIp}] 打印任务被取消或超时：job-id={jobId}");
                    }
                    catch (Exception ex)
                    {
                        // 更新作业状态为错误
                        lock (jobList)
                        {
                            job.JobState = 6; // processing-stopped (根据 IPP 规范，6=processing-stopped)
                            job.CompletedTime = DateTime.Now;
                            job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                        }
                        ExtendQueueProcessingHold(queueName);
                        Log($"[{clientIp}] 打印任务失败：job-id={jobId}, 错误={ex.Message}");
                    }
                    finally
                    {
                        // 在异步任务中释放 timeoutCts 和 queueLock
                        timeoutCts?.Dispose();
                        if (lockAcquired)
                        {
                            queueLock.Release();
                        }
                    }
                });
                
                // 注意：timeoutCts 和 queueLock 的释放由异步任务负责
                // 不在外层 finally 中释放，因为异步任务可能还在运行
                return;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Log($"[{clientIp}] 打印任务超时：队列 '{queueName}' -> 打印机 '{printerName}'，超过 {PrintJobTimeout.TotalMinutes:F0} 分钟未完成");
                await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0501).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[{clientIp}] 打印任务失败：");
                Log($"  文档名：{jobName ?? "(未指定)"}");
                Log($"  打印机：{printerName}");
                Log($"  错误：{ex.Message}");
                // 返回服务器错误
                await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0500).ConfigureAwait(false);
            }
            finally
            {
                // 注意：如果异步任务已启动，timeoutCts 和 queueLock 的释放由异步任务负责
                // 只有在异常情况下（异步任务未启动）才在这里释放
                if (!lockAcquired)
                {
                    timeoutCts?.Dispose();
                }
                // lockAcquired 为 true 时，说明异步任务已启动，由异步任务负责释放
            }
        }
        
        private SemaphoreSlim GetQueueLock(string queueName)
        {
            var key = string.IsNullOrWhiteSpace(queueName) ? string.Empty : queueName;
            return _queueLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        }
        
        private static string FormatFileSize(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB" };
            double len = bytes;
            int order = 0;
            while (len >= 1024 && order < sizes.Length - 1)
            {
                order++;
                len = len / 1024;
            }
            return $"{len:0.##} {sizes[order]}";
        }
        
        private static string DetectFileFormat(byte[] data)
        {
            if (data == null || data.Length < 4)
            {
                return "未知格式";
            }
            
            // PDF: %PDF
            if (data.Length >= 4 && data[0] == 0x25 && data[1] == 0x50 && data[2] == 0x44 && data[3] == 0x46)
            {
                return "application/pdf (PDF)";
            }
            
            // JPEG: FF D8 FF
            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                return "image/jpeg (JPEG)";
            }
            
            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            {
                return "image/png (PNG)";
            }
            
            // GIF: GIF87a 或 GIF89a
            if (data.Length >= 6 && data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && 
                data[3] == 0x38 && (data[4] == 0x37 || data[4] == 0x39) && data[5] == 0x61)
            {
                return "image/gif (GIF)";
            }
            
            // ZIP/DOCX/XLSX/PPTX: PK (ZIP 格式)
            if (data.Length >= 2 && data[0] == 0x50 && data[1] == 0x4B)
            {
                // 尝试在 ZIP 文件中查找 Office 文档的特征
                // Office 文档通常在 ZIP 中包含 [Content_Types].xml 文件
                try
                {
                    var dataStr = Encoding.ASCII.GetString(data, 0, Math.Min(2048, data.Length));
                    if (dataStr.Contains("[Content_Types].xml"))
                    {
                        // 检查是否是 Word 文档
                        if (dataStr.Contains("word/") || dataStr.Contains("document.xml"))
                        {
                            return "application/vnd.openxmlformats-officedocument.wordprocessingml.document (DOCX)";
                        }
                        // 检查是否是 Excel 文档
                        if (dataStr.Contains("xl/") || dataStr.Contains("worksheets/"))
                        {
                            return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet (XLSX)";
                        }
                        // 检查是否是 PowerPoint 文档
                        if (dataStr.Contains("ppt/") || dataStr.Contains("slides/"))
                        {
                            return "application/vnd.openxmlformats-officedocument.presentationml.presentation (PPTX)";
                        }
                    }
                }
                catch
                {
                    // 忽略解析错误
                }
                return "application/zip (ZIP)";
            }
            
            // TIFF: II* 或 MM*
            if (data.Length >= 4 && ((data[0] == 0x49 && data[1] == 0x49 && data[2] == 0x2A && data[3] == 0x00) ||
                (data[0] == 0x4D && data[1] == 0x4D && data[2] == 0x00 && data[3] == 0x2A)))
            {
                return "image/tiff (TIFF)";
            }
            
            // BMP: BM
            if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D)
            {
                return "image/bmp (BMP)";
            }
            
            // PostScript: %!PS
            if (data.Length >= 4 && data[0] == 0x25 && data[1] == 0x21 && data[2] == 0x50 && data[3] == 0x53)
            {
                return "application/postscript (PS)";
            }
            
            // PCL: ESC E (转义序列)
            if (data.Length >= 2 && data[0] == 0x1B && data[1] == 0x45)
            {
                return "application/vnd.hp-pcl (PCL)";
            }
            
            // 纯文本检测：检查前 512 字节是否都是可打印字符或常见空白字符
            if (data.Length > 0)
            {
                bool isText = true;
                int checkLength = Math.Min(512, data.Length);
                for (int i = 0; i < checkLength; i++)
                {
                    byte b = data[i];
                    // 允许可打印 ASCII 字符、换行符、回车符、制表符
                    if (b < 0x09 || (b > 0x0D && b < 0x20 && b != 0x1B) || b > 0x7E)
                    {
                        // 允许 UTF-8 BOM
                        if (i == 0 && b == 0xEF && data.Length >= 3 && data[1] == 0xBB && data[2] == 0xBF)
                        {
                            i = 2; // 跳过 BOM
                            continue;
                        }
                        isText = false;
                        break;
                    }
                }
                if (isText)
                {
                    return "text/plain (TXT)";
                }
            }
            
            return "application/octet-stream (二进制)";
        }

        private async Task HandleGetPrinterAttributesAsync(HttpListenerRequest rawRequest, HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName)
        {
            // 构建完整的打印机 URI（包含协议、主机、端口和路径）
            // 注意：Windows 可能使用 ipp:// 协议，但实际传输是 http://
            // 我们返回的 URI 应该与请求中的 printer-uri 格式保持一致
            var requestUri = rawRequest.Url;
            var requestedPrinterUri = ExtractAttributeValue(ippRequest, "printer-uri", Encoding.UTF8);
            
            // 如果请求中指定了 printer-uri，使用客户端请求的 URI（保持客户端期望的地址）
            // 注意：不要替换主机，因为客户端可能通过 NAT 或不同的网络接口访问
            string printerUri;
            if (!string.IsNullOrEmpty(requestedPrinterUri))
            {
                // 直接使用客户端请求的 URI，保持客户端期望的地址和协议
                printerUri = requestedPrinterUri;
            }
            else
            {
                // 如果客户端未指定 printer-uri，使用请求的实际地址
                // 默认使用 http://（因为 HttpListener 使用 HTTP）
                printerUri = $"{requestUri.Scheme}://{requestUri.Host}:{requestUri.Port}{requestUri.AbsolutePath}";
            }
            
            // 提取请求的属性列表（如果指定了 requested-attributes）
            var requestedAttributes = ExtractRequestedAttributes(ippRequest);
            
            // 提取请求的 charset 和 language（用于匹配响应）
            var requestedCharset = ExtractAttributeValueRaw(ippRequest, "attributes-charset", Encoding.ASCII) ?? "utf-8";
            var requestedLanguage = ExtractAttributeValue(ippRequest, "attributes-natural-language") ?? "en-us";

            // 计算当前队列中的活动作业数，用于返回 queued-job-count 和 printer-state
            // 活动作业：pending(3)、processing(5)
            var now = DateTime.Now;
            int activeJobCount = 0;
            int? printerStateOverride = null;
            bool hasProcessingHold = IsQueueInProcessingHold(queueName, now);
            if (!string.IsNullOrEmpty(queueName))
            {
                var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                lock (jobList)
                {
                    activeJobCount = jobList.Count(j => j.JobState == 3 || j.JobState == 5);
                    if (!hasProcessingHold)
                    {
                        hasProcessingHold = jobList.Any(j => j.JobState == 5 || j.ProcessingHoldUntil > now);
                    }
                    CleanupCompletedJobs(jobList, now);
                }
                // 如果存在活动作业，则将打印机状态设置为 processing(5)，否则保持 idle(3)
                if (activeJobCount > 0 || hasProcessingHold)
                {
                    printerStateOverride = 5;
                }
            }
            
            var payload = IppResponseWriter.CreatePrinterAttributesResponse(
                ippRequest.RequestId,
                ippRequest.Version,
                printerUri,
                printerName,
                Environment.MachineName,
                requestedAttributes,
                requestedCharset,
                requestedLanguage,
                hasProcessingHold ? Math.Max(activeJobCount, 1) : activeJobCount,
                printerStateOverride);
            
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "application/ipp";
            response.ContentLength64 = payload.Length;
            
            await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }

        private static string ExtractAttributeValue(IppRequest ippRequest, string attributeName, Encoding encoding = null)
        {
            foreach (var attr in ippRequest.Attributes)
            {
                if (string.Equals(attr.Name, attributeName, StringComparison.OrdinalIgnoreCase))
                {
                    if (encoding == null)
                    {
                        var charset = ExtractAttributeValueRaw(ippRequest, "attributes-charset", Encoding.ASCII) ?? "utf-8";
                        encoding = charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                            ? Encoding.UTF8
                            : Encoding.GetEncoding(charset);
                    }

                    // text-with-language（0x35）包含 language + value，需要特殊处理
                    if (attr.Tag == 0x35 && attr.RawValue?.Length > 4)
                    {
                        try
                        {
                            var langLen = (attr.RawValue[0] << 8) + attr.RawValue[1];
                            var textLen = (attr.RawValue[2 + langLen] << 8) + attr.RawValue[3 + langLen];
                            var textOffset = 4 + langLen;
                            if (textOffset + textLen <= attr.RawValue.Length)
                            {
                                return encoding.GetString(attr.RawValue, textOffset, textLen);
                            }
                        }
                        catch
                        {
                            // ignore malformed text-with-language
                        }
                    }

                    try
                    {
                        return encoding.GetString(attr.RawValue);
                    }
                    catch
                    {
                        try
                        {
                            return Encoding.UTF8.GetString(attr.RawValue);
                        }
                        catch
                        {
                            return Encoding.ASCII.GetString(attr.RawValue);
                        }
                    }
                }
            }
            return null;
        }
        
        private static string ExtractAttributeValueRaw(IppRequest ippRequest, string attributeName, Encoding encoding)
        {
            foreach (var attr in ippRequest.Attributes)
            {
                if (string.Equals(attr.Name, attributeName, StringComparison.OrdinalIgnoreCase))
                {
                    return encoding.GetString(attr.RawValue);
                }
            }
            return null;
        }

        private async Task HandleCreateJobAsync(HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName)
        {
            // Create-Job 返回 job-id，Windows 可能使用此方式提交打印任务
            // 简化实现：直接返回成功，job-id = 1
            var payload = IppResponseWriter.CreateCreateJobResponse(ippRequest.RequestId, ippRequest.Version, 1);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "application/ipp";
            response.ContentLength64 = payload.Length;
            await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }

        private async Task HandleGetJobsAsync(HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName, string clientIp)
        {
            Log($"[{clientIp}] 收到 Get-Jobs 请求：队列 '{queueName}'");
            
            // 根据 IPP 规范和 Windows 客户端的行为，Get-Jobs 应该返回：
            // 1. 未完成的作业（pending=3, processing=5）
            // 2. 最近完成的作业（completed=9，但只返回最近60秒内完成的，以便客户端能看到最终状态）
            var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
            List<Ipp.JobInfo> activeJobs;
            lock (jobList)
            {
                var now = DateTime.Now;
                CleanupCompletedJobs(jobList, now);
                
                // 返回未完成的作业（pending=3, processing=5）和最近完成的作业（completed=9，短时间内）
                activeJobs = jobList
                    .Where(j => 
                        j.JobState == 3 || j.JobState == 5 || // pending 和 processing
                        (j.JobState == 9 && j.CompletedTime != DateTime.MaxValue &&
                         (now - j.CompletedTime).TotalSeconds <= CompletedJobVisibleSeconds)) // 最近完成的作业
                    .Select(j => new Ipp.JobInfo { JobId = j.JobId, JobState = j.JobState, JobUri = j.JobUri, JobName = j.JobName })
                    .ToList();
                var jobStates = string.Join(", ", activeJobs.Select(j => $"job-id={j.JobId}, state={j.JobState}"));
                Log($"[{clientIp}] Get-Jobs：队列 '{queueName}' 中有 {activeJobs.Count} 个活动作业（{jobStates}），总作业数={jobList.Count}");
            }
            
            // Get-Jobs 返回未完成的作业列表
            var payload = IppResponseWriter.CreateGetJobsResponse(ippRequest.RequestId, ippRequest.Version, activeJobs);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "application/ipp";
            response.ContentLength64 = payload.Length;
            await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
            response.OutputStream.Close();
            
            Log($"[{clientIp}] 发送 Get-Jobs 响应：包含 {activeJobs.Count} 个活动作业");
        }

        private async Task HandleGetJobAttributesAsync(HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName, string clientIp)
        {
            // 提取 job-id（如果指定）
            var jobIdStr = ExtractAttributeValue(ippRequest, "job-id");
            var jobId = 1; // 默认作业ID
            if (!string.IsNullOrEmpty(jobIdStr) && int.TryParse(jobIdStr, out var parsedJobId))
            {
                jobId = parsedJobId;
            }
            
            Log($"[{clientIp}] 收到 Get-Job-Attributes 请求：队列 '{queueName}', job-id={jobId}");
            
            // 查找作业状态
            var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
            CompletedJob job = null;
            lock (jobList)
            {
                job = jobList.FirstOrDefault(j => j.JobId == jobId);
            }
            
            // 如果找到作业，返回其当前状态；否则返回 completed（兼容旧行为）
            var jobState = job?.JobState ?? 9;
            var jobUri = job?.JobUri;
            var jobName = job?.JobName;
            
            // 记录详细状态信息
            // 根据 IPP 规范：3=pending, 4=pending-held, 5=processing, 6=processing-stopped, 7=canceled, 8=aborted, 9=completed
            var stateName = jobState == 3 ? "pending" : (jobState == 4 ? "pending-held" : (jobState == 5 ? "processing" : (jobState == 6 ? "processing-stopped" : (jobState == 7 ? "canceled" : (jobState == 8 ? "aborted" : (jobState == 9 ? "completed" : "unknown"))))));
            Log($"[{clientIp}] Get-Job-Attributes：job-id={jobId}, job-state={jobState} ({stateName}), job-name={jobName ?? "(未指定)"}");
            
            var payload = IppResponseWriter.CreateGetJobAttributesResponse(ippRequest.RequestId, ippRequest.Version, jobId, jobState, jobUri, jobName);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "application/ipp";
            response.ContentLength64 = payload.Length;
            await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
            response.OutputStream.Close();
            
            Log($"[{clientIp}] 发送 Get-Job-Attributes 响应：job-id={jobId}, job-state={jobState} ({stateName})");
        }

        private async Task HandleSendDocumentAsync(HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName, string clientIp, CancellationToken token)
        {
            // Send-Document 是 Create-Job 后的文档发送
            if (ippRequest.DocumentData != null && ippRequest.DocumentData.Length > 0)
            {
                if (ippRequest.DocumentData.Length > MaxJobSizeBytes)
                {
                    var limitStr = FormatFileSize(MaxJobSizeBytes);
                    Log($"[{clientIp}] 文档发送被拒绝：队列 '{queueName}' -> 打印机 '{printerName}'，文件超过 {limitStr}");
                    await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0409).ConfigureAwait(false);
                    return;
                }
                
                var fileSize = ippRequest.DocumentData.Length;
                var fileSizeStr = FormatFileSize(fileSize);
                var startTime = DateTime.Now;
                
                Log($"[{clientIp}] 收到文档数据：队列 '{queueName}' -> 打印机 '{printerName}'，大小：{fileSizeStr}");
                
                var docName = $"IPP Job {queueName} {DateTime.Now:yyyyMMddHHmmss}";
                
                var queueLock = GetQueueLock(queueName);
                var lockAcquired = false;
                CancellationTokenSource timeoutCts = null;
                try
                {
                    await queueLock.WaitAsync(token).ConfigureAwait(false);
                    lockAcquired = true;
                    
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(PrintJobTimeout);
                    
                    WindowsPrinterDispatcher.SendToPrinter(printerName, ippRequest.DocumentData, docName, timeoutCts.Token);
                    var duration = (DateTime.Now - startTime).TotalSeconds;
                    
                    Log($"[{clientIp}] 文档发送成功：打印机 '{printerName}'，耗时：{duration:F2} 秒");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Log($"[{clientIp}] 文档发送超时：打印机 '{printerName}'");
                    await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0501).ConfigureAwait(false);
                    return;
                }
                finally
                {
                    timeoutCts?.Dispose();
                    if (lockAcquired)
                    {
                        queueLock.Release();
                    }
                }
                
            }
            await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0000).ConfigureAwait(false);
        }

        private async Task HandleCancelJobAsync(HttpListenerResponse response, IppRequest ippRequest, string queueName, string clientIp)
        {
            var jobIdStr = ExtractAttributeValue(ippRequest, "job-id");
            int jobId = -1;
            if (!string.IsNullOrEmpty(jobIdStr))
            {
                int.TryParse(jobIdStr, out jobId);
            }

            if (jobId <= 0)
            {
                Log($"[{clientIp}] Cancel-Job 请求缺少 job-id 或格式不正确，queue='{queueName}'");
                await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0405).ConfigureAwait(false); // client-error-not-found
                return;
            }

            var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
            bool removed = false;
            int previousState = -1;
            lock (jobList)
            {
                var job = jobList.FirstOrDefault(j => j.JobId == jobId);
                if (job != null)
                {
                    previousState = job.JobState;
                    job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                    job.JobState = 7; // canceled
                    job.CompletedTime = DateTime.Now;
                    jobList.Remove(job);
                    removed = true;
                }
            }

            if (removed)
            {
                ExtendQueueProcessingHold(queueName);
                Log($"[{clientIp}] Cancel-Job：已从队列 '{queueName}' 移除 job-id={jobId}，之前状态={previousState}");
                var payload = IppResponseWriter.CreateSimpleOkResponse(ippRequest.RequestId, ippRequest.Version);
                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "application/ipp";
                response.ContentLength64 = payload.Length;
                await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                response.OutputStream.Close();
                return;
            }

            Log($"[{clientIp}] Cancel-Job：未找到 job-id={jobId}，队列 '{queueName}'");
            await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0405).ConfigureAwait(false);
        }

        private static List<string> ExtractRequestedAttributes(IppRequest ippRequest)
        {
            var requested = new List<string>();
            string lastName = null;
            foreach (var attr in ippRequest.Attributes)
            {
                // 检查是否是 requested-attributes 属性
                if (string.Equals(attr.Name, "requested-attributes", StringComparison.OrdinalIgnoreCase))
                {
                    lastName = "requested-attributes";
                    var value = Encoding.ASCII.GetString(attr.RawValue);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        if (string.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
                        {
                            return null; // 返回 null 表示返回所有属性
                        }
                        requested.Add(value);
                    }
                }
                // 多值属性的后续值（name 为空，但前一个属性是 requested-attributes）
                else if (string.IsNullOrEmpty(attr.Name) && lastName == "requested-attributes")
                {
                    var value = Encoding.ASCII.GetString(attr.RawValue);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        requested.Add(value);
                    }
                }
                else
                {
                    lastName = attr.Name; // 更新最后一个属性名
                }
            }
            return requested.Count > 0 ? requested : null;
        }

        private static async Task<byte[]> ReadBodyAsync(Stream input)
        {
            using (var ms = new MemoryStream())
            {
                await input.CopyToAsync(ms).ConfigureAwait(false);
                return ms.ToArray();
            }
        }

        private static async Task WritePlainResponse(HttpListenerResponse response, HttpStatusCode statusCode, string message)
        {
            response.StatusCode = (int)statusCode;
            var buffer = System.Text.Encoding.UTF8.GetBytes(message ?? string.Empty);
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
        }

        private async Task HandleWebTestPrintAsync(HttpListenerResponse response, string printerName, string queueName, CancellationToken token)
        {
            try
            {
                Log($"Web 测试打印：打印机 '{printerName}'（队列 {queueName}）");
                PrintSystemTestPage(printerName);
                await WriteStatusHtmlResponseAsync(response, $"已调用系统测试页命令，正在向 <strong>{WebUtility.HtmlEncode(printerName)}</strong> 发送测试页。").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Web 测试打印失败：{ex.Message}");
                await WriteStatusHtmlResponseAsync(response, $"测试打印失败：{WebUtility.HtmlEncode(ex.Message)}").ConfigureAwait(false);
            }
        }

        private async Task WriteStatusHtmlResponseAsync(HttpListenerResponse response, string message)
        {
            var html = "<!DOCTYPE html><html lang=\"zh-cn\"><head><meta charset=\"utf-8\"/><title>测试打印结果</title></head><body>"
                       + $"<p>{message}</p>"
                       + "<p><a href=\"./\">返回状态页面</a></p>"
                       + "</body></html>";
            var buffer = Encoding.UTF8.GetBytes(html);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
        }

        private void PrintSystemTestPage(string printerName)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "rundll32.exe",
                Arguments = $"printui.dll,PrintUIEntry /k /n \"{printerName}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using (var process = Process.Start(psi))
            {
                process?.WaitForExit(10000);
            }
        }

        private async Task WriteStatusPageAsync(HttpListenerResponse response)
        {
            var html = BuildStatusHtml();
            var buffer = Encoding.UTF8.GetBytes(html);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
        }

        private string BuildStatusHtml()
        {
            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"zh-cn\"><head><meta charset=\"utf-8\"/>");
            sb.Append("<title>IPP Server 状态</title>");
            sb.Append("<style>body{font-family:'Segoe UI',sans-serif;background:#f6f7fb;color:#222;padding:24px;}h1{margin-top:0;}table{border-collapse:collapse;width:100%;margin-bottom:24px;}th,td{border:1px solid #d9dce3;padding:8px;text-align:left;}th{background:#eceef3;}code{background:#eef;padding:2px 4px;border-radius:4px;}ul{padding-left:18px;}section{margin-bottom:32px;}</style>");
            sb.Append("</head><body>");
            sb.Append("<h1>IPP Server 状态</h1>");
            sb.AppendFormat("<p><strong>监听地址：</strong><code>{0}</code></p>", WebUtility.HtmlEncode(_config.BasePrefix));

            sb.Append("<section><h2>已共享的打印机</h2>");
            if (_config.QueueToPrinter.Count == 0)
            {
                sb.Append("<p>当前尚未配置任何队列。请在管理控制台中添加本地打印机。</p>");
            }
            else
            {
                sb.Append("<table><thead><tr><th>队列路径</th><th>目标打印机</th><th>客户端 URI 示例</th><th>操作</th></tr></thead><tbody>");
                foreach (var kvp in _config.QueueToPrinter)
                {
                    var queue = WebUtility.HtmlEncode(kvp.Key);
                    var printer = WebUtility.HtmlEncode(kvp.Value);
                    var sample = $"http://&lt;服务器IP&gt;:端口/printers/{queue}";
                    var testLink = $"{queue}?test=1";
                    sb.AppendFormat("<tr><td><code>{0}</code></td><td>{1}</td><td><code>{2}</code></td><td><a href=\"{3}\">测试打印</a></td></tr>", queue, printer, sample, WebUtility.HtmlEncode(testLink));
                }
                sb.Append("</tbody></table>");
            }
            sb.Append("</section>");

            sb.Append("<section><h2>本机已安装打印机</h2>");
            if (PrinterSettings.InstalledPrinters.Count == 0)
            {
                sb.Append("<p>未检测到任何打印机。</p>");
            }
            else
            {
                sb.Append("<ul>");
                foreach (string printer in PrinterSettings.InstalledPrinters)
                {
                    sb.AppendFormat("<li>{0}</li>", WebUtility.HtmlEncode(printer));
                }
                sb.Append("</ul>");
            }
            sb.Append("</section>");

            sb.Append("<section><h2>客户端连接提示</h2>");
            sb.Append("<ol>");
            sb.Append("<li>在 Windows “添加打印机”向导中选择 <strong>IPP 设备</strong>。</li>");
            sb.Append("<li>输入 URI：<code>http://&lt;服务器IP&gt;:端口/printers/&lt;队列名称&gt;</code>。</li>");
            sb.Append("<li>客户端需安装对应打印机驱动，与服务端保持一致。</li>");
            sb.Append("</ol>");
            sb.Append("</section>");

            sb.Append("<footer><small>IPP Server &copy; ")
              .Append(DateTime.Now.Year)
              .Append("</small></footer></body></html>");
            return sb.ToString();
        }

        private static async Task WriteIppResponseAsync(HttpListenerResponse response, int requestId, ushort version, ushort statusCode)
        {
            var payload = statusCode == 0x0000
                ? IppResponseWriter.CreateSimpleOkResponse(requestId, version)
                : IppResponseWriter.CreateErrorResponse(requestId, statusCode, version);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "application/ipp";
            response.ContentLength64 = payload.Length;
            await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }

        private void ExtendQueueProcessingHold(string queueName)
        {
            if (string.IsNullOrEmpty(queueName))
            {
                return;
            }
            var holdUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
            _queueProcessingHold.AddOrUpdate(queueName, holdUntil, (_, existing) => existing > holdUntil ? existing : holdUntil);
        }

        private bool IsQueueInProcessingHold(string queueName, DateTime now)
        {
            if (string.IsNullOrEmpty(queueName))
            {
                return false;
            }
            if (_queueProcessingHold.TryGetValue(queueName, out var holdUntil))
            {
                if (holdUntil > now)
                {
                    return true;
                }
                _queueProcessingHold.TryRemove(queueName, out _);
            }
            return false;
        }

        private static void CleanupCompletedJobs(List<CompletedJob> jobList, DateTime now)
        {
            jobList.RemoveAll(j =>
                j.JobState == 9 &&
                j.CompletedTime != DateTime.MaxValue &&
                j.ProcessingHoldUntil <= now &&
                (now - j.CompletedTime).TotalSeconds >= CompletedJobRetentionSeconds);
        }

        private static string ExtractQueueName(Uri url)
        {
            if (url == null)
            {
                return string.Empty;
            }

            var segments = url.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            return segments.Length >= 2 ? segments[1] : string.Empty;
        }

        public void Dispose()
        {
            _cts.Cancel();

            try
            {
                _listenerLoop.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }

            try
            {
                _listener.Stop();
            }
            catch
            {
                // 忽略停止时的错误
            }

            // 停止mDNS服务发现
            try
            {
                _mdnsDiscovery?.Stop();
                _mdnsDiscovery?.Dispose();
                _mdnsDiscovery = null;
            }
            catch (Exception ex)
            {
                Log($"停止mDNS服务发现时发生错误：{ex.Message}");
            }

            _listener.Close();
            _cts.Dispose();
            Log("监听已停止。");
        }

        private void Log(string message)
        {
            _logCallback?.Invoke(message);
        }
    }
}

