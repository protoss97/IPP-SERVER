using System;
using System.Collections.Generic;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using IppServer.Host.Configuration;

namespace IppServer.Host.TcpRaw
{
    internal sealed class Tcp9100PrintServer : IDisposable
    {
        private const int BufferSize = 65536;
        private const int ClientTimeoutMilliseconds = 5 * 60 * 1000;
        private const int MaxConcurrentClients = 64;

        /// <summary>收到数据后多久没有新数据就判定作业结束（毫秒）</summary>
        private const int IdleCompleteMilliseconds = 3000;

        /// <summary>熔断：同一客户端在窗口内提交超过该数量即拒绝打印（防重试风暴刷纸）</summary>
        private const int FloodWindowSeconds = 60;
        private const int FloodMaxJobs = 40;

        /// <summary>每台打印机一把串行锁：主机型驱动的并发作业会被静默丢弃</summary>
        private static readonly Dictionary<string, SemaphoreSlim> PrinterPrintLocks =
            new Dictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        private static readonly object FloodLock = new object();
        private static readonly Dictionary<string, List<DateTime>> FloodTimes =
            new Dictionary<string, List<DateTime>>(StringComparer.OrdinalIgnoreCase);
        private const int PrinterDriverXps = 0x00000008;
        private const int ErrorInsufficientBuffer = 122;

        private readonly Action<string> _log;
        private Func<int, string, string, string, long, int> _recordJobCallback; // 记录作业回调：返回 jobId
        private Action<int, int, string> _updateJobStateCallback; // 更新作业状态回调
        private readonly SemaphoreSlim _clientSemaphore = new SemaphoreSlim(MaxConcurrentClients);
        private readonly List<TcpListener> _listeners = new List<TcpListener>();
        private readonly List<Task> _listenerTasks = new List<Task>();
        private readonly Dictionary<int, string> _portToPrinter = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _portToPrintMode = new Dictionary<int, string>();
        private readonly Dictionary<int, CancellationTokenSource> _listenerTokens = new Dictionary<int, CancellationTokenSource>();
        private readonly object _stateLock = new object();

        private bool _isRunning;

        public Tcp9100PrintServer(Action<string> logCallback)
        {
            _log = logCallback ?? (_ => { });
        }
        
        /// <summary>
        /// 设置作业记录回调（由 IppServerHost 通过 MainForm 设置）
        /// </summary>
        public void SetJobCallbacks(
            Func<int, string, string, string, long, int> recordJob,
            Action<int, int, string> updateJobState)
        {
            _recordJobCallback = recordJob;
            _updateJobStateCallback = updateJobState;
        }

        public bool IsRunning
        {
            get
            {
                lock (_stateLock)
                {
                    return _isRunning;
                }
            }
        }

        public IReadOnlyList<TcpPrinterTask> CurrentTasks { get; private set; } = Array.Empty<TcpPrinterTask>();

        public void Start(IEnumerable<TcpPrinterTask> tasks)
        {
            if (tasks == null)
            {
                throw new ArgumentNullException(nameof(tasks));
            }

            lock (_stateLock)
            {
                if (_isRunning)
                {
                    throw new InvalidOperationException("TCP 9100 服务已经在运行。");
                }

                var taskList = tasks
                    .Where(t => !string.IsNullOrWhiteSpace(t.PrinterName))
                    .Select(t => new TcpPrinterTask
                    {
                        PrinterName = t.PrinterName.Trim(),
                        Port = t.Port <= 0 ? 9100 : t.Port,
                        PrintMode = string.IsNullOrWhiteSpace(t.PrintMode) ? "自动" : t.PrintMode.Trim()
                    })
                    .ToList();

                if (taskList.Count == 0)
                {
                    throw new InvalidOperationException("没有可用的 TCP 打印任务。");
                }

                if (taskList.GroupBy(t => t.Port).Any(g => g.Count() > 1))
                {
                    throw new InvalidOperationException("存在端口重复的 TCP 打印任务。");
                }

                try
                {
                    foreach (var task in taskList)
                    {
                        StartListener(task);
                    }
                }
                catch
                {
                    StopAsync().GetAwaiter().GetResult();
                    throw;
                }

                CurrentTasks = taskList;
                _isRunning = true;
                _log("TCP 9100 打印服务已启动。");
            }
        }

        public async Task StopAsync()
        {
            List<Task> runningTasks;
            var hadListeners = false;
            lock (_stateLock)
            {
                if (_listeners.Count == 0 && _listenerTokens.Count == 0)
                {
                    _isRunning = false;
                    return;
                }

                hadListeners = true;
                foreach (var kvp in _listenerTokens.ToList())
                {
                    kvp.Value.Cancel();
                }

                foreach (var listener in _listeners)
                {
                    try
                    {
                        listener.Stop();
                    }
                    catch
                    {
                        // 忽略
                    }
                }

                runningTasks = _listenerTasks.ToList();

                _listeners.Clear();
                _listenerTasks.Clear();
                _listenerTokens.Clear();
                _portToPrinter.Clear();
                _portToPrintMode.Clear();
                CurrentTasks = Array.Empty<TcpPrinterTask>();
                _isRunning = false;
            }

            if (runningTasks != null)
            {
                foreach (var task in runningTasks)
                {
                    try
                    {
                        await task.ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略
                    }
                }
            }

            if (hadListeners)
            {
                _log("TCP 9100 打印服务已停止。");
            }
        }

        public void Dispose()
        {
            StopAsync().GetAwaiter().GetResult();
            _clientSemaphore.Dispose();
        }

        private void StartListener(TcpPrinterTask task)
        {
            var printerName = task.PrinterName;
            var port = task.Port;
            var printMode = task.PrintMode;

            var cts = new CancellationTokenSource();
            // 主机型(GDI)打印机不支持 RAW 9100：客户端端口监视器在作业收尾时会异常关闭连接，
            // 导致客户端永远判定失败并反复重试。这是客户端侧行为，服务端无法修正。
            var kind = Diagnostics.PrinterKindDetector.Detect(printerName);
            if (kind.IsHostBased)
            {
                _log($"[TCP {port}] 打印机 [{printerName}] 是主机型(GDI)打印机，RAW 9100 方式不支持，已跳过监听。原因：{kind.Reason}。请改用 IPP。");
                return;
            }

            var listener = new TcpListener(IPAddress.Any, port);

            try
            {
                listener.Server.ReceiveBufferSize = 256 * 1024;
                listener.Server.SendBufferSize = 256 * 1024;
            }
            catch { }

            listener.Start();

            _listeners.Add(listener);
            _listenerTokens[port] = cts;
            _portToPrinter[port] = printerName;
            _portToPrintMode[port] = printMode;

            _log($"TCP 服务监听端口 {port} -> 打印机 [{printerName}] (模式: {printMode})");

            var taskRunner = Task.Run(() => ServerLoopAsync(listener, port, cts.Token), cts.Token);
            _listenerTasks.Add(taskRunner);
        }

        private async Task ServerLoopAsync(TcpListener listener, int port, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // 单次接受失败绝不能打死监听循环。
                    // 原实现把 try 放在 while 外面：任何一次异常都会让该端口永久停止服务，
                    // 表现为"程序运行一段时间后客户端发什么都不响应，必须重启"。
                    _log($"[TCP {port}] 接受连接失败（已忽略，继续监听）：{ex.Message}");
                    try { await Task.Delay(50, cancellationToken).ConfigureAwait(false); } catch { break; }
                    continue;
                }

                var captured = client;
                _ = Task.Run(async () =>
                {
                    var printerName = _portToPrinter.TryGetValue(port, out var pn) ? pn : string.Empty;
                    var printMode = _portToPrintMode.TryGetValue(port, out var pm) ? pm : "自动";
                    string clientIp = "未知";
                    try { clientIp = ((IPEndPoint)captured.Client.RemoteEndPoint)?.Address?.ToString() ?? "未知"; } catch { }

                    var slotTaken = false;
                    try
                    {
                        captured.ReceiveTimeout = ClientTimeoutMilliseconds;
                        captured.SendTimeout = ClientTimeoutMilliseconds;

                        // IP/MAC地址限制验证
                        try
                        {
                            var settings = Configuration.AppSettingsStore.Load();
                            var restriction = settings?.IpMacRestriction;
                            if (restriction != null && restriction.Enabled)
                            {
                                var clientMac = Configuration.IpMacValidator.GetMacAddressFromIp(clientIp);
                                if (!Configuration.IpMacValidator.IsAllowed(restriction, clientIp, clientMac, out var denyReason))
                                {
                                    _log($"[TCP {port}] 客户端 {clientIp} 访问被拒绝：{denyReason}");
                                    return;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _log($"[TCP {port}] 验证IP/MAC限制时发生错误：{ex.Message}，允许连接继续");
                        }

                        _log($"接收到 TCP 客户端，源: {clientIp}，端口 {port} -> 打印机 [{printerName}] 模式 {printMode}");

                        // 用短超时抢槽位：槽位满时直接关闭本次连接，绝不阻塞监听循环
                        // （原实现无限等待信号量，客户端一旦挂住就会把服务拖死）
                        if (!await _clientSemaphore.WaitAsync(200).ConfigureAwait(false))
                        {
                            _log($"[TCP {port}] 并发连接已达上限 {MaxConcurrentClients}，本次连接被拒绝");
                            return;
                        }

                        slotTaken = true;
                        await HandleClientAsync(captured, printerName, printMode, port, clientIp, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        _log($"处理 TCP 客户端失败：{ex.Message}");
                    }
                    finally
                    {
                        if (slotTaken)
                        {
                            try { _clientSemaphore.Release(); } catch { }
                        }

                        try { captured.Close(); } catch { }
                    }
                }, cancellationToken);
            }
        }

        private async Task HandleClientAsync(TcpClient client, string printerName, string printMode, int port, string clientIp, CancellationToken cancellationToken)
        {
            int jobId = 0;
            byte[] payload = null;

            try
            {
                using (var networkStream = client.GetStream())
                using (var ms = new MemoryStream())
                {
                    var buffer = new byte[BufferSize];

                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        int bytesRead;
                        Task<int> readTask;
                        try
                        {
                            readTask = networkStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            _log($"[TCP {port}] 读取失败（已收 {ms.Length} 字节）：{ex.Message}");
                            break;
                        }

                        // 已收到数据后，长时间没有新数据就认为作业结束。
                        // 不能只依赖 ReceiveTimeout：它不作用于异步读取，客户端挂住会永久占用并发槽位。
                        if (ms.Length > 0)
                        {
                            var delayTask = Task.Delay(IdleCompleteMilliseconds, cancellationToken);
                            var first = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                            if (first != readTask)
                            {
                                _log($"[TCP {port}] 空闲 {IdleCompleteMilliseconds}ms 无新数据，判定作业结束（已收 {ms.Length} 字节）");
                                break;
                            }
                        }

                        try
                        {
                            bytesRead = await readTask.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            // 客户端 RST 时，已收到的字节通常就是完整作业，绝不能丢弃
                            _log($"[TCP {port}] 连接被关闭/重置（已收 {ms.Length} 字节）：{ex.Message}");
                            break;
                        }

                        if (bytesRead <= 0)
                        {
                            break;
                        }

                        ms.Write(buffer, 0, bytesRead);
                    }

                    payload = ms.ToArray();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log($"[TCP {port}] 接收数据异常：{ex.Message}");
            }

            // 关键：先关闭连接，再打印。
            // 客户端端口监视器在连接关闭时就判定作业结束；若等打印完成（1~2 秒）后再关，客户端会超时并重发。
            try { client.Close(); } catch { }

            if (payload == null || payload.Length == 0)
            {
                _log("收到空的打印任务，已忽略。");
                return;
            }

            _log($"[TCP {port}] 接收完成：{payload.Length} 字节（源 {clientIp}）");

            if (IsFlooding(clientIp))
            {
                _log($"[TCP {port}] 熔断：{clientIp} 在 {FloodWindowSeconds}s 内提交超过 {FloodMaxJobs} 个作业，已拒绝打印。");
                return;
            }

            if (!IsPrinterAvailable(printerName))
            {
                _log($"打印机 [{printerName}] 不可用，任务被忽略。");
                return;
            }

            if (_recordJobCallback != null)
            {
                jobId = _recordJobCallback(port, printerName, clientIp, printMode, payload.Length);
            }

            var gate = GetPrinterPrintLock(printerName);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Task.Run(() => PrintBytesToPrinter(payload, printerName, printMode, jobId), cancellationToken).ConfigureAwait(false);
                if (jobId > 0)
                {
                    _updateJobStateCallback?.Invoke(jobId, 9, null); // completed
                }
            }
            catch (Exception ex)
            {
                _log($"打印失败：{ex.Message}");
                if (jobId > 0)
                {
                    _updateJobStateCallback?.Invoke(jobId, 8, ex.Message);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        private static SemaphoreSlim GetPrinterPrintLock(string printerName)
        {
            lock (PrinterPrintLocks)
            {
                SemaphoreSlim gate;
                if (!PrinterPrintLocks.TryGetValue(printerName, out gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    PrinterPrintLocks[printerName] = gate;
                }

                return gate;
            }
        }

        private static bool IsFlooding(string clientIp)
        {
            var now = DateTime.UtcNow;
            lock (FloodLock)
            {
                List<DateTime> times;
                if (!FloodTimes.TryGetValue(clientIp, out times))
                {
                    times = new List<DateTime>();
                    FloodTimes[clientIp] = times;
                }

                times.RemoveAll(t => (now - t).TotalSeconds > FloodWindowSeconds);
                if (times.Count >= FloodMaxJobs)
                {
                    return true;
                }

                times.Add(now);
                return false;
            }
        }

        private static bool IsPrinterAvailable(string printerName)
        {
            try
            {
                var printer = new PrinterSettings
                {
                    PrinterName = printerName
                };
                return printer.IsValid;
            }
            catch
            {
                return false;
            }
        }

        private void PrintBytesToPrinter(byte[] data, string printerName, string printMode, int jobId = 0)
        {
            if (data == null || data.Length == 0)
            {
                _log("没有可打印的数据。");
                if (jobId > 0)
                {
                    _updateJobStateCallback?.Invoke(jobId, 8, "没有可打印的数据");
                }
                return;
            }

            // 决定数据类型：v3 驱动只能 RAW，v4 驱动才支持 XPS_PASS
            string unsupportedReason;
            var dataType = GetPrinterDataType(printerName, printMode, data, out unsupportedReason);
            if (dataType == null)
            {
                _log($"无法打印：{unsupportedReason}");
                if (jobId > 0)
                {
                    _updateJobStateCallback?.Invoke(jobId, 8, unsupportedReason);
                }

                return;
            }

            var docName = jobId > 0 ? $"TCP9100 Job #{jobId}" : $"TCP9100 Job {DateTime.Now:yyyyMMddHHmmss}";
            // 识别载荷格式（仅用于日志诊断，不改变转发行为）
            var payloadInfo = Printing.PayloadInspector.Inspect(data);
            _log($"载荷格式：{payloadInfo.ToLogLine()}，{data.Length} 字节");

            if (payloadInfo.NeedsRendering)
            {
                _log($"提示：客户端发来的是 {payloadInfo.Kind} 原文（客户端未渲染）。若打印机不支持该格式直打，将无法输出；需要服务端渲染请改用 IPP，或在客户端安装对应驱动。");
            }

            _log($"发送打印任务到 [{printerName}]，长度 {data.Length} 字节。模式: {printMode} -> 数据类型: {dataType}");

            // 更新作业状态为打印中
            if (jobId > 0)
            {
                _updateJobStateCallback?.Invoke(jobId, 5, null); // processing
            }

            if (!SendRawDataToPrinter(data, printerName, docName, dataType))
            {
                // 自动模式：换一种数据类型再试一次，用户不需要手动切换模式。
                var retried = false;
                // 只有 v4 驱动才值得换 XPS_PASS 重试；v3 驱动上换类型必然失败，不做无用功
                if (string.Equals(printMode, "自动", StringComparison.OrdinalIgnoreCase)
                    && Printing.PrintDriverInfo.IsV4Driver(printerName))
                {
                    var alternative = string.Equals(dataType, "RAW", StringComparison.OrdinalIgnoreCase) ? "XPS_PASS" : "RAW";
                    _log($"以 {dataType} 发送失败，自动改用 {alternative} 重试");
                    retried = SendRawDataToPrinter(data, printerName, docName, alternative);
                }

                if (!retried)
                {
                    var errorMsg = $"打印机 [{printerName}] 无法完成任务。";
                    _log(errorMsg);
                    if (jobId > 0)
                    {
                        _updateJobStateCallback?.Invoke(jobId, 8, errorMsg);
                    }
                }
            }
        }

        /// <summary>
        /// 决定向 spooler 提交时使用的数据类型。
        ///
        /// 自动模式不再"猜驱动属性"（原实现读 DRIVER_INFO_8 偏移 8，那是 pName 指针的低 32 位，
        /// 得到的是内存地址，模式等于随机），而是按载荷特征判断：
        ///   - XPS 是 ZIP 容器（Open Packaging Conventions），以 "PK" 开头
        ///   - 其余（PCL / PostScript / PJL / ESC-P 等）走 RAW
        /// 若发送失败，PrintBytesToPrinter 会自动换另一种类型重试。
        /// </summary>
        private string GetPrinterDataType(string printerName, string printMode, byte[] data, out string unsupportedReason)
        {
            unsupportedReason = null;

            var isXpsPayload = data != null && data.Length >= 4
                               && data[0] == 0x50 && data[1] == 0x4B;   // ZIP 容器 = XPS
            var isV4Driver = Printing.PrintDriverInfo.IsV4Driver(printerName);

            if (string.Equals(printMode, "XPS", StringComparison.OrdinalIgnoreCase))
            {
                if (!isV4Driver)
                {
                    unsupportedReason = $"打印机 [{printerName}] 的驱动不是 v4 驱动，不支持 XPS_PASS。请把打印模式改为\"自动\"或\"RAW\"。";
                    return null;
                }

                return "XPS_PASS";
            }

            if (string.Equals(printMode, "RAW", StringComparison.OrdinalIgnoreCase))
            {
                return "RAW";
            }

            // 自动模式
            if (isXpsPayload)
            {
                if (isV4Driver)
                {
                    return "XPS_PASS";
                }

                // 客户端发的是 XPS，但服务端驱动是 v3：无法渲染，也不能当 RAW 硬塞给打印机
                unsupportedReason = $"客户端发送的是 XPS 数据，但打印机 [{printerName}] 的驱动不是 v4 驱动，无法渲染。请改用支持 XPS 的驱动，或让客户端使用 RAW（PCL/PS）方式。";
                return null;
            }

            return "RAW";
        }
        private bool SendRawDataToPrinter(byte[] data, string printerName, string docName, string dataType)
        {
            if (data == null || data.Length == 0)
            {
                return false;
            }

            IntPtr hPrinter = IntPtr.Zero;
            var docInfo = new RawPrinterHelper.DOCINFO
            {
                pDocName = docName,
                pDataType = dataType
            };

            try
            {
                if (!RawPrinterHelper.OpenPrinter(printerName.Normalize(), ref hPrinter, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    _log($"打开打印机 [{printerName}] 失败：{error}");
                    return false;
                }

                if (!RawPrinterHelper.StartDocPrinter(hPrinter, 1, docInfo))
                {
                    var error = Marshal.GetLastWin32Error();
                    _log($"开始打印 [{printerName}] 失败：{error}");
                    return false;
                }

                const int chunkSize = 32 * 1024;
                var buffer = new byte[chunkSize];
                var offset = 0;

                while (offset < data.Length)
                {
                    var toCopy = Math.Min(chunkSize, data.Length - offset);
                    Array.Copy(data, offset, buffer, 0, toCopy);

                    if (!RawPrinterHelper.WritePrinter(hPrinter, buffer, toCopy, out var written) || written <= 0)
                    {
                        var error = Marshal.GetLastWin32Error();
                        _log($"向 [{printerName}] 写入数据失败：{error}");
                        return false;
                    }

                    offset += written;
                }

                return true;
            }
            catch (Exception ex)
            {
                _log($"向打印机 [{printerName}] 发送数据失败：{ex.Message}");
                return false;
            }
            finally
            {
                if (hPrinter != IntPtr.Zero)
                {
                    RawPrinterHelper.EndDocPrinter(hPrinter);
                    RawPrinterHelper.ClosePrinter(hPrinter);
                }
            }
        }

        private static class RawPrinterHelper
        {
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
            public class DOCINFO
            {
                [MarshalAs(UnmanagedType.LPStr)] public string pDocName;
                [MarshalAs(UnmanagedType.LPStr)] public string pOutputFile;
                [MarshalAs(UnmanagedType.LPStr)] public string pDataType;
            }

            [DllImport("winspool.Drv", EntryPoint = "OpenPrinterA", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
            public static extern bool OpenPrinter([MarshalAs(UnmanagedType.LPStr)] string szPrinter, ref IntPtr hPrinter, IntPtr pd);

            [DllImport("winspool.Drv", EntryPoint = "ClosePrinter", SetLastError = true, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
            public static extern bool ClosePrinter(IntPtr hPrinter);

            [DllImport("winspool.Drv", EntryPoint = "StartDocPrinterA", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
            public static extern bool StartDocPrinter(IntPtr hPrinter, int level, [In, MarshalAs(UnmanagedType.LPStruct)] DOCINFO di);

            [DllImport("winspool.Drv", EntryPoint = "EndDocPrinter", SetLastError = true, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
            public static extern bool EndDocPrinter(IntPtr hPrinter);

            [DllImport("winspool.Drv", EntryPoint = "WritePrinter", SetLastError = true, ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
            public static extern bool WritePrinter(IntPtr hPrinter, byte[] pBytes, int dwCount, out int dwWritten);
        }

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetPrinterDriver(IntPtr hPrinter, string pEnvironment, int level, IntPtr pDriverInfo, int cbBuf, ref int pcbNeeded);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

        [DllImport("winspool.drv", SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr hPrinter);
    }
}

