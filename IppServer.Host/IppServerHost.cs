using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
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
        private const int CompletedJobVisibleSeconds = 120;   // 保留 2 分钟：客户端约 30 秒轮询一次，够它看到终止状态
        private const int CompletedJobRetentionSeconds = 3600; // 1 hour
        private const long MaxReplayJobSizeBytes = 50L * 1024 * 1024; // 50 MB
        private const int MaxJobsPerQueue = 200;

        /// <summary>同一台打印机允许排队（pending/processing）的作业上限，超过直接返回 busy</summary>
        private const int MaxPendingJobsPerPrinter = 20;

        /// <summary>等待打印机空闲的最长时间，超时返回 server-error-busy 而不是无限等待</summary>
        private static readonly TimeSpan QueueWaitTimeout = TimeSpan.FromSeconds(60);
        private const int ProcessingStateHoldMilliseconds = 0;   // 不再人为保持 processing：写完队列即置 completed，客户端下一次轮询就能清掉作业
        
        private readonly HttpListener _listener = new HttpListener();
        private ServerConfig _config; // 改为可变，支持热更新
        private readonly object _configLock = new object(); // 配置更新锁
        private Configuration.IpMacRestriction _ipMacRestriction; // IP/MAC限制配置
        private readonly object _restrictionLock = new object(); // 限制配置更新锁
        private CancellationTokenSource _cts = new CancellationTokenSource(); // 改为非 readonly，支持重启时替换
        private readonly Action<string> _logCallback;
        private Task _listenerLoop = Task.CompletedTask;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _queueLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        // 作业跟踪：记录最近完成的作业（用于 Get-Jobs 响应）
        private readonly ConcurrentDictionary<string, List<CompletedJob>> _completedJobs = new ConcurrentDictionary<string, List<CompletedJob>>(StringComparer.OrdinalIgnoreCase);
        // 日志存储（用于WEB界面显示）
        private readonly List<LogEntry> _logs = new List<LogEntry>();
        private readonly object _logsLock = new object();
        private const int MaxLogEntries = 1000; // 最多保存1000条日志
        private readonly ConcurrentDictionary<int, CancellationTokenSource> _jobCancellationTokens = new ConcurrentDictionary<int, CancellationTokenSource>();
        private readonly ConcurrentDictionary<int, string> _jobIdToQueue = new ConcurrentDictionary<int, string>();
        private readonly ConcurrentDictionary<string, DateTime> _queueProcessingHold = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        // 端口 80 简易重定向监听（可选）
        private HttpListener _port80Listener;
        private Task _port80ListenerLoop = Task.CompletedTask;
        // mDNS服务发现管理器
        private Discovery.MdnsServiceDiscovery _mdnsDiscovery;
        // 是否启用mDNS发现服务
        private readonly bool _enableMdnsDiscovery;
        // 私有 UDP 发现服务（始终启用）
        private readonly Discovery.PrivateDiscoveryServer _privateDiscovery;
        // 作业缓存目录（用于重打）
        private readonly string _jobCacheDirectory;
        private readonly string _jobHistoryFile;
        public event Action<bool> IppServiceStateChanged;
        private bool _ippServiceEnabled = true;

        /// <summary>服务启动时间（用于自动重启计时）</summary>
        private DateTime _startedAt = DateTime.Now;

        /// <summary>自动重启定时器</summary>
        private System.Threading.Timer _autoRestartTimer;

        /// <summary>软重启进行中标记（1=进行中），避免定时器与手动重启叠加重入</summary>
        private int _softRestarting;
        private readonly object _serviceStateLock = new object();
        private readonly object _jobHistoryLock = new object();
        // Web管理界面
        private WebUI.AdminWebUI _adminWebUI;
                /// <summary>
        /// 获取 AdminWebUI 实例（用于外部配置回调）
        /// </summary>
        public WebUI.AdminWebUI AdminWebUI => _adminWebUI;
        
        // TCP 9100 服务回调（由 MainForm 提供）
        private Func<bool> _getTcpServiceStateCallback;
        private Func<(bool Success, string Message)> _startTcpServiceCallback;
        private Func<(bool Success, string Message)> _stopTcpServiceCallback;
        private Func<List<Configuration.TcpPrinterTask>> _getTcpTasksCallback;
        private Func<Configuration.TcpPrinterTask, (bool Success, string Message)> _addTcpTaskCallback;
        private Func<int, (bool Success, string Message)> _removeTcpTaskCallback;
        private Func<int, Configuration.TcpPrinterTask, (bool Success, string Message)> _updateTcpTaskCallback;
        
        // TCP 作业跟踪（类似 IPP 作业）
        private readonly ConcurrentDictionary<int, TcpJob> _tcpJobs = new ConcurrentDictionary<int, TcpJob>();
        private readonly object _tcpJobsLock = new object();
        private int _nextTcpJobId = 1;
        
        public class TcpJob
        {
            public int JobId { get; set; }
            public int Port { get; set; }
            public string PrinterName { get; set; }
            public string ClientIp { get; set; }
            public string PrintMode { get; set; }
            public long DataSizeBytes { get; set; }
            public int JobState { get; set; } // 3=processing, 9=completed, 8=cancelled, 5=processing
            public string ErrorMessage { get; set; }
            public DateTime CreatedTime { get; set; }
            public DateTime CompletedTime { get; set; }
        }
        
        public class CompletedJob
        {
            public int JobId { get; set; }
            public int JobState { get; set; } = 3; // processing -> completed
            public string JobUri { get; set; }
            public string JobName { get; set; }
            public string UserName { get; set; }
            public string ClientIp { get; set; }
            public string QueueName { get; set; }
            public string PrinterName { get; set; }
            public string DocumentFormat { get; set; }
            public long DocumentSizeBytes { get; set; }
            public int? OrientationRequested { get; set; }
            public int PageCount { get; set; }
            public string PayloadPath { get; set; }
            public bool CanReplay { get; set; }
            public string ErrorMessage { get; set; }
            public DateTime CompletedTime { get; set; }
            public DateTime CreatedTime { get; set; }
            public DateTime ProcessingHoldUntil { get; set; } = DateTime.MinValue;
        }

        [DataContract]
        private class CompletedJobSnapshot
        {
            [DataMember] public int JobId { get; set; }
            [DataMember] public int JobState { get; set; }
            [DataMember] public string JobUri { get; set; }
            [DataMember] public string JobName { get; set; }
            [DataMember] public string UserName { get; set; }
            [DataMember] public string ClientIp { get; set; }
            [DataMember] public string QueueName { get; set; }
            [DataMember] public string PrinterName { get; set; }
            [DataMember] public string DocumentFormat { get; set; }
            [DataMember] public long DocumentSizeBytes { get; set; }
            [DataMember] public int? OrientationRequested { get; set; }
            [DataMember] public int PageCount { get; set; }
            [DataMember] public string PayloadPath { get; set; }
            [DataMember] public bool CanReplay { get; set; }
            [DataMember] public string ErrorMessage { get; set; }
            [DataMember] public DateTime CompletedTime { get; set; }
            [DataMember] public DateTime CreatedTime { get; set; }
        }
        
        private int _nextJobId = 1; // 作业ID计数器

        public IppServerHost(ServerConfig config, Action<string> logCallback = null, bool enableMdnsDiscovery = true)
        {
            _config = config;
            _logCallback = logCallback;
            _enableMdnsDiscovery = enableMdnsDiscovery;
            _listener.Prefixes.Add(config.BasePrefix);
            
            // 加载IP/MAC限制配置
            var settings = Configuration.AppSettingsStore.Load();

            // 应用日志策略（单文件大小 / 保留天数）
            Diagnostics.LogFile.Configure(settings.LogMaxSizeKB, settings.LogRetentionDays);
            lock (_restrictionLock)
            {
                _ipMacRestriction = settings.IpMacRestriction ?? Configuration.IpMacRestriction.CreateDefault();
            }
            
            // 添加根路径监听前缀，以便处理根路径请求并自动跳转到管理界面
            var rootPrefix = BuildRootPrefix(config.BasePrefix);
            if (!string.IsNullOrEmpty(rootPrefix) && rootPrefix != config.BasePrefix)
            {
                _listener.Prefixes.Add(rootPrefix);
            }

            // 作业缓存目录改为公共应用数据目录下：%ProgramData%\IppServer\job-cache
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var appDataDir = Path.Combine(programData, "IppServer");
            _jobCacheDirectory = Path.Combine(appDataDir, "job-cache");
            Directory.CreateDirectory(_jobCacheDirectory);

            _jobHistoryFile = Path.Combine(_jobCacheDirectory, "jobs-history.json");
            CleanupJobCacheDirectory();
            LoadJobHistory();
            
            // 初始化私有 UDP 发现服务，并同步当前配置（始终启用）
            _privateDiscovery = new Discovery.PrivateDiscoveryServer(Log);
            _privateDiscovery.UpdateConfig(_config.BasePrefix, _config.QueueToPrinter, GetTcpTasks());
            
            // 初始化Web管理界面（TCP 回调稍后通过 SetTcpServiceCallbacks 设置）
            _adminWebUI = new WebUI.AdminWebUI(
                _config,
                _listener,
                GetLocalIpAddresses,
                ExtractPortFromPrefix,
                ExtractPathFromPrefix,
                _completedJobs,
                _enableMdnsDiscovery,
                Log,
                ReloadConfig,
                StopJobAsync,
                ReplayJobAsync,
                DeleteJobAsync,
                GetLogs,
                ClearLogs,
                ExportLogs,
                () => IsIppServiceEnabled,
                StartIppService,
                StopIppService,
                RestartIppService,
                () => GetTcpServiceState(),
                () => StartTcpService(),
                () => StopTcpService(),
                () => GetTcpTasks(),
                (task) => AddTcpTask(task),
                (index) => RemoveTcpTask(index),
                (index, task) => UpdateTcpTask(index, task),
                () => GetTcpJobs()); // 传递配置重载回调、作业控制、日志和服务控制
        }
        
        /// <summary>
        /// 更新 AdminWebUI 的 TCP 服务回调（在 SetTcpServiceCallbacks 后调用）
        /// </summary>
        public void UpdateAdminWebUITcpCallbacks()
        {
            if (_adminWebUI != null)
            {
                _adminWebUI.ConfigureTcpServiceCallbacks(
                    () => GetTcpServiceState(),
                    () => StartTcpService(),
                    () => StopTcpService(),
                    () => GetTcpTasks(),
                    (task) => AddTcpTask(task),
                    (index) => RemoveTcpTask(index),
                    (index, task) => UpdateTcpTask(index, task),
                    () => GetTcpJobs());
            }
        }
        
        /// <summary>
        /// 设置 TCP 9100 服务回调（由 MainForm 调用）
        /// </summary>
        public void SetTcpServiceCallbacks(
            Func<bool> getState,
            Func<(bool Success, string Message)> start,
            Func<(bool Success, string Message)> stop,
            Func<List<Configuration.TcpPrinterTask>> getTasks,
            Func<Configuration.TcpPrinterTask, (bool Success, string Message)> addTask,
            Func<int, (bool Success, string Message)> removeTask,
            Func<int, Configuration.TcpPrinterTask, (bool Success, string Message)> updateTask)
        {
            _getTcpServiceStateCallback = getState;
            _startTcpServiceCallback = start;
            _stopTcpServiceCallback = stop;
            _getTcpTasksCallback = getTasks;
            _addTcpTaskCallback = addTask;
            _removeTcpTaskCallback = removeTask;
            _updateTcpTaskCallback = updateTask;
            // 更新 AdminWebUI 的回调
            UpdateAdminWebUITcpCallbacks();
        }
        
        /// <summary>
        /// 记录 TCP 打印作业
        /// </summary>
        public int RecordTcpJob(int port, string printerName, string clientIp, string printMode, long dataSize)
        {
            lock (_tcpJobsLock)
            {
                var jobId = _nextTcpJobId++;
                var job = new TcpJob
                {
                    JobId = jobId,
                    Port = port,
                    PrinterName = printerName,
                    ClientIp = clientIp,
                    PrintMode = printMode,
                    DataSizeBytes = dataSize,
                    JobState = 5, // processing
                    CreatedTime = DateTime.Now
                };
                _tcpJobs[jobId] = job;
                return jobId;
            }
        }
        
        /// <summary>
        /// 更新 TCP 作业状态
        /// </summary>
        public void UpdateTcpJobState(int jobId, int state, string errorMessage = null)
        {
            if (_tcpJobs.TryGetValue(jobId, out var job))
            {
                job.JobState = state;
                if (state == 9 || state == 8) // completed or cancelled
                {
                    job.CompletedTime = DateTime.Now;
                }
                if (!string.IsNullOrEmpty(errorMessage))
                {
                    job.ErrorMessage = errorMessage;
                }
            }
        }
        
        /// <summary>
        /// 获取所有 TCP 作业
        /// </summary>
        public List<TcpJob> GetTcpJobs()
        {
            lock (_tcpJobsLock)
            {
                return _tcpJobs.Values.OrderByDescending(j => j.CreatedTime).ToList();
            }
        }
        
        // TCP 服务回调包装方法
        private bool GetTcpServiceState()
        {
            return _getTcpServiceStateCallback?.Invoke() ?? false;
        }
        
        private (bool Success, string Message) StartTcpService()
        {
            return _startTcpServiceCallback?.Invoke() ?? (false, "TCP 服务回调未设置");
        }
        
        private (bool Success, string Message) StopTcpService()
        {
            return _stopTcpServiceCallback?.Invoke() ?? (false, "TCP 服务回调未设置");
        }
        
        private List<Configuration.TcpPrinterTask> GetTcpTasks()
        {
            return _getTcpTasksCallback?.Invoke() ?? new List<Configuration.TcpPrinterTask>();
        }
        
        private (bool Success, string Message) AddTcpTask(Configuration.TcpPrinterTask task)
        {
            return _addTcpTaskCallback?.Invoke(task) ?? (false, "TCP 服务回调未设置");
        }
        
        private (bool Success, string Message) RemoveTcpTask(int index)
        {
            return _removeTcpTaskCallback?.Invoke(index) ?? (false, "TCP 服务回调未设置");
        }
        
        private (bool Success, string Message) UpdateTcpTask(int index, Configuration.TcpPrinterTask task)
        {
            return _updateTcpTaskCallback?.Invoke(index, task) ?? (false, "TCP 服务回调未设置");
        }

        public bool IsIppServiceEnabled
        {
            get
            {
                lock (_serviceStateLock)
                {
                    return _ippServiceEnabled;
                }
            }
        }

        private void NotifyIppServiceStateChanged(bool state)
        {
            try
            {
                IppServiceStateChanged?.Invoke(state);
            }
            catch
            {
                // 忽略订阅方异常
            }
        }

        /// <summary>
        /// 自动重启：长时间运行后 HttpListener 或打印机驱动可能失联
        /// （日志里出现过 HttpListenerException - 指定的网络名不再可用），
        /// 定期在空闲时重启进程可以恢复。间隔由 ServiceRestartMinutes 配置，0 = 禁用。
        /// </summary>
        /// <summary>读取当前的自动重启间隔（优先配置文件，便于运行中修改即时生效）</summary>
        private int GetRestartMinutes()
        {
            try
            {
                return Configuration.AppSettingsStore.Load().ServiceRestartMinutes;
            }
            catch
            {
                return _config.ServiceRestartMinutes;
            }
        }

        private void StartAutoRestartTimer()
        {
            var minutes = GetRestartMinutes();
            if (minutes <= 0)
            {
                Log("自动重启：已禁用（ServiceRestartMinutes = 0）");
                return;
            }

            _autoRestartTimer = new System.Threading.Timer(
                _ => CheckAutoRestart(),
                null,
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1));

            Log($"自动重启：每 {minutes} 分钟在空闲时重启服务（释放缓存、恢复监听）");
        }

        private void CheckAutoRestart()
        {
            try
            {
                var minutes = GetRestartMinutes();
                if (minutes <= 0)
                {
                    return;
                }

                if ((DateTime.Now - _startedAt).TotalMinutes < minutes)
                {
                    return;
                }

                // 有打印正在进行就先跳过，等下一个周期
                foreach (var entry in _queueLocks)
                {
                    if (entry.Value.CurrentCount == 0)
                    {
                        Log("自动重启：当前有打印作业正在进行，跳过本次重启");
                        return;
                    }
                }

                Log($"自动重启：服务已运行 {minutes} 分钟，开始重启全部服务（HTTP/IPP + mDNS + 私有发现 + TCP 9100），进程不退出");
                _ = Task.Run(() => SoftRestartAsync(minutes));
            }
            catch (Exception ex)
            {
                Log("自动重启失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 服务软重启：只重启 HTTP 监听、mDNS 发现与相关缓存，**进程保持运行**。
        ///
        /// 早期实现是"退出进程再拉起新进程"，一旦新进程因单实例互斥量/权限/启动时序失败，
        /// 程序就彻底停了。软重启不会杀掉进程，失败也可以继续服务。
        /// </summary>
        private async Task SoftRestartAsync(int minutes)
        {
            if (Interlocked.Exchange(ref _softRestarting, 1) == 1)
            {
                Log("自动重启：上一次重启尚未完成，跳过本次");
                return;
            }

            try
            {
                var stopwatch = Stopwatch.StartNew();

                // 记录 TCP 9100 之前是否在运行，重启后按原状态恢复
                var tcpWasRunning = false;
                try
                {
                    tcpWasRunning = _getTcpServiceStateCallback?.Invoke() ?? false;
                }
                catch
                {
                    tcpWasRunning = false;
                }

                // 1) 停止 TCP 9100（如有）
                if (tcpWasRunning)
                {
                    try
                    {
                        var stopResult = _stopTcpServiceCallback?.Invoke();
                        if (stopResult.HasValue && !stopResult.Value.Success)
                        {
                            Log("自动重启：停止 TCP 9100 失败（忽略）：" + stopResult.Value.Message);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("自动重启：停止 TCP 9100 异常（忽略）：" + ex.Message);
                    }
                }

                // 2) 停止私有 UDP 发现服务
                try
                {
                    _privateDiscovery?.Stop();
                }
                catch (Exception ex)
                {
                    Log("自动重启：停止私有发现服务时出错（忽略）：" + ex.Message);
                }

                // 3) 停掉 mDNS 广播（会依次停止子服务）
                try
                {
                    _mdnsDiscovery?.Stop();
                    _mdnsDiscovery?.Dispose();
                    _mdnsDiscovery = null;
                }
                catch (Exception ex)
                {
                    Log("自动重启：停止 mDNS 时出错（忽略）：" + ex.Message);
                }

                // 4) 重启 HTTP 监听（Web 管理 / IPP / 状态页 / 80 端口跳转）
                await RestartListenerAsync().ConfigureAwait(false);

                // 5) 重新启动 mDNS 广播
                if (_enableMdnsDiscovery)
                {
                    try
                    {
                        var localIps = GetLocalIpAddresses();
                        var port = ExtractPortFromPrefix(_config.BasePrefix);
                        var path = ExtractPathFromPrefix(_config.BasePrefix);
                        StartMdnsDiscovery(localIps, port, path);
                    }
                    catch (Exception ex)
                    {
                        Log("自动重启：重新启动 mDNS 时出错（忽略）：" + ex.Message);
                    }
                }

                // 6) 重新启动私有 UDP 发现服务（端口可能尚未完全释放，失败重试一次）
                if (!TryRestartPrivateDiscovery())
                {
                    Log("自动重启：私有发现服务重启失败，已放弃（不影响 HTTP / IPP 主链路）");
                }

                // 7) 重新启动 TCP 9100（端口可能尚未完全释放，失败重试一次）
                if (tcpWasRunning && !TryRestartTcp9100())
                {
                    Log("自动重启：TCP 9100 重启失败，已放弃（可在界面手动启动）");
                }

                // 8) 清理缓存：过期作业缓存文件 + 已完成作业列表裁剪
                try
                {
                    CleanupJobCacheDirectory();
                    TrimCompletedJobsForRestart();
                }
                catch (Exception ex)
                {
                    Log("自动重启：清理缓存时出错（忽略）：" + ex.Message);
                }

                // 9) 回收内存（Pdfium 位图等非托管资源）
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                _startedAt = DateTime.Now;
                stopwatch.Stop();

                Log($"自动重启：服务重启完成，耗时 {stopwatch.Elapsed.TotalSeconds:F1} 秒（HTTP/IPP + mDNS + 私有发现{(tcpWasRunning ? " + TCP 9100" : string.Empty)}，进程未退出，PID {Process.GetCurrentProcess().Id}）");
            }
            catch (Exception ex)
            {
                // 软重启失败不影响进程继续运行；重置计时避免每分钟重试
                _startedAt = DateTime.Now;
                Log("自动重启失败（服务仍在运行）：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _softRestarting, 0);
            }
        }

        /// <summary>重启私有 UDP 发现服务（端口可能未立即释放，最多重试 3 次）</summary>
        private bool TryRestartPrivateDiscovery()
        {
            if (_privateDiscovery == null)
            {
                return false;
            }

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    _privateDiscovery.UpdateConfig(_config.BasePrefix, _config.QueueToPrinter, GetTcpTasks());
                    _privateDiscovery.Start();
                    Log("自动重启：私有发现服务已重启");
                    return true;
                }
                catch (Exception ex)
                {
                    Log($"自动重启：私有发现服务第 {attempt} 次重启失败：{ex.Message}");
                    Thread.Sleep(500);
                }
            }

            return false;
        }

        /// <summary>重启 TCP 9100 服务（端口可能未立即释放，最多重试 3 次）</summary>
        private bool TryRestartTcp9100()
        {
            var startTcp = _startTcpServiceCallback;
            if (startTcp == null)
            {
                return false;
            }

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    var result = startTcp();
                    if (result.Success)
                    {
                        Log("自动重启：TCP 9100 服务已重启");
                        return true;
                    }

                    Log($"自动重启：TCP 9100 第 {attempt} 次重启失败：{result.Message}");
                }
                catch (Exception ex)
                {
                    Log($"自动重启：TCP 9100 第 {attempt} 次重启异常：{ex.Message}");
                }

                Thread.Sleep(700);
            }

            return false;
        }
        /// <summary>软重启时裁剪已完成作业，避免列表无限增长占内存</summary>
        private void TrimCompletedJobsForRestart()
        {
            var removed = 0;
            foreach (var kvp in _completedJobs)
            {
                var list = kvp.Value;
                if (list == null)
                {
                    continue;
                }

                lock (list)
                {
                    // 只保留最近 50 条终态作业（pending/processing 一律保留）
                    var active = list.Where(j => j.JobState == 3 || j.JobState == 4 || j.JobState == 5 || j.JobState == 6).ToList();
                    var finished = list.Where(j => j.JobState != 3 && j.JobState != 4 && j.JobState != 5 && j.JobState != 6)
                                       .OrderByDescending(j => j.CompletedTime != DateTime.MaxValue ? j.CompletedTime : j.CreatedTime)
                                       .Take(50)
                                       .ToList();

                    removed += list.Count - active.Count - finished.Count;
                    list.Clear();
                    list.AddRange(active);
                    list.AddRange(finished);
                }
            }

            if (removed > 0)
            {
                Log($"自动重启：已清理 {removed} 条过期作业记录");
                try
                {
                    PersistJobHistory();
                }
                catch
                {
                    // 忽略持久化失败
                }
            }
        }
        public (bool Success, string Message) StartIppService()
        {
            lock (_serviceStateLock)
            {
                if (_ippServiceEnabled)
                {
                    return (false, "IPP 服务已经处于运行状态。");
                }
                _ippServiceEnabled = true;
            }

            Log("IPP 服务已启动。");
            NotifyIppServiceStateChanged(true);
            return (true, "IPP 服务已启动。");
        }

        public (bool Success, string Message) StopIppService()
        {
            lock (_serviceStateLock)
            {
                if (!_ippServiceEnabled)
                {
                    return (false, "IPP 服务已经处于停止状态。");
                }
                _ippServiceEnabled = false;
            }

            Log("IPP 服务已停止。");
            NotifyIppServiceStateChanged(false);
            return (true, "IPP 服务已停止。");
        }

        public (bool Success, string Message) RestartIppService()
        {
            bool wasRunning;
            lock (_serviceStateLock)
            {
                wasRunning = _ippServiceEnabled;
                _ippServiceEnabled = false;
            }

            Log("IPP 服务正在重启...");
            NotifyIppServiceStateChanged(false);

            Task.Run(async () =>
            {
                try
                {
                    // 真正重启监听与发现服务（不退出进程）
                    await SoftRestartAsync(0).ConfigureAwait(false);
                }
                finally
                {
                    lock (_serviceStateLock)
                    {
                        _ippServiceEnabled = true;
                    }

                    Log("IPP 服务已重启。");
                    NotifyIppServiceStateChanged(true);
                }
            });

            return (true, wasRunning ? "IPP 服务正在重启。" : "IPP 服务已启动。");
        }

        public void Start()
        {
            lock (_serviceStateLock)
            {
                _ippServiceEnabled = false;
            }
            _listener.Start();
            _listenerLoop = Task.Run(ListenLoopAsync);

            _startedAt = DateTime.Now;
            StartAutoRestartTimer();
            
            // 获取本机IP地址
            var localIps = GetLocalIpAddresses();
            var port = ExtractPortFromPrefix(_config.BasePrefix);
            var path = ExtractPathFromPrefix(_config.BasePrefix);
            
            Log("=".PadRight(60, '='));
            Log("Web 管理服务已启动（IPP 服务可通过控制按钮单独启动）");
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
                Log($"监听地址：{GetDisplayBasePrefix() ?? _config.BasePrefix}");
            }
            
            // 如果基础端口不是 80，则尝试在 80 端口上启动一个简易重定向监听，
            // 使客户端可以只输入 IP（http://ip/）即可跳转到实际状态页面。
            if (port != 80)
            {
                TryStartPort80RedirectListener(port, path);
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

                    // 预热打印机类型判定缓存：WMI 查询在 HTTP 监听线程上会失败（实测），
                    // 必须在启动线程先算一次，否则 document-format-supported 会错误声明 PCL/PS。
                    try
                    {
                        var kind = Diagnostics.PrinterKindDetector.DetectCached(kvp.Value);
                        Log($"    打印机类型：{(kind.IsHostBased ? "主机型(GDI)" : "标准打印语言")} —— {kind.Reason}");
                    }
                    catch (Exception ex)
                    {
                        Log($"    打印机类型判定失败：{ex.Message}");
                    }
                }
            }
            else
            {
                Log("警告：当前没有配置任何打印机队列");
            }
            Log("=".PadRight(60, '='));
            
            // 启动mDNS服务发现（如果启用）
            if (_enableMdnsDiscovery)
            {
                // 异步启动mDNS服务发现（避免阻塞UI线程）
                Task.Run(() => StartMdnsDiscovery(localIps, port, path));
            }
            else
            {
                Log("mDNS发现服务已禁用（用户配置）");
            }

            // 启动私有 UDP 发现服务（无需单独开关）
            try
            {
                _privateDiscovery?.Start();
            }
            catch (Exception ex)
            {
                Log($"启动私有发现服务时发生错误：{ex.Message}");
            }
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
                return 631;
            }

            try
            {
                // 优先使用正则表达式直接从字符串中提取端口号（更可靠，不受URI解析影响）
                // 支持格式：http://+:631/printers/ 或 http://192.168.1.1:631/printers/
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
                
                return 631; // 默认值（标准 IPP 端口）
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
                
                return 631;
            }
        }
        
        private static string ExtractPathFromPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return "/printers/";
            }
            
            try
            {
                // 先尝试使用 Uri 解析（适用于标准 URI）
                var uri = new Uri(prefix);
                var path = uri.AbsolutePath;
                // 确保路径以 / 开头和结尾
                if (!path.EndsWith("/", StringComparison.Ordinal))
                {
                    path += "/";
                }
                return path;
            }
            catch
            {
                // 如果 Uri 解析失败（例如包含 + 或 *），使用正则表达式或字符串操作提取路径
                // 格式：http://host:port/path/ 或 http://+:port/path/
                var match = System.Text.RegularExpressions.Regex.Match(prefix, @"https?://[^/]+(/.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var path = match.Groups[1].Value;
                    // 确保路径以 / 开头和结尾
                    if (!path.StartsWith("/", StringComparison.Ordinal))
                    {
                        path = "/" + path;
                    }
                    if (!path.EndsWith("/", StringComparison.Ordinal))
                    {
                        path += "/";
                    }
                    return path;
                }
                
                // 如果都失败了，返回默认值
                return "/printers/";
            }
        }
        
        private static string BuildRootPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return "http://+:631/";
            }
            
            try
            {
                // 提取协议、主机和端口，构建根路径前缀
                // 例如：http://+:631/printers/ -> http://+:631/
                var match = System.Text.RegularExpressions.Regex.Match(prefix, @"^(https?://[^/]+)/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    return match.Groups[1].Value + "/";
                }
                
                // 如果正则表达式失败，尝试使用 Uri 解析
                var uri = new Uri(prefix);
                var scheme = uri.Scheme;
                var host = uri.Host;
                var port = uri.Port;
                
                // 如果原始前缀包含 + 或 *，保持通配符
                if (prefix.Contains("://+") || prefix.Contains("://*"))
                {
                    var wildcard = prefix.Contains("://+") ? "+" : "*";
                    return $"{scheme}://{wildcard}:{port}/";
                }
                
                // 否则使用解析出的主机
                return $"{scheme}://{host}:{port}/";
            }
            catch
            {
                // 如果解析失败，尝试使用正则表达式提取
                try
                {
                    var match = System.Text.RegularExpressions.Regex.Match(prefix, @"^(https?://[^/]+)/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        return match.Groups[1].Value + "/";
                    }
                }
                catch
                {
                    // 忽略
                }
                
                return "http://+:631/";
            }
        }
        
        private static List<string> GetLocalIpAddresses()
        {
            var ips = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    var ipProps = ni.GetIPProperties();
                    foreach (var unicast in ipProps.UnicastAddresses)
                    {
                        var address = unicast.Address;
                        if (address.AddressFamily != AddressFamily.InterNetwork)
                        {
                            continue;
                        }

                        if (IPAddress.IsLoopback(address))
                        {
                            continue;
                        }

                        var text = address.ToString();
                        if (text.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        ips.Add(text);
                    }
                }
            }
            catch
            {
                // ignored
            }

            if (ips.Count == 0)
            {
                try
                {
                    var hostEntry = Dns.GetHostEntry(Dns.GetHostName());
                    foreach (var ip in hostEntry.AddressList)
                    {
                        if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        {
                            ips.Add(ip.ToString());
                        }
                    }
                }
                catch
                {
                    // ignored
                }
            }

            if (ips.Count == 0)
            {
                ips.Add("127.0.0.1");
            }

            return ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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

        /// <summary>
        /// 端口 80 简易重定向监听循环：
        /// 接收到任何请求后，将浏览器重定向到实际 Web 服务的状态页面（配置端口和路径）。
        /// </summary>
        private async Task ListenPort80LoopAsync()
        {
            var token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                HttpListenerContext context = null;

                try
                {
                    context = await _port80Listener.GetContextAsync().ConfigureAwait(false);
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
                    Log($"80 端口监听接受连接失败：{ex.Message}");
                }

                if (context != null)
                {
                    _ = Task.Run(() => HandlePort80RequestAsync(context, token), token);
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken token)
        {
            var request = context.Request;
            var response = context.Response;

            var absolutePath = request.Url.AbsolutePath;
            var path = absolutePath.TrimStart('/');
            var clientIp = request.RemoteEndPoint?.Address?.ToString() ?? "未知";

            try
            {
                // IP/MAC地址限制验证（对所有请求进行验证）
                Configuration.IpMacRestriction restriction;
                lock (_restrictionLock)
                {
                    restriction = _ipMacRestriction;
                }
                
                if (restriction != null && restriction.Enabled)
                {
                    // 尝试获取MAC地址
                    var clientMac = Configuration.IpMacValidator.GetMacAddressFromIp(clientIp);
                    
                    if (!Configuration.IpMacValidator.IsAllowed(restriction, clientIp, clientMac, out var denyReason))
                    {
                        Log($"[{clientIp}] 访问被拒绝：{denyReason}");
                        
                        // 对于GET请求（浏览器访问），返回HTML错误页面
                        if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteAccessDeniedPageAsync(response, denyReason, clientIp).ConfigureAwait(false);
                            return;
                        }
                        // 对于POST请求（IPP请求），直接关闭连接
                        else
                        {
                            response.Close();
                            return;
                        }
                    }
                }

                // 根路径自动跳转到管理界面（优先处理）
                if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) && 
                    (absolutePath == "/" || absolutePath == ""))
                {
                    string rootPath;
                    lock (_configLock)
                    {
                        rootPath = ExtractPathFromPrefix(_config.BasePrefix);
                    }
                    var adminPath = rootPath.TrimEnd('/') + "/admin";
                    response.StatusCode = (int)HttpStatusCode.Redirect;
                    response.RedirectLocation = adminPath;
                    response.Close();
                    return;
                }

                // Web管理API（支持任意HTTP方法）
                // 动态识别API路径：/{prefix}/api/... 或 /api/...
                // 注意：/api/upload/ 是网页上传打印入口，不需要登录，交给下面的处理器
                var isUploadApi = System.Text.RegularExpressions.Regex.IsMatch(path,
                    @"^(?:[^/]+/)?api/upload(?:/|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                if (!isUploadApi &&
                    (path.StartsWith("api/", StringComparison.OrdinalIgnoreCase) ||
                     System.Text.RegularExpressions.Regex.IsMatch(path, @"^[^/]+/api/", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                {
                    await _adminWebUI.HandleApiRequestAsync(request, response, token).ConfigureAwait(false);
                    return;
                }

                // 使用说明：把 README.md 渲染成 HTML 页面（公开页与管理页都链接到这里）
                if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    var helpPath = absolutePath.TrimEnd('/');
                    if (string.Equals(helpPath, "/help", StringComparison.OrdinalIgnoreCase)
                        || helpPath.EndsWith("/help", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteUserGuideAsync(response).ConfigureAwait(false);
                        return;
                    }
                }
                if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    var normalizedPath = path.TrimStart('/').ToLower();
                    
                    // 管理界面路由 - 支持 /{prefix}/admin 和 /admin
                    // 动态识别路径格式：/{prefix}/admin 或 /admin
                    if (normalizedPath == "admin" || normalizedPath == "admin/" ||
                        System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, @"^[^/]+/admin/?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    {
                        await _adminWebUI.WriteAdminPageAsync(request, response).ConfigureAwait(false);
                        return;
                    }
                    
                    // 静态文件处理 - 支持 /webui/logo.png 或 /{prefix}/webui/logo.png
                    if (normalizedPath == "webui/logo.png" || 
                        System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, @"^[^/]+/webui/logo\.png$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    {
                        var logoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WebUI", "logo.png");
                        if (File.Exists(logoPath))
                        {
                            var logoData = await Task.Run(() => File.ReadAllBytes(logoPath)).ConfigureAwait(false);
                            response.StatusCode = (int)HttpStatusCode.OK;
                            response.ContentType = "image/png";
                            response.ContentLength64 = logoData.Length;
                            await response.OutputStream.WriteAsync(logoData, 0, logoData.Length, token).ConfigureAwait(false);
                            return;
                        }
                        else
                        {
                            await WritePlainResponse(response, HttpStatusCode.NotFound, "Logo file not found").ConfigureAwait(false);
                            return;
                        }
                    }

                    
                    // API端点 - 支持 /printers/api/ 和 /api/
                    // 检查是否是队列路径（/printers/queue-name）
                    var queueNameForGet = ExtractQueueName(request.Url);
                    var isTest = string.Equals(request.QueryString["test"], "1", StringComparison.OrdinalIgnoreCase);

                    // 线程安全地获取当前配置
                    ServerConfig currentConfigForTest;
                    lock (_configLock)
                    {
                        currentConfigForTest = _config;
                    }
                    
                    if (isTest && !string.IsNullOrEmpty(queueNameForGet) &&
                        currentConfigForTest.QueueToPrinter.TryGetValue(queueNameForGet, out var printerForTest))
                    {
                        if (!IsIppServiceEnabled)
                        {
                            await WritePlainResponse(response, HttpStatusCode.ServiceUnavailable, "IPP 服务已停止，暂时无法执行测试打印。").ConfigureAwait(false);
                            return;
                        }

                        await HandleWebTestPrintAsync(request, response, printerForTest, queueNameForGet, token).ConfigureAwait(false);
                        return;
                    }

                    // 如果是配置的路径前缀但没有队列名，显示状态页
                    // 从配置中获取路径前缀
                    string configuredPath;
                    lock (_configLock)
                    {
                        configuredPath = ExtractPathFromPrefix(_config.BasePrefix);
                    }
                    if (configuredPath.EndsWith("/"))
                    {
                        configuredPath = configuredPath.TrimEnd('/');
                    }
                    if (absolutePath == configuredPath || absolutePath == configuredPath + "/")
                    {
                        await WriteStatusPageAsync(response).ConfigureAwait(false);
                        return;
                    }

                    // 如果有队列名，显示状态页（兼容旧版）
                    if (!string.IsNullOrEmpty(queueNameForGet))
                    {
                        await WriteStatusPageAsync(response).ConfigureAwait(false);
                        return;
                    }

                    // 其他情况，显示管理界面
                    await _adminWebUI.WriteAdminPageAsync(request, response).ConfigureAwait(false);
                    return;
                }

                // 网页上传打印（手机 / H5 场景）：POST {prefix}api/upload/{queue}
                var uploadPath = path.TrimStart('/').ToLowerInvariant();
                var uploadMatch = System.Text.RegularExpressions.Regex.Match(uploadPath, @"^(?:[^/]+/)?api/upload/([^/]+)/?$");
                if (uploadMatch.Success && string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    var uploadQueue = Uri.UnescapeDataString(uploadMatch.Groups[1].Value);
                    await HandleWebUploadAsync(request, response, uploadQueue, clientIp).ConfigureAwait(false);
                    return;
                }
                if (!string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    await WritePlainResponse(response, HttpStatusCode.MethodNotAllowed, "仅支持 POST 请求。").ConfigureAwait(false);
                    return;
                }

                // 入口日志必须落在读取请求体之前：即使客户端只发请求头不发 body，
                // 或 body 传到一半卡住，日志里也能看到它到底请求了什么。
                var contentLengthHeader = request.ContentLength64 >= 0 ? request.ContentLength64.ToString() : "(无)";
                Log($"[{clientIp}] 收到 HTTP POST：{request.Url} | Content-Type={request.ContentType ?? "(无)"} | Content-Length={contentLengthHeader} | Transfer-Encoding={request.Headers["Transfer-Encoding"] ?? "(无)"} | Expect={request.Headers["Expect"] ?? "(无)"} | UA={request.UserAgent ?? "(无)"}");

                var queueName = ExtractQueueName(request.Url);

                // IPP Everywhere 标准路径 ipp://host:631/ipp/print
                // 手机端"按 IP 地址添加打印机"（华为/荣耀打印服务、Mopria）在拿不到 mDNS 的 rp 时，
                // 会直接猜这个路径；这里把它映射到默认（第一个）队列。
                var requestPathTrimmed = request.Url.AbsolutePath.TrimEnd('/');
                if (string.Equals(requestPathTrimmed, "/ipp/print", StringComparison.OrdinalIgnoreCase)
                    || requestPathTrimmed.EndsWith("/ipp/print", StringComparison.OrdinalIgnoreCase))
                {
                    queueName = "print";
                }
                
                // IP/MAC限制验证已在前面统一处理，这里不再重复验证
                
                var bodyWatch = Stopwatch.StartNew();
                var payload = await ReadBodyAsync(request.InputStream, request.ContentLength64, token).ConfigureAwait(false);
                bodyWatch.Stop();
                if (bodyWatch.ElapsedMilliseconds >= 2000)
                {
                    Log($"[{clientIp}] 请求体读取较慢：{payload.Length:N0} 字节，耗时 {bodyWatch.ElapsedMilliseconds} ms（Content-Length={contentLengthHeader}）");
                }
                var ippRequest = IppRequestParser.Parse(payload);
                ippRequest.UserAgent = request.UserAgent;
                
                // 线程安全地获取当前配置
                ServerConfig currentConfig;
                lock (_configLock)
                {
                    currentConfig = _config;
                }
                
                // /ipp/print 统一映射到默认队列（第一个）
                if (string.Equals(queueName, "print", StringComparison.OrdinalIgnoreCase)
                    && !currentConfig.QueueToPrinter.ContainsKey(queueName))
                {
                    var defaultQueue = currentConfig.QueueToPrinter.Keys.FirstOrDefault();
                    if (!string.IsNullOrEmpty(defaultQueue))
                    {
                        Log($"[{clientIp}] 收到 /ipp/print 请求，映射到默认队列 '{defaultQueue}'");
                        queueName = defaultQueue;
                    }
                }

                if (!currentConfig.QueueToPrinter.TryGetValue(queueName, out var printerName))
                {
                    // 记录详细信息：IPP操作类型、完整URL、当前配置的队列列表
                    // 这通常是因为客户端之前安装了使用旧队列名的打印机，Windows后台轮询导致的
                    var operationName = ippRequest.Operation.ToString();
                    var fullUrl = request.Url.ToString();
                    var availableQueues = string.Join(", ", currentConfig.QueueToPrinter.Keys);
                    if (string.IsNullOrEmpty(availableQueues))
                    {
                        availableQueues = "(无)";
                    }
                    Log($"[{clientIp}] 访问未知队列：{queueName} | IPP操作：{operationName} (0x{(ushort)ippRequest.Operation:X4}) | URL：{fullUrl} | 当前可用队列：{availableQueues}");
                    await WritePlainResponse(response, HttpStatusCode.NotFound, $"未知的打印队列：{queueName}").ConfigureAwait(false);
                    return;
                }

                if (!IsIppServiceEnabled)
                {
                    Log($"[{clientIp}] 请求被拒绝：IPP 服务已停止");
                    await WritePlainResponse(response, HttpStatusCode.ServiceUnavailable, "IPP 服务已停止，暂时无法处理打印请求。").ConfigureAwait(false);
                    return;
                }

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
                        await HandleCreateJobAsync(response, ippRequest, printerName, queueName, clientIp).ConfigureAwait(false);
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
                Log($"[{clientIp}] 请求解析失败：{ex.Message}");
                await WritePlainResponse(response, HttpStatusCode.BadRequest, ex.Message).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                Log($"[{clientIp}] 读取请求体超时：{ex.Message}");
                try
                {
                    await WritePlainResponse(response, (HttpStatusCode)408, "读取请求体超时。").ConfigureAwait(false);
                }
                catch
                {
                    // 忽略响应写入错误
                }
            }
            catch (OperationCanceledException)
            {
                Log($"[{clientIp}] 打印任务被取消");
                await WritePlainResponse(response, HttpStatusCode.ServiceUnavailable, "打印任务已取消。").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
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

        /// <summary>
        /// 处理来自 80 端口的 HTTP 请求，将其重定向到实际 Web 服务的状态页面。
        /// </summary>
        private async Task HandlePort80RequestAsync(HttpListenerContext context, CancellationToken token)
        {
            var request = context.Request;
            var response = context.Response;

            try
            {
                string basePrefix;
                lock (_configLock)
                {
                    basePrefix = _config.BasePrefix;
                }

                // 解析目标端口和路径
                var targetPort = ExtractPortFromPrefix(basePrefix);
                var targetPath = ExtractPathFromPrefix(basePrefix);
                if (!targetPath.StartsWith("/"))
                {
                    targetPath = "/" + targetPath;
                }
                // 状态页为配置路径本身（例如 /ipp/ 或 /printers/），不附加队列名
                var uriBuilder = new UriBuilder
                {
                    Scheme = Uri.UriSchemeHttp,
                    Host = request.Url.Host,
                    Port = targetPort,
                    Path = targetPath.TrimEnd('/'),
                };

                var targetUrl = uriBuilder.Uri.ToString();

                response.StatusCode = (int)HttpStatusCode.Redirect;
                response.RedirectLocation = targetUrl;
                response.Close();
            }
            catch (Exception ex)
            {
                Log($"80 端口重定向处理失败：{ex.Message}");
                try
                {
                    await WritePlainResponse(response, HttpStatusCode.InternalServerError, $"80 端口重定向失败：{ex.Message}").ConfigureAwait(false);
                }
                catch
                {
                    // 忽略写入响应失败
                }
            }
        }

        /// <summary>
        /// 尝试在 80 端口上启动一个简易重定向监听。
        /// 如果端口被占用或权限不足，则记录日志但不抛出异常。
        /// </summary>
        /// <param name="targetPort">实际 Web 服务端口</param>
        /// <param name="targetPath">实际 Web 服务路径前缀</param>
        private void TryStartPort80RedirectListener(int targetPort, string targetPath)
        {
            // 避免重复启动
            if (_port80Listener != null && _port80Listener.IsListening)
            {
                return;
            }

            try
            {
                _port80Listener = new HttpListener();
                _port80Listener.Prefixes.Add("http://*:80/");
                _port80Listener.Start();
                _port80ListenerLoop = Task.Run(ListenPort80LoopAsync);

                Log($"已在 80 端口启动 HTTP 重定向服务，访问 http://<IP>/ 将自动跳转到 http://<IP>:{targetPort}{targetPath}");
            }
            catch (HttpListenerException ex)
            {
                Log($"80 端口监听失败（可能已被占用或权限不足），不启用 80 端口自动跳转：{ex.Message}");
                _port80Listener = null;
            }
            catch (Exception ex)
            {
                Log($"80 端口监听失败，不启用 80 端口自动跳转：{ex.Message}");
                _port80Listener = null;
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

            var jobName = ExtractAttributeValue(ippRequest, "job-name");
            var userName = ExtractAttributeValue(ippRequest, "requesting-user-name") ?? "未知用户";
            var fileSize = ippRequest.DocumentData.Length;
            var fileSizeStr = FormatFileSize(fileSize);

            // 提取文档信息
            var docFormat = ExtractAttributeValue(ippRequest, "document-format");
            if (string.IsNullOrEmpty(docFormat) || docFormat == "application/octet-stream")
            {
                docFormat = DetectFileFormat(ippRequest.DocumentData, jobName);
            }

            // 作业方向：orientation-requested 是 IPP enum（0x23），按 4 字节大端整数解析
            var orientationRequested = ExtractOrientationRequested(ippRequest);
            
            // 记录打印任务信息（谁、哪台机器、什么系统、打了什么）
            Log($"[{clientIp}] ===== 收到打印作业 =====");
            Log($"[{clientIp}]   客户端：{Diagnostics.ClientInfo.Describe(clientIp, ippRequest.UserAgent)}");
            Log($"[{clientIp}]   用户：{userName ?? "(未指定)"}");
            Log($"[{clientIp}]   文档：{jobName ?? "(未指定)"}（{fileSizeStr}，{fileSize:N0} 字节）");
            Log($"[{clientIp}]   目标：队列 '{queueName}' → 打印机 '{printerName}'");
            Log($"[{clientIp}]   方向：{DescribeOrientation(orientationRequested)}");
            Log($"[{clientIp}]   源文档：{docFormat}（客户端声明或按文件名推断；实际传输格式见下方载荷识别）");
            var payloadInfo = Printing.PayloadInspector.Inspect(ippRequest.DocumentData);
            Log($"[{clientIp}]   载荷识别：{payloadInfo.ToLogLine()}");
            if (payloadInfo.NeedsRendering)
            {
                Log(payloadInfo.Kind == "PDF"
                    ? $"[{clientIp}]   PDF 将由服务端渲染后打印（客户端无需安装驱动）"
                    : $"[{clientIp}]   警告：客户端发送的是 {payloadInfo.Kind} 原文，当前仅 PDF 支持服务端渲染，该格式可能无法输出。");
            }

            var queueLock = GetPrinterLock(printerName);
            var lockAcquired = false;
            CancellationTokenSource timeoutCts = null;
            try
            {
                var docName = $"IPP Job {queueName} {DateTime.Now:yyyyMMddHHmmss}";

                // ---- 1) 队列深度保护 ----
                var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                int pendingCount;
                lock (jobList)
                {
                    pendingCount = jobList.Count(j => j.JobState == 3 || j.JobState == 5);
                }

                if (pendingCount >= MaxPendingJobsPerPrinter)
                {
                    Log($"[{clientIp}] 队列已满：打印机 '{printerName}' 当前排队 {pendingCount} 个作业（上限 {MaxPendingJobsPerPrinter}），拒绝新作业");
                    await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0507).ConfigureAwait(false);
                    return;
                }

                // ---- 2) 先创建作业（pending），排队期间客户端也能查到 ----
                var jobId = System.Threading.Interlocked.Increment(ref _nextJobId);
                var job = new CompletedJob
                {
                    JobId = jobId,
                    JobState = 3, // pending：排队中
                    JobUri = printerUri.TrimEnd('/') + $"/{jobId}",
                    JobName = jobName ?? "(未指定)",
                    UserName = userName,
                    ClientIp = clientIp,
                    QueueName = queueName,
                    PrinterName = printerName,
                    DocumentFormat = docFormat,
                    DocumentSizeBytes = fileSize,
                    OrientationRequested = orientationRequested,
                    CreatedTime = DateTime.Now,
                    CompletedTime = DateTime.MaxValue,
                    ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds),
                    ErrorMessage = string.Empty
                };

                var payloadPath = TryPersistJobPayload(jobId, ippRequest.DocumentData);
                if (!string.IsNullOrEmpty(payloadPath))
                {
                    job.PayloadPath = payloadPath;
                    job.CanReplay = true;
                }

                var jobListChanged = false;
                lock (jobList)
                {
                    jobList.Add(job);
                    jobListChanged = true;
                    jobListChanged |= CleanupCompletedJobs(jobList, DateTime.Now);
                    Log($"[{clientIp}] 创建打印作业：job-id={jobId}, 状态=pending（排队中）, 队列 '{queueName}'");
                }

                if (jobListChanged)
                {
                    PersistJobHistory();
                }

                _jobIdToQueue[jobId] = queueName;

                // ---- 3) 等待打印机空闲（带超时） ----
                var waitedStart = DateTime.Now;
                var acquired = await queueLock.WaitAsync(QueueWaitTimeout, token).ConfigureAwait(false);
                if (!acquired)
                {
                    var waited = (DateTime.Now - waitedStart).TotalSeconds;
                    Log($"[{clientIp}] 队列繁忙：job-id={jobId} 等待打印机 '{printerName}' 超过 {QueueWaitTimeout.TotalSeconds:F0} 秒（实际 {waited:F1} 秒），已拒绝");
                    lock (jobList)
                    {
                        job.JobState = 8; // aborted
                        job.CompletedTime = DateTime.Now;
                        job.ErrorMessage = "队列繁忙，等待超时";
                    }
                    PersistJobHistory();
                    await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0507).ConfigureAwait(false);
                    return;
                }

                lockAcquired = true;

                timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(PrintJobTimeout);

                lock (jobList)
                {
                    job.JobState = 5; // processing
                }
                _jobCancellationTokens[jobId] = timeoutCts;
                ExtendQueueProcessingHold(queueName);

                var waitedSeconds = (DateTime.Now - waitedStart).TotalSeconds;
                if (waitedSeconds > 1)
                {
                    Log($"[{clientIp}] job-id={jobId} 排队等待 {waitedSeconds:F1} 秒后开始打印");
                }

                // Print-Job 响应返回 completed(9)：Windows 的 inetpp 端口监视器把 Print-Job 响应
                // 当作作业最终结果，返回 processing 会让它一直等"后续完成通知"。
                var payload = IppResponseWriter.CreatePrintJobResponse(ippRequest.RequestId, ippRequest.Version, jobId, 9, printerUri, jobName, "job-completed-successfully");
                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "application/ipp";
                response.ContentLength64 = payload.Length;
                await response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
                response.OutputStream.Close();

                Log($"[{clientIp}] 发送 Print-Job 响应：状态码=0x0000, job-id={jobId}, job-state=processing, 大小={payload.Length} 字节");

                // 异步执行打印（不阻塞响应）
                StartPrintWorker(job, ippRequest.DocumentData, printerName, docName, queueName, clientIp, queueLock, true, timeoutCts, jobList);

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
        
        /// <summary>
        /// 取打印机级别的串行锁。
        /// 注意：必须按"打印机"而不是"队列"加锁 —— 多个队列可能指向同一台打印机，
        /// 按队列加锁会让它们同时向同一台打印机提交作业。
        /// </summary>
        private SemaphoreSlim GetPrinterLock(string printerName)
        {
            var key = string.IsNullOrWhiteSpace(printerName) ? string.Empty : printerName;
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
        
        private static string DetectFileFormat(byte[] data, string jobName)
        {
            if (data != null && data.Length >= 4)
            {
                if (data.Length >= 4 && data[0] == 0x25 && data[1] == 0x50 && data[2] == 0x44 && data[3] == 0x46)
                {
                    return "PDF";
                }
                
                if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
                {
                    return "JPEG";
                }
                
                if (data.Length >= 8 &&
                    data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
                    data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
                {
                    return "PNG";
                }
                
                if (data.Length >= 6 &&
                    data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 &&
                    data[3] == 0x38 && (data[4] == 0x37 || data[4] == 0x39) && data[5] == 0x61)
                {
                    return "GIF";
                }
                
                if (data.Length >= 2 && data[0] == 0x50 && data[1] == 0x4B)
                {
                    try
                    {
                        var dataStr = Encoding.ASCII.GetString(data, 0, Math.Min(2048, data.Length));
                        if (dataStr.Contains("[Content_Types].xml"))
                        {
                            if (dataStr.Contains("word/") || dataStr.Contains("document.xml"))
                            {
                                return "DOCX";
                            }
                            if (dataStr.Contains("xl/") || dataStr.Contains("worksheets/"))
                            {
                                return "XLSX";
                            }
                            if (dataStr.Contains("ppt/") || dataStr.Contains("slides/"))
                            {
                                return "PPTX";
                            }
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                    return "ZIP";
                }
                
                if (data.Length >= 4 &&
                    ((data[0] == 0x49 && data[1] == 0x49 && data[2] == 0x2A && data[3] == 0x00) ||
                     (data[0] == 0x4D && data[1] == 0x4D && data[2] == 0x00 && data[3] == 0x2A)))
                {
                    return "TIFF";
                }
                
                if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D)
                {
                    return "BMP";
                }
                
                if (data.Length >= 4 && data[0] == 0x25 && data[1] == 0x21 && data[2] == 0x50 && data[3] == 0x53)
                {
                    return "PostScript";
                }
                
                if (data.Length >= 2 && data[0] == 0x1B && data[1] == 0x45)
                {
                    return "PCL";
                }
                
                if (IsPlainText(data))
                {
                    return "TXT";
                }
            }
            
            if (!string.IsNullOrWhiteSpace(jobName))
            {
                var ext = Path.GetExtension(jobName);
                if (!string.IsNullOrWhiteSpace(ext))
                {
                    return ext.TrimStart('.').ToUpperInvariant();
                }
            }
            
            return "二进制";
        }

        private static bool IsPlainText(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return false;
            }
            
            bool isText = true;
            int checkLength = Math.Min(512, data.Length);
            for (int i = 0; i < checkLength; i++)
            {
                byte b = data[i];
                if (b < 0x09 || (b > 0x0D && b < 0x20 && b != 0x1B) || b > 0x7E)
                {
                    if (i == 0 && b == 0xEF && data.Length >= 3 && data[1] == 0xBB && data[2] == 0xBF)
                    {
                        i = 2;
                        continue;
                    }
                    isText = false;
                    break;
                }
            }
            return isText;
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

            // 记录客户端到底查了哪些属性（排查 Windows IPP 类驱动"查完属性不提交作业"的关键线索）
            var gaClientIp = rawRequest.RemoteEndPoint?.Address?.ToString() ?? "未知";
            Log($"[{gaClientIp}] Get-Printer-Attributes 详情：URL={rawRequest.Url} | printer-uri={requestedPrinterUri ?? "(未指定)"} | requested-attributes={(requestedAttributes == null ? "(未指定或all)" : string.Join(",", requestedAttributes))} | charset={requestedCharset} | language={requestedLanguage} | UA={rawRequest.UserAgent ?? "(无)"}");

            // 计算当前队列中的活动作业数，用于返回 queued-job-count 和 printer-state
            // 活动作业：pending(3)、processing(5)
            var now = DateTime.Now;
            int activeJobCount = 0;
            int? printerStateOverride = null;
            string printerStateReasons = null;
            bool hasProcessingHold = IsQueueInProcessingHold(queueName, now);
            if (!string.IsNullOrEmpty(queueName))
            {
                var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                var removedByCleanup = false;
                lock (jobList)
                {
                    activeJobCount = jobList.Count(j => j.JobState == 3 || j.JobState == 5);
                    if (!hasProcessingHold)
                    {
                        hasProcessingHold = jobList.Any(j => j.JobState == 5 || j.ProcessingHoldUntil > now);
                    }
                    removedByCleanup = CleanupCompletedJobs(jobList, now);
                }
                if (removedByCleanup)
                {
                    PersistJobHistory();
                }
                // 有活动作业时上报 processing(4)（之前误用了 5=stopped）。
                // 注意：printer-state-reasons 必须是 "none" —— job-printing 不是标准取值，
                // 而客户端（麒麟/UOS 打印面板）会把任何非 none 的原因显示成"打印机异常"警告。
                // 正常的打印中状态由 printer-state=4 本身表达，不需要额外 reason。
                if (activeJobCount > 0 || hasProcessingHold)
                {
                    printerStateOverride = 4;
                    printerStateReasons = "none";
                }
            }

            // 打印机自身故障优先级最高：缺纸/卡纸/脱机/门开 → stopped(5) + 具体原因
            try
            {
                var statusSnapshot = Diagnostics.PrinterStatusProvider.Get(printerName);
                if (statusSnapshot.State == 5)
                {
                    printerStateOverride = 5;
                    printerStateReasons = statusSnapshot.ReasonsText;
                }
            }
            catch
            {
                // 状态查询失败不影响属性返回
            }

            // 按打印机实际能力（彩色/双面/纸张/分辨率）声明属性
            var capabilities = Diagnostics.PrinterCapabilityProvider.Get(printerName);

            var reportedAttributes = new List<string>();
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
                printerStateOverride,
                capabilities,
                printerStateReasons,
                reportedAttributes);

            Log($"[{gaClientIp}] Get-Printer-Attributes 响应：状态码=0x0000，大小={payload.Length} 字节，返回属性({reportedAttributes.Count})={string.Join(",", reportedAttributes)}");
            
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
                    // 整数属性（0x21）：值为 4 字节大端整数。
                    // 不能当字符串解码——否则 job-id=42 会变成 "   *" 这种乱码，
                    // 导致 Cancel-Job / Get-Job-Attributes 全部找不到作业（实测踩坑）。
                    // 枚举属性（0x23，如 orientation-requested/print-quality）同样是大端 4 字节整数。
                    if ((attr.Tag == 0x21 || attr.Tag == 0x23) && attr.RawValue != null && attr.RawValue.Length == 4)
                    {
                        var intValue = (attr.RawValue[0] << 24) | (attr.RawValue[1] << 16) | (attr.RawValue[2] << 8) | attr.RawValue[3];
                        return intValue.ToString();
                    }

                    // 布尔属性（0x22）：值为 1 字节
                    if (attr.Tag == 0x22 && attr.RawValue != null && attr.RawValue.Length == 1)
                    {
                        return (attr.RawValue[0] != 0).ToString();
                    }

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
        
        /// <summary>从作业请求中解析 job-id：优先 job-id，其次从 job-uri 末尾取数字。</summary>
        private static int ResolveJobIdFromRequest(IppRequest ippRequest)
        {
            var jobIdStr = ExtractAttributeValue(ippRequest, "job-id");
            int jobId;
            if (!string.IsNullOrEmpty(jobIdStr) && int.TryParse(jobIdStr.Trim(), out jobId) && jobId > 0)
            {
                return jobId;
            }

            var jobUri = ExtractAttributeValue(ippRequest, "job-uri");
            if (!string.IsNullOrEmpty(jobUri))
            {
                var trimmed = jobUri.Trim().TrimEnd('/');
                var slash = trimmed.LastIndexOf('/');
                if (slash >= 0 && int.TryParse(trimmed.Substring(slash + 1), out jobId) && jobId > 0)
                {
                    return jobId;
                }
            }

            return -1;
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

        /// <summary>
        /// 读取 IPP 整数/枚举属性（type=integer 0x21 或 type=enum 0x23，均为 4 字节大端）。
        /// 现有的 ExtractAttributeValue 会按文本解码，不能用于 orientation-requested。
        /// </summary>
        private static int? ExtractIntAttribute(IppRequest ippRequest, string attributeName)
        {
            foreach (var attr in ippRequest.Attributes)
            {
                if (!string.Equals(attr.Name, attributeName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (attr.RawValue == null)
                {
                    return null;
                }

                if ((attr.Tag == 0x21 || attr.Tag == 0x23) && attr.RawValue.Length == 4)
                {
                    return (attr.RawValue[0] << 24) | (attr.RawValue[1] << 16) | (attr.RawValue[2] << 8) | attr.RawValue[3];
                }

                // 容错：个别客户端把 enum 编成 1 字节
                if ((attr.Tag == 0x21 || attr.Tag == 0x23) && attr.RawValue.Length == 1)
                {
                    return attr.RawValue[0];
                }
            }

            return null;
        }

        /// <summary>解析作业的 orientation-requested；未携带或超出 3..6 时返回 null（跟随页面方向）。</summary>
        private static int? ExtractOrientationRequested(IppRequest ippRequest)
        {
            var value = ExtractIntAttribute(ippRequest, "orientation-requested");
            return value.HasValue && PrintOrientation.IsSupported(value) ? value : (int?)null;
        }

        private static string DescribeOrientation(int? orientationRequested)
        {
            return orientationRequested.HasValue
                ? string.Format("{0}（orientation-requested={1}）", PrintOrientation.Describe(orientationRequested), orientationRequested.Value)
                : "跟随页面方向（未携带 orientation-requested）";
        }

        private async Task HandleCreateJobAsync(HttpListenerResponse response, IppRequest ippRequest, string printerName, string queueName, string clientIp)
        {
            var jobName = ExtractAttributeValue(ippRequest, "job-name") ?? "(未指定)";
            var userName = ExtractAttributeValue(ippRequest, "requesting-user-name") ?? "未知用户";
            var orientationRequested = ExtractOrientationRequested(ippRequest);
            var jobId = System.Threading.Interlocked.Increment(ref _nextJobId);
            var printerUriForJob = BuildPrinterUri(queueName);

            var job = new CompletedJob
            {
                JobId = jobId,
                JobState = 3,   // pending：等待 Send-Document
                JobUri = printerUriForJob.TrimEnd('/') + "/" + jobId,
                JobName = jobName,
                UserName = userName,
                ClientIp = clientIp,   // 后台队列需要显示发起打印的客户端 IP
                QueueName = queueName,
                PrinterName = printerName,
                OrientationRequested = orientationRequested,
                CreatedTime = DateTime.Now,
                CompletedTime = DateTime.MaxValue,
                ErrorMessage = string.Empty
            };

            var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
            lock (jobList)
            {
                jobList.Add(job);
                CleanupCompletedJobs(jobList, DateTime.Now);
            }

            _jobIdToQueue[jobId] = queueName;
            PersistJobHistory();
            Log($"[{clientIp}] Create-Job：已创建 job-id={jobId}（队列 '{queueName}'，作业名 '{jobName}'，方向：{DescribeOrientation(orientationRequested)}），等待文档");

            var payload = IppResponseWriter.CreateCreateJobResponse(ippRequest.RequestId, ippRequest.Version, jobId, printerUriForJob);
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
            var removedByCleanup = false;
            lock (jobList)
            {
                var now = DateTime.Now;
                removedByCleanup = CleanupCompletedJobs(jobList, now);
                
                // 按 RFC 8011：Get-Jobs 默认（which-jobs=not-completed）只返回**未完成**的作业。
                // 之前把 120 秒内完成的作业也返回，导致客户端一直认为"服务端作业还在"，
                // 本地作业要等保留期结束才消失（实测 1~2 分钟）。
                activeJobs = jobList
                    .Where(j => j.JobState == 3 || j.JobState == 4 || j.JobState == 5 || j.JobState == 6)
                    .Select(j => new Ipp.JobInfo { JobId = j.JobId, JobState = j.JobState, JobUri = j.JobUri, JobName = j.JobName })
                    .ToList();
                var jobStates = string.Join(", ", activeJobs.Select(j => $"job-id={j.JobId}, state={j.JobState}"));
                Log($"[{clientIp}] Get-Jobs：队列 '{queueName}' 中有 {activeJobs.Count} 个活动作业（{jobStates}），总作业数={jobList.Count}");
            }
            if (removedByCleanup)
            {
                PersistJobHistory();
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
            // 提取 job-id / job-uri（Windows 可能只带 job-uri）
            var jobId = ResolveJobIdFromRequest(ippRequest);
            if (jobId <= 0)
            {
                jobId = 1; // 原有默认行为
            }
            
            Log($"[{clientIp}] 收到 Get-Job-Attributes 请求：队列 '{queueName}', job-id={jobId}");
            
            // 查找作业状态
            var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
            CompletedJob job = null;
            lock (jobList)
            {
                job = jobList.FirstOrDefault(j => j.JobId == jobId);
            }
            
            // 作业从未存在（id 大于已分配的最大值）→ 按 RFC 8011 返回 client-error-not-found(0x0406)
            if (job == null && jobId > _nextJobId)
            {
                Log($"[{clientIp}] Get-Job-Attributes：job-id={jobId} 不存在（当前最大 job-id={_nextJobId}），返回 not-found");
                await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0406).ConfigureAwait(false);
                return;
            }

            // 找到作业返回其状态；作业已存在但被清理时仍返回 completed，
            // 避免客户端轮询一个刚被剪枝的作业时报错（兼容既有行为）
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
            // Send-Document 按 RFC 8011 用 job-uri 定位作业，job-id 可选（Windows 客户端可能只带 job-uri）
            var sendJobId = ResolveJobIdFromRequest(ippRequest);
            string sendJobName = null;
            // orientation-requested 规范上随 Create-Job 提交（作业模板属性）；
            // 若 Create-Job 没带，才用 Send-Document 携带的值兜底。
            var requestedOrientation = ExtractOrientationRequested(ippRequest);
            int? resolvedOrientation = requestedOrientation;
            if (sendJobId > 0)
            {
                var trackedJobs = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                lock (trackedJobs)
                {
                    var trackedJob = trackedJobs.FirstOrDefault(j => j.JobId == sendJobId);
                    if (trackedJob != null)
                    {
                        sendJobName = trackedJob.JobName;
                        // Create-Job 与 Send-Document 可能来自不同连接/不同客户端：
                        // 以实际发送文档的客户端为准，确保后台队列里能看到 IP。
                        trackedJob.ClientIp = clientIp;
                        if (string.IsNullOrEmpty(trackedJob.UserName))
                        {
                            trackedJob.UserName = ExtractAttributeValue(ippRequest, "requesting-user-name") ?? "未知用户";
                        }

                        // 方向属性以 Create-Job 记录为准；Create-Job 没带时才接受 Send-Document 补带，
                        // 避免两个请求值不一致时互相覆盖。
                        if (!trackedJob.OrientationRequested.HasValue && requestedOrientation.HasValue)
                        {
                            trackedJob.OrientationRequested = requestedOrientation;
                        }
                        resolvedOrientation = trackedJob.OrientationRequested;
                    }
                }
            }
            if (string.IsNullOrEmpty(sendJobName))
            {
                sendJobName = ExtractAttributeValue(ippRequest, "job-name");
            }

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
                
                // 作业信息（便于排查：谁、哪台机器、什么系统、打了什么）
                Log($"[{clientIp}] ===== 收到文档（Send-Document） =====");
                Log($"[{clientIp}]   客户端：{Diagnostics.ClientInfo.Describe(clientIp, ippRequest.UserAgent)}");
                Log($"[{clientIp}]   队列：{queueName} → 打印机：{printerName}");
                Log($"[{clientIp}]   作业：job-id={sendJobId}, 文档：{sendJobName ?? "(未指定)"}（{fileSizeStr}）");
                Log($"[{clientIp}]   方向：{DescribeOrientation(resolvedOrientation)}");

                var sendPayloadInfo = Printing.PayloadInspector.Inspect(ippRequest.DocumentData);
                Log($"[{clientIp}]   载荷识别：{sendPayloadInfo.ToLogLine()}");

                // 补齐 Create-Job 阶段尚不知道的信息（格式、大小、可重打载荷），供后台队列展示与重打
                if (sendJobId > 0)
                {
                    var metadataPath = TryPersistJobPayload(sendJobId, ippRequest.DocumentData);
                    var metadataJobs = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                    lock (metadataJobs)
                    {
                        var metadataJob = metadataJobs.FirstOrDefault(j => j.JobId == sendJobId);
                        if (metadataJob != null)
                        {
                            metadataJob.ClientIp = clientIp;
                            metadataJob.DocumentFormat = sendPayloadInfo.Kind;
                            metadataJob.DocumentSizeBytes = fileSize;
                            metadataJob.OrientationRequested = resolvedOrientation;
                            if (!string.IsNullOrEmpty(metadataPath))
                            {
                                metadataJob.PayloadPath = metadataPath;
                                metadataJob.CanReplay = true;
                            }
                        }
                    }
                    PersistJobHistory();
                }

                var docName = $"IPP Job {queueName} {DateTime.Now:yyyyMMddHHmmss}";
                var renderedPages = 0;
                
                var queueLock = GetPrinterLock(printerName);
                var lockAcquired = false;
                CancellationTokenSource timeoutCts = null;
                try
                {
                    var acquireStart = DateTime.Now;
                    if (!await queueLock.WaitAsync(QueueWaitTimeout, token).ConfigureAwait(false))
                    {
                        var waited = (DateTime.Now - acquireStart).TotalSeconds;
                        Log($"[{clientIp}] 队列繁忙：等待打印机 '{printerName}' 超过 {QueueWaitTimeout.TotalSeconds:F0} 秒（实际 {waited:F1} 秒），Send-Document 已拒绝");
                        await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0507).ConfigureAwait(false);
                        return;
                    }
                    lockAcquired = true;
                    
                    timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(PrintJobTimeout);

                    if (sendJobId > 0)
                    {
                        var processingJobs = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                        lock (processingJobs)
                        {
                            var processingJob = processingJobs.FirstOrDefault(j => j.JobId == sendJobId);
                            if (processingJob != null)
                            {
                                processingJob.JobState = 5; // processing
                                processingJob.ClientIp = clientIp;
                            }
                        }
                        PersistJobHistory();
                    }
                    
                    // 与 Print-Job 保持一致：PDF 走服务端渲染（CUPS 常用 Create-Job + Send-Document 提交）
                    if (IsPdfPayload(ippRequest.DocumentData))
                    {
                        var pages = Printing.PdfRenderer.PrintPdf(ippRequest.DocumentData, printerName, docName, 300, Log, resolvedOrientation);
                        renderedPages = pages;
                        Log($"[{clientIp}] PDF 服务端渲染完成（Send-Document）：{pages} 页 → 已提交打印机");
                    }
                    else if (Printing.UrfRasterRenderer.IsUrf(ippRequest.DocumentData))
                    {
                        var pages = Printing.UrfRasterRenderer.PrintUrf(ippRequest.DocumentData, printerName, docName, Log, resolvedOrientation);
                        renderedPages = pages;
                        Log($"[{clientIp}] URF（Apple Raster）解码打印完成（Send-Document）：{pages} 页 → 已提交打印机");
                    }
                    else if (IsPwgRasterPayload(ippRequest.DocumentData))
                    {
                        var pages = Printing.PwgRasterRenderer.PrintPwg(ippRequest.DocumentData, printerName, docName, Log, resolvedOrientation);
                        renderedPages = pages;
                        Log($"[{clientIp}] PWG Raster 解码打印完成（Send-Document）：{pages} 页 → 已提交打印机");
                    }
                    else
                    {
                        WindowsPrinterDispatcher.SendToPrinter(printerName, ippRequest.DocumentData, docName, timeoutCts.Token);
                    }
                    var duration = (DateTime.Now - startTime).TotalSeconds;
                    
                    Log($"[{clientIp}] 文档发送成功：打印机 '{printerName}'，耗时：{duration:F2} 秒");

                    // Send-Document 完成 = 作业完成：更新状态，客户端轮询即可看到结束
                    if (sendJobId > 0)
                    {
                        var sentJobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                        lock (sentJobList)
                        {
                            var sentJob = sentJobList.FirstOrDefault(j => j.JobId == sendJobId);
                            if (sentJob != null)
                            {
                                sentJob.JobState = 9;
                                sentJob.CompletedTime = DateTime.Now;
                                sentJob.ClientIp = clientIp;
                                sentJob.PageCount = renderedPages;
                            }
                        }
                        PersistJobHistory();
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Log($"[{clientIp}] 文档发送超时：打印机 '{printerName}'");
                    UpdateSendDocumentJobFailed(queueName, sendJobId, "打印超时");
                    await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0501).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    Log($"[{clientIp}] 文档发送失败：job-id={sendJobId}, 错误={ex.Message}");
                    UpdateSendDocumentJobFailed(queueName, sendJobId, ex.Message);
                    throw;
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

            // RFC 8011：Send-Document 成功响应必须带作业属性（job-uri/job-id/job-state/job-state-reasons），
            // 只回空 successful-ok 会让部分客户端（含 Windows IPP 类驱动）认为作业状态未知。
            if (sendJobId > 0)
            {
                var okPayload = IppResponseWriter.CreatePrintJobResponse(
                    ippRequest.RequestId,
                    ippRequest.Version,
                    sendJobId,
                    9,
                    BuildPrinterUri(queueName),
                    sendJobName,
                    "job-completed-successfully");
                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "application/ipp";
                response.ContentLength64 = okPayload.Length;
                await response.OutputStream.WriteAsync(okPayload, 0, okPayload.Length).ConfigureAwait(false);
                response.OutputStream.Close();
                return;
            }

            await WriteIppResponseAsync(response, ippRequest.RequestId, ippRequest.Version, 0x0000).ConfigureAwait(false);
        }

        /// <summary>Send-Document 打印/渲染异常时更新后台队列里的作业状态，避免一直停留在 processing/pending。</summary>
        private void UpdateSendDocumentJobFailed(string queueName, int jobId, string errorMessage)
        {
            if (jobId <= 0)
            {
                return;
            }

            var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
            lock (jobList)
            {
                var job = jobList.FirstOrDefault(j => j.JobId == jobId);
                if (job != null)
                {
                    job.JobState = 6; // processing-stopped
                    job.CompletedTime = DateTime.Now;
                    job.ErrorMessage = string.IsNullOrWhiteSpace(errorMessage) ? "打印失败" : errorMessage;
                }
            }
            PersistJobHistory();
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
                // Windows 的 Internet Port 端口监视器取消作业时常用 job-uri 而不是 job-id；
                // 只认 job-id 会导致"客户端点取消无效、服务端报格式不正确"。
                var jobUri = ExtractAttributeValue(ippRequest, "job-uri");
                if (!string.IsNullOrEmpty(jobUri))
                {
                    var slashChar = (char)47;  // "/"
                    var trimmedUri = jobUri.Trim().TrimEnd(slashChar);
                    var lastSlash = trimmedUri.LastIndexOf(slashChar);
                    if (lastSlash >= 0 && lastSlash < trimmedUri.Length - 1)
                    {
                        int.TryParse(trimmedUri.Substring(lastSlash + 1), out jobId);
                    }
                }
            }

            if (jobId <= 0)
            {
                // 诊断：把客户端实际发来的关键属性记下来（Windows inetpp 的取消请求格式与标准不同）
                Log($"[{clientIp}] Cancel-Job 无法确定作业：job-id=\'{ExtractAttributeValue(ippRequest, "job-id")}\' job-uri=\'{ExtractAttributeValue(ippRequest, "job-uri")}\' printer-uri=\'{ExtractAttributeValue(ippRequest, "printer-uri")}\'");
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

        /// <summary>
        /// 读取 IPP 请求体：按 Content-Length 精确读取，带 30 秒超时和大小上限。
        /// 原实现直接 CopyToAsync 到流结束，既没有超时也不记录进度，
        /// 客户端只发头不发 body 时会静默挂住且日志中看不到任何痕迹。
        /// </summary>
        private static async Task<byte[]> ReadBodyAsync(Stream input, long contentLength, CancellationToken token)
        {
            const int readTimeoutSeconds = 30;
            const int maxOversizeBytes = 1024 * 1024;
            var maxBytes = MaxJobSizeBytes + (long)maxOversizeBytes;

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var ms = new MemoryStream())
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(readTimeoutSeconds));
                var buffer = new byte[81920];
                long remaining = contentLength;
                try
                {
                    while (true)
                    {
                        var want = buffer.Length;
                        if (contentLength >= 0)
                        {
                            if (remaining <= 0)
                            {
                                break;
                            }
                            if (remaining < want)
                            {
                                want = (int)remaining;
                            }
                        }

                        var read = await input.ReadAsync(buffer, 0, want, timeoutCts.Token).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        ms.Write(buffer, 0, read);
                        if (contentLength >= 0)
                        {
                            remaining -= read;
                        }
                        if (ms.Length > maxBytes)
                        {
                            throw new InvalidDataException($"请求体超过上限（{FormatFileSize(maxBytes)}）。");
                        }
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException($"等待请求体超时（{readTimeoutSeconds} 秒，已读取 {ms.Length} 字节，Content-Length={(contentLength >= 0 ? contentLength.ToString() : "(无)")}）");
                }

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

        private const long MaxWebUploadBytes = 50L * 1024 * 1024; // 网页上传单文件上限

        private enum WebUploadKind
        {
            Unsupported = 0,
            Pdf = 1,
            Pwg = 2,
            Urf = 3,
            Image = 4,
            Text = 5
        }

        /// <summary>
        /// 网页上传打印（手机/平板浏览器直接上传文件打印）。
        /// 支持 PDF、PWG Raster、Apple URF、图片（JPG/PNG/BMP/GIF/TIFF）与纯文本；
        /// 图片与文本会先转成位图，再走与 PWG 相同的打印通道。
        /// </summary>
        private async Task HandleWebUploadAsync(HttpListenerRequest request, HttpListenerResponse response, string queueName, string clientIp)
        {
            try
            {
                if (!IsIppServiceEnabled)
                {
                    await WriteJsonResultAsync(response, HttpStatusCode.ServiceUnavailable, false, "IPP 服务已停止，暂时无法打印。", 0).ConfigureAwait(false);
                    return;
                }

                ServerConfig cfg;
                lock (_configLock)
                {
                    cfg = _config;
                }

                if (string.IsNullOrEmpty(queueName) || !cfg.QueueToPrinter.TryGetValue(queueName, out var printerName))
                {
                    var match = cfg.QueueToPrinter.FirstOrDefault(kv => string.Equals(kv.Key, queueName, StringComparison.OrdinalIgnoreCase));
                    if (match.Key == null)
                    {
                        await WriteJsonResultAsync(response, HttpStatusCode.NotFound, false, $"未知的打印队列：{queueName}", 0).ConfigureAwait(false);
                        return;
                    }

                    queueName = match.Key;
                    printerName = match.Value;
                }

                var fileName = request.Headers["X-File-Name"] ?? string.Empty;
                try
                {
                    fileName = Uri.UnescapeDataString(fileName);
                }
                catch
                {
                    // 忽略解码失败
                }

                fileName = Path.GetFileName(fileName ?? string.Empty);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = "网页上传-" + DateTime.Now.ToString("HHmmss");
                }

                byte[] data;
                try
                {
                    data = await ReadBodyLimitedAsync(request.InputStream, MaxWebUploadBytes).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    await WriteJsonResultAsync(response, (HttpStatusCode)413, false,
                        $"文件过大，单次上传上限 {FormatFileSize(MaxWebUploadBytes)}", 0).ConfigureAwait(false);
                    return;
                }

                if (data == null || data.Length == 0)
                {
                    await WriteJsonResultAsync(response, HttpStatusCode.BadRequest, false, "文件内容为空", 0).ConfigureAwait(false);
                    return;
                }

                var kind = ClassifyUpload(data, fileName, out var rejectReason);
                if (kind == WebUploadKind.Unsupported)
                {
                    await WriteJsonResultAsync(response, HttpStatusCode.BadRequest, false, rejectReason, 0).ConfigureAwait(false);
                    return;
                }

                var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                var job = new CompletedJob
                {
                    JobId = Interlocked.Increment(ref _nextJobId),
                    JobState = 3,
                    JobName = fileName,
                    PrinterName = printerName,
                    QueueName = queueName,
                    UserName = "网页上传",
                    ClientIp = clientIp,
                    DocumentFormat = kind.ToString(),
                    DocumentSizeBytes = data.Length,
                    CreatedTime = DateTime.Now,
                    CanReplay = true
                };

                lock (jobList)
                {
                    jobList.Add(job);
                }

                Log($"[{clientIp}] 收到网页上传：job-id={job.JobId}，文件 '{fileName}'（{FormatFileSize(data.Length)}，类型 {kind}）→ 队列 '{queueName}'");

                var capturedJob = job;
                var capturedData = data;
                var capturedKind = kind;
                var capturedPrinter = printerName;
                var capturedName = fileName;
                var capturedQueue = queueName;
                _ = Task.Run(() => PrintWebUploadAsync(capturedJob, capturedData, capturedKind, capturedPrinter, capturedName, capturedQueue, clientIp));

                await WriteJsonResultAsync(response, HttpStatusCode.OK, true,
                    $"已提交打印：{fileName}（{FormatFileSize(data.Length)}），作业号 {job.JobId}", job.JobId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[{clientIp}] 网页上传处理失败：{ex.Message}");
                try
                {
                    await WriteJsonResultAsync(response, HttpStatusCode.InternalServerError, false, ex.Message, 0).ConfigureAwait(false);
                }
                catch
                {
                    // 响应已发出
                }
            }
        }

        /// <summary>后台执行网页上传的打印任务（与 IPP 作业共用打印机队列锁）</summary>
        private async Task PrintWebUploadAsync(CompletedJob job, byte[] data, WebUploadKind kind, string printerName, string docName, string queueName, string clientIp)
        {
            var queueLock = GetPrinterLock(printerName);
            var acquired = false;

            try
            {
                acquired = await queueLock.WaitAsync(QueueWaitTimeout).ConfigureAwait(false);
                if (!acquired)
                {
                    throw new TimeoutException($"打印机 '{printerName}' 队列繁忙（等待超过 {QueueWaitTimeout.TotalSeconds:F0} 秒）");
                }

                job.JobState = 5;

                int pages;
                switch (kind)
                {
                    case WebUploadKind.Pdf:
                        pages = Printing.PdfRenderer.PrintPdf(data, printerName, docName, 300, Log);
                        break;
                    case WebUploadKind.Urf:
                        pages = Printing.UrfRasterRenderer.PrintUrf(data, printerName, docName, Log);
                        break;
                    case WebUploadKind.Pwg:
                        pages = Printing.PwgRasterRenderer.PrintPwg(data, printerName, docName, Log);
                        break;
                    case WebUploadKind.Image:
                        // 图片沿用“适应纸张并居中”，与照片打印程序观感一致
                        pages = Printing.PwgRasterRenderer.PrintBitmaps(LoadImagePages(data), printerName, docName, Printing.BitmapSizing.FitToPaper, Log);
                        break;
                    case WebUploadKind.Text:
                        // 文本页本身按 A4 @100dpi 生成（826x1169px），按实际大小输出即 A4 满页
                        pages = Printing.PwgRasterRenderer.PrintBitmaps(RenderTextPages(DecodeText(data)), printerName, docName, Printing.BitmapSizing.Physical, Log);
                        break;
                    default:
                        throw new NotSupportedException("不支持的文件类型");
                }

                job.PageCount = pages;
                job.JobState = 9;
                job.CompletedTime = DateTime.Now;
                Log($"[{clientIp}] 网页上传打印完成：job-id={job.JobId}，{docName}，{pages} 页 → 已提交打印机");
            }
            catch (Exception ex)
            {
                job.JobState = 8;
                job.CompletedTime = DateTime.Now;
                job.ErrorMessage = ex.Message;
                Log($"[{clientIp}] 网页上传打印失败：job-id={job.JobId}，{ex.Message}");
            }
            finally
            {
                if (acquired)
                {
                    try { queueLock.Release(); } catch { }
                }
            }
        }

        /// <summary>按内容特征 + 扩展名判断上传文件类型</summary>
        private WebUploadKind ClassifyUpload(byte[] data, string fileName, out string rejectReason)
        {
            rejectReason = null;
            var extension = (Path.GetExtension(fileName) ?? string.Empty).ToLowerInvariant();

            if (IsPdfPayload(data))
            {
                return WebUploadKind.Pdf;
            }

            if (Printing.UrfRasterRenderer.IsUrf(data))
            {
                return WebUploadKind.Urf;
            }

            if (IsPwgRasterPayload(data))
            {
                return WebUploadKind.Pwg;
            }

            switch (extension)
            {
                case ".pdf":
                    return WebUploadKind.Pdf;
                case ".urf":
                    return WebUploadKind.Urf;
                case ".pwg":
                case ".prn":
                    return WebUploadKind.Pwg;
                case ".jpg":
                case ".jpeg":
                case ".png":
                case ".bmp":
                case ".gif":
                case ".tif":
                case ".tiff":
                    return WebUploadKind.Image;
                case ".txt":
                case ".log":
                case ".csv":
                case ".md":
                case ".json":
                case ".xml":
                case ".ini":
                case ".yml":
                case ".yaml":
                case ".cs":
                case ".java":
                case ".py":
                case ".js":
                case ".html":
                case ".css":
                    return WebUploadKind.Text;
            }

            // 无扩展名时尝试按图片解码
            if (string.IsNullOrEmpty(extension))
            {
                try
                {
                    using (var ms = new MemoryStream(data))
                    using (var image = System.Drawing.Image.FromStream(ms))
                    {
                        return WebUploadKind.Image;
                    }
                }
                catch
                {
                    // 不是图片
                }
            }

            rejectReason = "不支持的文件类型。支持：PDF、图片（JPG/PNG/BMP/GIF/TIFF）、PWG Raster、Apple URF、纯文本；Office 文档请先另存为 PDF。";
            return WebUploadKind.Unsupported;
        }

        /// <summary>把图片字节解码成位图（支持多页 TIFF）</summary>
        private static List<System.Drawing.Bitmap> LoadImagePages(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var image = System.Drawing.Image.FromStream(ms))
            {
                var pages = new List<System.Drawing.Bitmap>();
                var frameCount = image.GetFrameCount(System.Drawing.Imaging.FrameDimension.Page);

                if (frameCount <= 1)
                {
                    pages.Add(new System.Drawing.Bitmap(image));
                }
                else
                {
                    for (var i = 0; i < frameCount; i++)
                    {
                        image.SelectActiveFrame(System.Drawing.Imaging.FrameDimension.Page, i);
                        pages.Add(new System.Drawing.Bitmap(image));
                    }
                }

                return pages;
            }
        }

        /// <summary>把纯文本排版成 A4 位图页面（无需 PDF 生成库）</summary>
        private static List<System.Drawing.Bitmap> RenderTextPages(string text)
        {
            // 826x1169px ÷ 100dpi = 8.26x11.69 英寸 = A4，配合 BitmapSizing.Physical 正好满页 A4
            const int pageDpi = 100;
            const int pageWidth = 826;
            const int pageHeight = 1169;
            const int margin = 60;
            const int lineHeight = 22;
            var linesPerPage = (pageHeight - margin * 2) / lineHeight;

            var lines = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length == 0)
            {
                lines = new[] { string.Empty };
            }

            var pages = new List<System.Drawing.Bitmap>();
            using (var font = new System.Drawing.Font("Microsoft YaHei", 11F, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel))
            {
                for (var offset = 0; offset < lines.Length; offset += linesPerPage)
                {
                    var page = new System.Drawing.Bitmap(pageWidth, pageHeight);
                    page.SetResolution(pageDpi, pageDpi);
                    using (var graphics = System.Drawing.Graphics.FromImage(page))
                    {
                        graphics.Clear(System.Drawing.Color.White);
                        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

                        var y = (float)margin;
                        for (var i = offset; i < Math.Min(lines.Length, offset + linesPerPage); i++)
                        {
                            var line = lines[i].Replace("\t", "    ");
                            graphics.DrawString(line, font, System.Drawing.Brushes.Black,
                                new System.Drawing.RectangleF(margin, y, pageWidth - margin * 2, lineHeight));
                            y += lineHeight;
                        }
                    }

                    pages.Add(page);
                }
            }

            return pages;
        }

        /// <summary>按 BOM / UTF-8 严格模式解码文本，失败则退回系统 ANSI</summary>
        private static string DecodeText(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            }

            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            }

            try
            {
                return new UTF8Encoding(false, true).GetString(data);
            }
            catch
            {
                return Encoding.Default.GetString(data);
            }
        }

        /// <summary>读取请求体，超过上限立即抛异常（避免把大文件读进内存）</summary>
        private static async Task<byte[]> ReadBodyLimitedAsync(Stream input, long maxBytes)
        {
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > maxBytes)
                    {
                        throw new InvalidOperationException("请求体超过上限");
                    }

                    buffer.Write(chunk, 0, read);
                }

                return buffer.ToArray();
            }
        }

        /// <summary>统一的 JSON 结果响应</summary>
        private static async Task WriteJsonResultAsync(HttpListenerResponse response, HttpStatusCode status, bool success, string message, int jobId)
        {
            var payload = new Dictionary<string, object>
            {
                ["success"] = success,
                ["message"] = message ?? string.Empty,
                ["jobId"] = jobId
            };

            byte[] bytes;
            // UseSimpleDictionaryFormat=true 才会输出 {"success":true,...} 而不是键值数组
            var serializer = new DataContractJsonSerializer(typeof(Dictionary<string, object>),
                new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
            using (var ms = new MemoryStream())
            {
                serializer.WriteObject(ms, payload);
                bytes = ms.ToArray();
            }

            response.StatusCode = (int)status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }
        private async Task HandleWebTestPrintAsync(HttpListenerRequest request, HttpListenerResponse response, string printerName, string queueName, CancellationToken token)
        {
            try
            {
                Log($"Web 测试打印：打印机 '{printerName}'（队列 {queueName}）");
                PrintSystemTestPage(printerName);
                var message = $"已调用系统测试页命令，正在向 {printerName} 发送测试页。";
                
                // 检查是否是AJAX请求（通过Accept头或format参数）
                var acceptHeader = request.Headers["Accept"] ?? string.Empty;
                var format = request.QueryString["format"];
                var isJsonRequest = acceptHeader.Contains("application/json") || 
                                   string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);
                
                if (isJsonRequest)
                {
                    var json = $"{{\"success\":true,\"message\":\"{WebUtility.HtmlEncode(message).Replace("\"", "\\\"")}\"}}";
                    var buffer = Encoding.UTF8.GetBytes(json);
                    response.StatusCode = (int)HttpStatusCode.OK;
                    response.ContentType = "application/json; charset=utf-8";
                    response.ContentLength64 = buffer.Length;
                    await response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                }
                else
                {
                    await WriteStatusHtmlResponseAsync(response, $"已调用系统测试页命令，正在向 <strong>{WebUtility.HtmlEncode(printerName)}</strong> 发送测试页。").ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log($"Web 测试打印失败：{ex.Message}");
                var errorMessage = $"测试打印失败：{ex.Message}";
                
                // 检查是否是AJAX请求
                var acceptHeader = request.Headers["Accept"] ?? string.Empty;
                var format = request.QueryString["format"];
                var isJsonRequest = acceptHeader.Contains("application/json") || 
                                   string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);
                
                if (isJsonRequest)
                {
                    var json = $"{{\"success\":false,\"message\":\"{WebUtility.HtmlEncode(errorMessage).Replace("\"", "\\\"")}\"}}";
                    var buffer = Encoding.UTF8.GetBytes(json);
                    response.StatusCode = (int)HttpStatusCode.OK;
                    response.ContentType = "application/json; charset=utf-8";
                    response.ContentLength64 = buffer.Length;
                    await response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                }
                else
                {
                    await WriteStatusHtmlResponseAsync(response, $"测试打印失败：{WebUtility.HtmlEncode(ex.Message)}").ConfigureAwait(false);
                }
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

        /// <summary>查找随程序发布的使用说明文档</summary>
        private static string FindUserGuidePath()
        {
            try
            {
                var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
                var candidates = new[]
                {
                    Path.Combine(baseDirectory, "README.md"),
                    Path.Combine(baseDirectory, "使用说明.md"),
                    Path.Combine(baseDirectory, "docs", "README.md"),
                    Path.GetFullPath(Path.Combine(baseDirectory, "..", "README.md"))
                };

                return candidates.FirstOrDefault(File.Exists);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把 README.md 渲染成 HTML 页面返回（网页版使用说明）</summary>
        private async Task WriteUserGuideAsync(HttpListenerResponse response)
        {
            string html;
            try
            {
                var guidePath = FindUserGuidePath();
                if (guidePath == null)
                {
                    html = "<!DOCTYPE html><html lang=\"zh-cn\"><head><meta charset=\"utf-8\"/><title>使用说明</title></head>"
                         + "<body style=\"font-family:'Microsoft YaHei',Arial;padding:40px;color:#333;\">"
                         + "<h2>未找到使用说明文档</h2>"
                         + "<p>请确认 <code>README.md</code> 与本程序（IppServer.Host.exe）放在同一目录。</p>"
                         + "<p><a href=\"../\">返回状态页</a></p></body></html>";
                }
                else
                {
                    var markdown = File.ReadAllText(guidePath);
                    html = Ui.MarkdownRenderer.ToHtml(markdown);
                }
            }
            catch (Exception ex)
            {
                html = "<!DOCTYPE html><html lang=\"zh-cn\"><head><meta charset=\"utf-8\"/></head>"
                     + "<body style=\"font-family:'Microsoft YaHei',Arial;padding:40px;\">"
                     + "<h2>渲染使用说明失败</h2><p>" + WebUtility.HtmlEncode(ex.Message) + "</p></body></html>";
            }

            var bytes = Encoding.UTF8.GetBytes(html);
            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.OutputStream.Close();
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

        private async Task WriteAccessDeniedPageAsync(HttpListenerResponse response, string denyReason, string clientIp)
        {
            var html = $@"<!DOCTYPE html>
<html lang=""zh-CN"">
<head>
    <meta charset=""utf-8"">
    <meta http-equiv=""X-UA-Compatible"" content=""IE=edge"">
    <title>访问被拒绝</title>
    <style>
        body {{
            font-family: 'Microsoft YaHei', 'Segoe UI', Arial, sans-serif;
            background: linear-gradient(135deg, #667eea 0%, #764ba2 100%);
            margin: 0;
            padding: 0;
            display: flex;
            justify-content: center;
            align-items: center;
            min-height: 100vh;
        }}
        .error-container {{
            background: white;
            border-radius: 10px;
            box-shadow: 0 10px 40px rgba(0,0,0,0.2);
            padding: 40px;
            max-width: 500px;
            text-align: center;
        }}
        .error-icon {{
            font-size: 64px;
            color: #dc3545;
            margin-bottom: 20px;
        }}
        h1 {{
            color: #333;
            margin: 0 0 20px 0;
            font-size: 24px;
        }}
        .error-message {{
            color: #666;
            line-height: 1.6;
            margin-bottom: 30px;
            font-size: 16px;
        }}
        .error-details {{
            background: #f8f9fa;
            border-left: 4px solid #dc3545;
            padding: 15px;
            margin: 20px 0;
            text-align: left;
            border-radius: 4px;
        }}
        .error-details strong {{
            color: #dc3545;
        }}
    </style>
</head>
<body>
    <div class=""error-container"">
        <div class=""error-icon"">⚠️</div>
        <h1>访问被拒绝</h1>
        <div class=""error-message"">
            <p>您的IP地址或MAC地址已被限制访问此打印服务。</p>
            <div class=""error-details"">
                <strong>拒绝原因：</strong>{System.Net.WebUtility.HtmlEncode(denyReason)}<br>
                <strong>您的IP地址：</strong>{System.Net.WebUtility.HtmlEncode(clientIp)}<br>
                <strong>解决方案：</strong>请联系系统管理员，将您的IP地址或MAC地址添加到允许列表中。
            </div>
        </div>
    </div>
</body>
</html>";
            
            var htmlBytes = System.Text.Encoding.UTF8.GetBytes(html);
            response.StatusCode = (int)HttpStatusCode.Forbidden;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = htmlBytes.Length;
            await response.OutputStream.WriteAsync(htmlBytes, 0, htmlBytes.Length).ConfigureAwait(false);
            response.OutputStream.Close();
        }

        private string BuildStatusHtml()
        {
            // 判断是否监听所有网卡
            string basePrefix;
            lock (_configLock)
            {
                basePrefix = _config.BasePrefix;
            }
            var isListenAll = basePrefix.Contains("://+") || basePrefix.Contains("://*") || basePrefix.Contains("://0.0.0.0");
            var localIps = GetLocalIpAddresses() ?? new List<string>();
            // 再次去重，防止上层调用重复
            localIps = localIps.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var ippRunning = IsIppServiceEnabled;
            var port = ExtractPortFromPrefix(basePrefix);
            var path = ExtractPathFromPrefix(basePrefix);
            
            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"zh-cn\"><head><meta charset=\"utf-8\"/><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"/>");
            sb.Append("<title>IPP Server 状态</title>");
            sb.Append("<style>");
            sb.Append("*{box-sizing:border-box;margin:0;padding:0;}");
            sb.Append("body{font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,'Helvetica Neue',Arial,sans-serif;background:linear-gradient(135deg,#667eea 0%,#764ba2 100%);min-height:100vh;padding:20px;color:#333;}");
            sb.Append(".container{max-width:1200px;margin:0 auto;background:#fff;border-radius:12px;box-shadow:0 10px 40px rgba(0,0,0,0.2);overflow:hidden;}");
            sb.Append(".header{background:linear-gradient(135deg,#667eea 0%,#764ba2 100%);color:#fff;padding:30px;position:relative;}");
            sb.Append(".header h1{font-size:28px;font-weight:600;margin-bottom:10px;}");
            sb.Append(".admin-link{position:absolute;top:30px;right:30px;background:rgba(255,255,255,0.2);color:#fff;text-decoration:none;padding:10px 20px;border-radius:6px;font-weight:500;transition:all 0.3s;border:1px solid rgba(255,255,255,0.3);}");
            sb.Append(".admin-link:hover{background:rgba(255,255,255,0.3);transform:translateY(-2px);box-shadow:0 4px 12px rgba(0,0,0,0.2);}");
            sb.Append(".header-links{position:absolute;top:30px;right:30px;display:flex;gap:10px;align-items:center;}");
            sb.Append(".header-links .admin-link{position:static;}");
            sb.Append(".content{padding:30px;}");
            sb.Append(".section{margin-bottom:30px;background:#f8f9fa;border-radius:8px;padding:20px;border:1px solid #e9ecef;}");
            sb.Append(".section h2{font-size:20px;color:#495057;margin-bottom:15px;padding-bottom:10px;border-bottom:2px solid #dee2e6;}");
            sb.Append(".address-list{display:block;margin-top:10px;}");
            sb.Append(".address-item{display:block;background:#e7f3ff;border:1px solid #b3d9ff;padding:8px 12px;border-radius:6px;font-family:'Courier New',monospace;font-size:13px;color:#0066cc;margin-bottom:6px;}");
            sb.Append("table{width:100%;border-collapse:collapse;background:#fff;border-radius:8px;overflow:hidden;box-shadow:0 2px 8px rgba(0,0,0,0.05);}");
            sb.Append("th{background:#667eea;color:#fff;padding:12px;text-align:left;font-weight:600;font-size:14px;}");
            sb.Append("td{padding:12px;border-bottom:1px solid #e9ecef;font-size:14px;}");
            sb.Append("tr:hover{background:#f8f9fa;}");
            sb.Append("code{background:#e7f3ff;color:#0066cc;padding:4px 8px;border-radius:4px;font-family:'Courier New',monospace;font-size:13px;border:1px solid #b3d9ff;}");
            sb.Append("ul{list-style:none;padding:0;}");
            sb.Append("ul li{background:#fff;padding:10px 15px;margin-bottom:8px;border-radius:6px;border-left:3px solid #667eea;box-shadow:0 2px 4px rgba(0,0,0,0.05);}");
            sb.Append("ol{padding-left:20px;}");
            sb.Append("ol li{margin-bottom:10px;line-height:1.6;}");
            sb.Append(".btn{background:linear-gradient(135deg,#667eea 0%,#764ba2 100%);color:#fff;border:none;padding:8px 16px;border-radius:6px;cursor:pointer;font-size:14px;font-weight:500;transition:all 0.3s;box-shadow:0 2px 4px rgba(102,126,234,0.3);}");
            sb.Append(".btn:hover{transform:translateY(-2px);box-shadow:0 4px 8px rgba(102,126,234,0.4);}");
            sb.Append(".btn:active{transform:translateY(0);}");
            sb.Append(".btn:disabled{background:#ccc;cursor:not-allowed;transform:none;box-shadow:none;}");
            sb.Append(".btn-copy{background:#28a745;margin-left:8px;}");
            sb.Append(".btn-copy:hover{background:#218838;box-shadow:0 4px 8px rgba(40,167,69,0.4);}");
            sb.Append(".btn-group{display:flex;align-items:center;gap:8px;}");
            sb.Append(".test-msg{margin-top:10px;padding:10px;border-radius:6px;display:none;font-size:13px;}");
            sb.Append(".test-msg.success{background:#d4edda;color:#155724;border:1px solid #c3e6cb;}");
            sb.Append(".test-msg.error{background:#f8d7da;color:#721c24;border:1px solid #f5c6cb;}");
            sb.Append(".status-badge{display:inline-block;min-width:52px;padding:2px 10px;border-radius:999px;font-size:12px;font-weight:500;text-align:center;margin-right:8px;}");
            sb.Append(".status-badge.on{background:#d4edda;color:#155724;border:1px solid #c3e6cb;}");
            sb.Append(".status-badge.off{background:#f8d7da;color:#721c24;border:1px solid #f5c6cb;}");
            sb.Append(".empty-state{text-align:center;padding:40px;color:#6c757d;}");
            sb.Append(".empty-state p{font-size:16px;}");
            sb.Append(".tabs{display:flex;gap:6px;margin-bottom:0;flex-wrap:wrap;}");
            sb.Append(".tab{padding:9px 18px;border-radius:8px 8px 0 0;background:#e9ecef;color:#495057;cursor:pointer;font-size:14px;font-weight:500;border:1px solid #dee2e6;border-bottom:none;user-select:none;transition:all .2s;}");
            sb.Append(".tab:hover{background:#dee2e6;}");
            sb.Append(".tab.active{background:#fff;color:#667eea;font-weight:600;}");
            sb.Append(".tab-pane{display:none;background:#fff;border:1px solid #dee2e6;border-radius:0 8px 8px 8px;padding:18px;}");
            sb.Append(".tab-pane.active{display:block;}");
            sb.Append(".tab-pane ol{margin:0;padding-left:20px;color:#555;}");
            sb.Append(".tab-pane li{margin-bottom:10px;line-height:1.7;}");
            sb.Append(".tab-pane pre{background:#f5f5f5;border:1px solid #e0e0e0;padding:12px;border-radius:6px;overflow:auto;font-size:13px;color:#333;margin:8px 0;font-family:'Courier New',monospace;}");
            sb.Append(".step-title{margin:14px 0 8px 0;color:#495057;font-weight:600;font-size:14px;}");
            sb.Append(".tip{margin-top:12px;padding:10px 14px;background:#e7f3ff;border-left:3px solid #2196f3;border-radius:4px;font-size:13px;color:#555;}");
            sb.Append(".btn-sm{padding:4px 9px;font-size:12px;}");
            sb.Append(".actions-cell{display:flex;flex-wrap:nowrap;gap:5px;align-items:center;white-space:nowrap;}");
            sb.Append("td:nth-child(6){white-space:nowrap;}");
            sb.Append(".btn-ppd{background:#17a2b8;}");
            sb.Append(".btn-ppd:hover{background:#138496;box-shadow:0 4px 8px rgba(23,162,184,0.4);}");
            sb.Append(".btn-driver{background:#ff9800;}");
            sb.Append(".btn-driver:hover{background:#e68900;box-shadow:0 4px 8px rgba(255,152,0,0.4);}");
            sb.Append(".sb-idle{background:#d4edda;color:#155724;border:1px solid #c3e6cb;}");
            sb.Append(".sb-busy{background:#fff3cd;color:#856404;border:1px solid #ffeeba;}");
            sb.Append(".sb-error{background:#f8d7da;color:#721c24;border:1px solid #f5c6cb;}");
            sb.Append(".faq-q{font-weight:600;color:#495057;margin:14px 0 6px 0;font-size:14px;}");
            sb.Append(".faq-q:first-child{margin-top:0;}");
            sb.Append(".faq-a{color:#666;font-size:14px;line-height:1.75;margin:0;}");
            sb.Append(".btn-upload{background:#007bff;}");
            sb.Append(".btn-upload:hover{background:#0069d9;box-shadow:0 4px 8px rgba(0,123,255,0.4);}");
            sb.Append(".btn-cancel{background:#6c757d;}");
            sb.Append(".btn-cancel:hover{background:#5a6268;}");
            sb.Append(".modal{display:none;position:fixed;left:0;top:0;right:0;bottom:0;background:rgba(0,0,0,0.5);z-index:1000;align-items:center;justify-content:center;padding:16px;}");
            sb.Append(".modal.show{display:flex;}");
            sb.Append(".modal-box{background:#fff;border-radius:12px;padding:22px;max-width:460px;width:100%;box-shadow:0 20px 60px rgba(0,0,0,0.3);}");
            sb.Append(".modal-box h3{margin-bottom:6px;font-size:18px;color:#333;}");
            sb.Append(".modal-sub{color:#6c757d;font-size:13px;margin-bottom:14px;}");
            sb.Append(".modal-box input[type=file]{width:100%;padding:10px;border:1px dashed #cbd5e1;border-radius:8px;font-size:13px;margin-bottom:8px;background:#f8fafc;}");
            sb.Append(".modal-hint{color:#888;font-size:12px;line-height:1.6;margin-bottom:10px;}");
            sb.Append(".modal-actions{display:flex;gap:8px;justify-content:flex-end;margin-top:10px;}");
            sb.Append("@media (max-width:820px){");
            sb.Append("body{padding:10px;}");
            sb.Append(".container{border-radius:10px;}");
            sb.Append(".header{padding:18px 16px;}");
            sb.Append(".header h1{font-size:20px;margin-bottom:6px;}");
            sb.Append(".admin-link{position:static;display:inline-block;margin-top:10px;padding:8px 14px;font-size:13px;}");
            sb.Append(".content{padding:14px;}");
            sb.Append(".section{padding:14px;margin-bottom:18px;}");
            sb.Append(".section h2{font-size:17px;}");
            sb.Append("table thead{display:none;}");
            sb.Append("table,tbody,tr,td{display:block;width:100%;}");
            sb.Append("table{box-shadow:none;background:transparent;}");
            sb.Append("tr{background:#fff;border:1px solid #e9ecef;border-radius:10px;margin-bottom:12px;padding:12px;}");
            sb.Append("td{border:none;padding:5px 0;font-size:14px;}");
            sb.Append("td::before{content:attr(data-label);display:block;color:#94a3b8;font-size:12px;margin-bottom:2px;}");
            sb.Append(".btn-group{flex-wrap:wrap;gap:8px;}");
            sb.Append(".btn{font-size:13px;padding:9px 14px;}");
            sb.Append(".tabs{gap:4px;}");
            sb.Append(".tab{padding:8px 12px;font-size:13px;}");
            sb.Append(".tab-pane{padding:12px;}");
            sb.Append(".tab-pane pre{font-size:12px;}");
            sb.Append(".faq-q,.faq-a{font-size:13px;}");
            sb.Append("table.info-table .info-label{display:none;}");
            sb.Append("}");
            sb.Append("footer{text-align:center;padding:20px;color:#6c757d;border-top:1px solid #e9ecef;margin-top:30px;}");
            sb.Append("@media (max-width:768px){.header{padding:20px;}.header h1{font-size:24px;}.admin-link{position:static;display:inline-block;margin-top:10px;}.content{padding:20px;}.address-list{flex-direction:column;}table{font-size:12px;}th,td{padding:8px;}}</style>");
            sb.Append("<script>function testPrint(queueName,printerName){var btn=event.target;var originalText=btn.textContent;btn.disabled=true;btn.textContent='测试中...';var msgDiv=document.getElementById('test-msg-'+queueName);if(msgDiv){msgDiv.style.display='none';}var url='/printers/'+encodeURIComponent(queueName)+'?test=1&format=json';fetch(url,{method:'GET',headers:{'Accept':'application/json'}}).then(function(response){return response.json();}).then(function(data){btn.disabled=false;btn.textContent=originalText;if(msgDiv){msgDiv.className='test-msg '+(data.success?'success':'error');msgDiv.textContent=data.message;msgDiv.style.display='block';}if(data.success){setTimeout(function(){if(msgDiv){msgDiv.style.display='none';}},5000);}}).catch(function(error){btn.disabled=false;btn.textContent=originalText;if(msgDiv){msgDiv.className='test-msg error';msgDiv.textContent='测试打印失败：'+error.message;msgDiv.style.display='block';}});}function copyUri(uri,queueName){var btn=event.target;var originalText=btn.textContent;btn.disabled=true;btn.textContent='复制中...';var msgDiv=document.getElementById('test-msg-'+queueName);if(msgDiv){msgDiv.style.display='none';}if(navigator.clipboard&&navigator.clipboard.writeText){navigator.clipboard.writeText(uri).then(function(){btn.disabled=false;btn.textContent=originalText;if(msgDiv){msgDiv.className='test-msg success';msgDiv.textContent='地址已复制到剪贴板';msgDiv.style.display='block';setTimeout(function(){if(msgDiv){msgDiv.style.display='none';}},3000);}}).catch(function(err){fallbackCopy(uri,btn,originalText,msgDiv);});}else{fallbackCopy(uri,btn,originalText,msgDiv);}}function fallbackCopy(text,btn,originalText,msgDiv){var textArea=document.createElement('textarea');textArea.value=text;textArea.style.position='fixed';textArea.style.left='-999999px';textArea.style.top='-999999px';document.body.appendChild(textArea);textArea.focus();textArea.select();try{var successful=document.execCommand('copy');btn.disabled=false;btn.textContent=originalText;if(successful){if(msgDiv){msgDiv.className='test-msg success';msgDiv.textContent='地址已复制到剪贴板';msgDiv.style.display='block';setTimeout(function(){if(msgDiv){msgDiv.style.display='none';}},3000);}}else{if(msgDiv){msgDiv.className='test-msg error';msgDiv.textContent='复制失败，请手动复制地址';msgDiv.style.display='block';setTimeout(function(){if(msgDiv){msgDiv.style.display='none';}},3000);}}}catch(err){btn.disabled=false;btn.textContent=originalText;if(msgDiv){msgDiv.className='test-msg error';msgDiv.textContent='复制失败：'+err.message;msgDiv.style.display='block';setTimeout(function(){if(msgDiv){msgDiv.style.display='none';}},3000);}}document.body.removeChild(textArea);}</script>");
            sb.Append("</head><body>");
            sb.Append("<div class=\"container\">");
            sb.Append("<div class=\"header\">");
            sb.Append("<h1>IPP Server 状态</h1>");
            var adminPath = path.TrimEnd('/') + "/admin";
            var guidePath = path.TrimEnd('/') + "/help";
            sb.Append("<div class=\"header-links\">");
            sb.AppendFormat("<a href=\"{0}\" class=\"admin-link\" title=\"查看使用说明\">📖 使用说明</a>", WebUtility.HtmlEncode(guidePath));
            sb.AppendFormat("<a href=\"{0}\" class=\"admin-link\">进入管理界面 →</a>", WebUtility.HtmlEncode(adminPath));
            sb.Append("</div>");
            sb.Append("</div>");
            sb.Append("<div class=\"content\">");
            
            // 监听地址部分
            sb.Append("<div class=\"section\">");
            sb.Append("<h2>监听地址</h2>");
            if (isListenAll && localIps.Count > 0)
            {
                sb.Append("<p style=\"margin-bottom:10px;color:#6c757d;\">当前监听所有网卡，客户端根据网段可使用以下同网段地址访问状态页面：</p>");
                sb.Append("<div class=\"address-list\">");
                foreach (var ip in localIps)
                {
                    var httpUrl = $"http://{ip}:{port}{path}";
                    var ippUrl = $"ipp://{ip}:{port}{path}";
                    sb.AppendFormat("<div class=\"address-item\">{0}</div>", WebUtility.HtmlEncode(httpUrl));
                    sb.AppendFormat("<div class=\"address-item\">{0}</div>", WebUtility.HtmlEncode(ippUrl));
                }
                sb.Append("</div>");
            }
            else
            {
                var displayPrefix = GetDisplayBasePrefix() ?? basePrefix;
                sb.AppendFormat("<p style=\"margin-bottom:10px;color:#6c757d;\">监听地址：</p>");
                sb.AppendFormat("<div class=\"address-list\"><div class=\"address-item\">{0}</div></div>", WebUtility.HtmlEncode(displayPrefix));
            }
            sb.Append("</div>");

            // 服务器信息部分
            var serverVersion = Assembly.GetExecutingAssembly().GetName()?.Version;
            var versionText = serverVersion == null ? "-" : $"{serverVersion.Major}.{serverVersion.Minor}.{serverVersion.Build}";
            var uptime = DateTime.Now - _startedAt;
            var uptimeText = uptime.TotalDays >= 1
                ? $"{(int)uptime.TotalDays} 天 {uptime.Hours} 小时"
                : (uptime.TotalHours >= 1
                    ? $"{(int)uptime.TotalHours} 小时 {uptime.Minutes} 分钟"
                    : $"{Math.Max(1, (int)uptime.TotalMinutes)} 分钟");

            sb.Append("<div class=\"section\">");
            sb.Append("<h2>服务器信息</h2>");
            sb.Append("<table class=\"info-table\"><tbody>");
            sb.AppendFormat("<tr><td class=\"info-label\">服务版本</td><td data-label=\"服务版本\">IPP Server v{0}</td></tr>", WebUtility.HtmlEncode(versionText));
            sb.AppendFormat("<tr><td class=\"info-label\">主机名</td><td data-label=\"主机名\">{0}（{0}.local）</td></tr>", WebUtility.HtmlEncode(Environment.MachineName));
            sb.AppendFormat("<tr><td class=\"info-label\">运行时长</td><td data-label=\"运行时长\">{0}</td></tr>", WebUtility.HtmlEncode(uptimeText));
            sb.AppendFormat("<tr><td class=\"info-label\">监听端口</td><td data-label=\"监听端口\">{0}</td></tr>", port);
            sb.AppendFormat("<tr><td class=\"info-label\">服务状态</td><td data-label=\"服务状态\">{0}</td></tr>", ippRunning ? "运行中" : "已停止");
            sb.Append("</tbody></table>");
            sb.Append("</div>");

            // 已共享的打印机部分
            sb.Append("<div class=\"section\">");
            sb.Append("<h2>已共享的打印机</h2>");
            if (_config.QueueToPrinter.Count == 0)
            {
                sb.Append("<div class=\"empty-state\"><p>当前尚未配置任何队列。请在管理控制台中添加本地打印机。</p></div>");
            }
            else
            {
                string driverUnsupportedReason;
                var canExportDriver = Printing.DriverPackageExporter.IsSupported(out driverUnsupportedReason);

                sb.Append("<table><thead><tr>");
                sb.Append("<th style=\"width:88px;\">队列</th>");
                sb.Append("<th style=\"width:96px;\">打印机</th>");
                sb.Append("<th style=\"width:68px;\">状态</th>");
                sb.Append("<th style=\"width:44px;\">排队</th>");
                sb.Append("<th>客户端 URI 示例</th>");
                sb.Append("<th style=\"white-space:nowrap;\">操作</th>");
                sb.Append("</tr></thead><tbody>");

                foreach (var kvp in _config.QueueToPrinter)
                {
                    var queueRaw = kvp.Key;
                    var printerRaw = kvp.Value;
                    var queue = WebUtility.HtmlEncode(queueRaw);
                    var printer = WebUtility.HtmlEncode(printerRaw);
                    var safeQueue = queueRaw.Replace("'", "\\'").Replace("\"", "&quot;");
                    var safePrinter = printerRaw.Replace("'", "\\'").Replace("\"", "&quot;");

                    // 打印机实时状态（缺纸/卡纸/脱机等异常直接显示给用户）
                    var stateText = "空闲";
                    var stateClass = "sb-idle";
                    try
                    {
                        var stateSnapshot = Diagnostics.PrinterStatusProvider.Get(printerRaw);
                        if (stateSnapshot.State == 4)
                        {
                            stateText = "打印中";
                            stateClass = "sb-busy";
                        }
                        else if (stateSnapshot.State == 5)
                        {
                            stateText = "异常";
                            stateClass = "sb-error";
                        }
                    }
                    catch
                    {
                        // 查询失败按空闲展示
                    }

                    // 当前排队作业数
                    var pendingCount = 0;
                    try
                    {
                        if (_completedJobs.TryGetValue(queueRaw, out var queueJobs) && queueJobs != null)
                        {
                            lock (queueJobs)
                            {
                                pendingCount = queueJobs.Count(j => j.JobState >= 3 && j.JobState <= 6);
                            }
                        }
                    }
                    catch
                    {
                        // 忽略
                    }

                    // 下载入口（服务端已按队列名生成，客户端直接点击）
                    var ppdUrl = $"{path}api/ppd/{queueRaw}";
                    var driverUrl = $"{path}api/driver/{queueRaw}";
                    var driverButton = canExportDriver
                        ? $"<a class=\"btn btn-sm btn-driver\" href=\"{WebUtility.HtmlEncode(driverUrl)}\" title=\"下载驱动包（实验性功能，含一键安装脚本）\">驱动</a>"
                        : $"<button class=\"btn btn-sm\" disabled title=\"{WebUtility.HtmlEncode(driverUnsupportedReason ?? "当前系统不支持导出驱动包")}\">驱动</button>";

                    // 示例 URI：监听所有网卡且多 IP 时按 IP 展开
                    var uriSamples = new List<string>();
                    if (isListenAll && localIps.Count > 1)
                    {
                        foreach (var ip in localIps)
                        {
                            if (!string.IsNullOrWhiteSpace(ip))
                            {
                                uriSamples.Add($"http://{ip}:{port}{path}{queueRaw}");
                            }
                        }
                    }
                    else
                    {
                        var sampleBase = GetDisplayBasePrefix();
                        if (string.IsNullOrWhiteSpace(sampleBase))
                        {
                            sampleBase = NormalizeBasePrefix(_config.BasePrefix ?? string.Empty);
                        }

                        if (!string.IsNullOrWhiteSpace(sampleBase) && sampleBase.EndsWith("/", StringComparison.Ordinal))
                        {
                            sampleBase = sampleBase.TrimEnd('/');
                        }

                        uriSamples.Add(string.IsNullOrWhiteSpace(sampleBase)
                            ? BuildPrinterUri(queueRaw)
                            : $"{sampleBase}/{queueRaw}");
                    }

                    var rowIndex = 0;
                    foreach (var uri in uriSamples)
                    {
                        var uriDisplay = WebUtility.HtmlEncode(uri);
                        var safeSample = uri.Replace("'", "\\'").Replace("\"", "&quot;");
                        var messageDiv = rowIndex == 0 ? $"<div id=\"test-msg-{queue}\" class=\"test-msg\"></div>" : string.Empty;

                        var actions = "<div class=\"btn-group actions-cell\">"
                            + $"<button class=\"btn btn-sm\" onclick=\"testPrint('{safeQueue}','{safePrinter}')\" title=\"打印一张系统测试页\">测试</button>"
                            + $"<button class=\"btn btn-upload btn-sm\" onclick=\"openUpload('{safeQueue}','{safePrinter}')\" title=\"上传文件直接打印\">上传</button>"
                            + $"<button class=\"btn btn-copy btn-sm\" onclick=\"copyUri('{safeSample}','{safeQueue}')\" title=\"复制该队列的客户端地址\">复制</button>"
                            + $"<a class=\"btn btn-sm btn-ppd\" href=\"{WebUtility.HtmlEncode(ppdUrl)}\" title=\"下载 PPD（Linux / macOS 图形界面按 PPD 安装）\">PPD</a>"
                            + driverButton
                            + "</div>"
                            + messageDiv;

                        sb.AppendFormat(
                            "<tr><td data-label=\"队列路径\"><code>{0}</code></td><td data-label=\"打印机\">{1}</td><td data-label=\"状态\"><span class=\"status-badge {2}\">{3}</span></td><td data-label=\"排队作业\">{4}</td><td data-label=\"客户端 URI\"><code>{5}</code></td><td data-label=\"操作\">{6}</td></tr>",
                            queue, printer, stateClass, stateText, pendingCount, uriDisplay, actions);

                        rowIndex++;
                    }
                }

                sb.Append("</tbody></table>");
            }
            sb.Append("</div>");


            // 本机已安装打印机部分
            sb.Append("<div class=\"section\">");
            sb.Append("<h2>本机已安装打印机</h2>");
            var physicalPrinters = PrinterFilter.GetPhysicalPrinters();
            if (physicalPrinters.Count == 0)
            {
                sb.Append("<div class=\"empty-state\"><p>未检测到任何物理打印机。</p></div>");
            }
            else
            {
                sb.Append("<ul>");
                foreach (string printer in physicalPrinters)
                {
                    sb.AppendFormat("<li>{0}</li>", WebUtility.HtmlEncode(printer));
                }
                sb.Append("</ul>");
            }
            sb.Append("</div>");

            // 客户端连接指引（按操作系统分页）
            var guideBase = GetDisplayBasePrefix();
            if (string.IsNullOrWhiteSpace(guideBase))
            {
                guideBase = NormalizeBasePrefix(_config.BasePrefix ?? string.Empty);
            }
            if (string.IsNullOrWhiteSpace(guideBase))
            {
                var guideIp = localIps.FirstOrDefault(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal)) ?? localIps.FirstOrDefault() ?? "服务器IP";
                guideBase = $"http://{guideIp}:{port}{path}";
            }
            if (guideBase.EndsWith("/", StringComparison.Ordinal))
            {
                guideBase = guideBase.TrimEnd('/');
            }

            var guideHttp = WebUtility.HtmlEncode($"{guideBase}/队列名称");
            var guideIpp = WebUtility.HtmlEncode($"{guideBase.Replace("http://", "ipp://").Replace("https://", "ipps://")}/队列名称");

            sb.Append("<div class=\"section\">");
            sb.Append("<h2>客户端连接指引</h2>");
            sb.Append("<p style=\"color:#6c757d;margin-bottom:16px;\">客户端无需安装本程序。Windows 需安装打印机驱动；Linux（麒麟/UOS）与 macOS 可直接无驱动（IPP Everywhere）打印。</p>");

            sb.Append("<div class=\"tabs\">");
            sb.Append("<div class=\"tab active\" onclick=\"switchGuideTab('windows', this)\">🪟 Windows</div>");
            sb.Append("<div class=\"tab\" onclick=\"switchGuideTab('linux', this)\">🐧 Linux（麒麟 / UOS）</div>");
            sb.Append("<div class=\"tab\" onclick=\"switchGuideTab('macos', this)\">🍎 macOS</div>");
            sb.Append("</div>");

            // Windows
            sb.Append("<div class=\"tab-pane active\" id=\"guide-windows\">");
            sb.Append("<ol>");
            sb.Append("<li>在客户端安装与主机端<strong>一致的打印机驱动</strong>（GDI 打印机必须安装驱动才能输出）。</li>");
            sb.Append("<li>打开「控制面板 → 设备和打印机 → 添加打印机」。</li>");
            sb.Append("<li>选择「我需要的打印机不在列表中」→「按名称选择共享打印机」。</li>");
            sb.AppendFormat("<li>输入 HTTP 地址：<code>{0}</code>（把「队列名称」换成上表中的队列）。</li>", guideHttp);
            sb.Append("<li>选择已安装的驱动并完成添加，然后打印测试页。</li>");
            sb.Append("</ol>");
            sb.Append("<p class=\"tip\">提示：Windows 自带的 IPP 客户端对第三方 IPP 服务支持有限，建议使用「HTTP 地址 + 已装驱动」的方式；也可直接用上表的「驱动包」一键安装。</p>");
            sb.Append("</div>");

            // Linux
            sb.Append("<div class=\"tab-pane\" id=\"guide-linux\">");
            sb.Append("<p class=\"step-title\">方式一：图形界面（推荐）</p>");
            sb.Append("<ol>");
            sb.Append("<li>打开「系统设置 → 打印机」，点击「添加」。</li>");
            sb.Append("<li>在自动查找列表中选择本机广播出的打印机（依赖 mDNS 自动发现）。</li>");
            sb.Append("<li>驱动选择「IPP Everywhere」或无驱动选项，不要选 PostScript / PCL 通用驱动。</li>");
            sb.Append("<li>添加完成后打印测试页。</li>");
            sb.Append("</ol>");
            sb.Append("<p class=\"step-title\">方式二：命令行</p>");
            sb.AppendFormat("<pre>sudo lpadmin -p 队列名称 -E -v {0} -m everywhere\nlp -d 队列名称 /usr/share/cups/data/testprint</pre>", guideIpp);
            sb.Append("<p class=\"tip\">若图形界面只能「提供 PPD 文件」，可下载上表中的 PPD 再安装（服务端按 PDF 渲染，兼容性最好）。</p>");
            sb.Append("</div>");

            // macOS
            sb.Append("<div class=\"tab-pane\" id=\"guide-macos\">");
            sb.Append("<p class=\"step-title\">方式一：图形界面（推荐）</p>");
            sb.Append("<ol>");
            sb.Append("<li>打开「系统设置 → 打印机与扫描仪」，点击「+」。</li>");
            sb.Append("<li>在「默认（Bonjour）」标签页中选择发现的打印机。</li>");
            sb.Append("<li>「使用」选择「IPP Everywhere」（可能显示为「厂家 型号」），不要选通用 PostScript 驱动。</li>");
            sb.Append("<li>添加完成后打印测试页。</li>");
            sb.Append("</ol>");
            sb.Append("<p class=\"step-title\">方式二：命令行</p>");
            sb.AppendFormat("<pre>lpadmin -p 队列名称 -E -v {0} -m everywhere</pre>", guideIpp);
            sb.Append("</div>");

            sb.Append("<p class=\"tip\" style=\"margin-top:14px;\">若客户端无法自动发现：请确认与服务器在同一网段，并放行 UDP 5353（mDNS）与 TCP 631（IPP）。</p>");
            sb.Append("</div>");

            sb.Append("<script>function switchGuideTab(id, el){document.querySelectorAll('.tab-pane').forEach(function(p){p.classList.remove('active');});document.querySelectorAll('.tab').forEach(function(t){t.classList.remove('active');});var pane=document.getElementById('guide-'+id);if(pane){pane.classList.add('active');}if(el){el.classList.add('active');}}</script>");


            // 常见问题（面向普通用户，减少重复询问）
            sb.Append("<div class=\"section\">");
            sb.Append("<h2>常见问题</h2>");
            sb.Append("<div class=\"faq\">");
            sb.Append("<p class=\"faq-q\">Q：提交打印后没有出纸，客户端一直显示「正在打印」？</p>");
            sb.Append("<p class=\"faq-a\">先看上方「已共享的打印机」中该队列的状态：显示「异常」表示打印机缺纸、卡纸、脱机或门未关好，处理后再试；显示「空闲」但队列「排队」数不为 0，说明前面还有其他人的任务在等待。</p>");
            sb.Append("<p class=\"faq-q\">Q：作业完成后为什么很快就从列表里消失了？</p>");
            sb.Append("<p class=\"faq-a\">这是正常行为。作业完成后会保留约 2 分钟供客户端确认最终状态，随后自动清理，避免列表长期堆积。</p>");
            sb.Append("<p class=\"faq-q\">Q：Linux / 麒麟 / UOS 上自动发现找不到这台打印机？</p>");
            sb.Append("<p class=\"faq-a\">确认客户端与服务器在同一网段，并且防火墙放行 UDP 5353（mDNS）与 TCP 631（IPP）；也可以在添加打印机时直接填入上方表格中的 IPP 地址。</p>");
            sb.Append("<p class=\"faq-q\">Q：Windows 客户端添加后打印没反应？</p>");
            sb.Append("<p class=\"faq-a\">Windows 需要安装与主机端一致的打印机驱动。可直接点击上表中的「驱动包」按钮下载并运行其中的 install.cmd（需以管理员身份运行），它会同时完成驱动安装与打印机创建。</p>");
            sb.Append("<p class=\"faq-q\">Q：同时有多个人打印会冲突吗？</p>");
            sb.Append("<p class=\"faq-a\">不会。同一台打印机的作业会按提交顺序串行排队，「排队」列显示当前等待数量，`0` 表示没有等待。</p>");
            sb.Append("</div>");
            sb.Append("</div>");

            // 上传打印模态框
            sb.Append("<div class=\"modal\" id=\"uploadModal\">");
            sb.Append("<div class=\"modal-box\">");
            sb.Append("<h3>上传并打印</h3>");
            sb.Append("<p class=\"modal-sub\" id=\"uploadTarget\"></p>");
            sb.Append("<input type=\"file\" id=\"uploadFile\" accept=\".pdf,.pwg,.urf,.prn,.txt,.md,.csv,.log,.png,.jpg,.jpeg,.bmp,.gif,.tif,.tiff\">");
            sb.Append("<div class=\"modal-hint\">支持 PDF、图片（JPG/PNG/BMP/GIF/TIFF）、PWG Raster、Apple URF、纯文本。Office 文档请先另存为 PDF。单文件上限 50 MB。</div>");
            sb.Append("<div id=\"uploadResult\" class=\"test-msg\"></div>");
            sb.Append("<div class=\"modal-actions\">");
            sb.Append("<button class=\"btn btn-cancel\" onclick=\"closeUpload()\">取消</button>");
            sb.Append("<button class=\"btn\" id=\"uploadSubmit\" onclick=\"submitUpload()\">开始上传</button>");
            sb.Append("</div></div></div>");

            sb.Append("<script>");
            sb.Append("var uploadQueue='',uploadPrinter='';");
            sb.Append("function openUpload(q,p){uploadQueue=q;uploadPrinter=p;document.getElementById('uploadTarget').textContent='目标：'+p+'（队列 '+q+'）';var r=document.getElementById('uploadResult');r.style.display='none';r.textContent='';document.getElementById('uploadFile').value='';document.getElementById('uploadModal').classList.add('show');}");
            sb.Append("function closeUpload(){document.getElementById('uploadModal').classList.remove('show');}");
            sb.Append("function submitUpload(){var input=document.getElementById('uploadFile');if(!input.files||!input.files.length){alert('请先选择要打印的文件');return;}var file=input.files[0];var btn=document.getElementById('uploadSubmit');var res=document.getElementById('uploadResult');btn.disabled=true;btn.textContent='上传中…';res.className='test-msg';res.style.display='none';fetch('api/upload/'+encodeURIComponent(uploadQueue),{method:'POST',headers:{'Content-Type':file.type||'application/octet-stream','X-File-Name':encodeURIComponent(file.name)},body:file}).then(function(r){return r.json();}).then(function(d){btn.disabled=false;btn.textContent='开始上传';res.className='test-msg '+(d.success?'success':'error');res.textContent=d.message||(d.success?'已提交打印':'上传失败');res.style.display='block';if(d.success){setTimeout(function(){closeUpload();location.reload();},2500);}}).catch(function(e){btn.disabled=false;btn.textContent='开始上传';res.className='test-msg error';res.textContent='上传失败：'+e.message;res.style.display='block';});}");
            sb.Append("document.getElementById('uploadModal').addEventListener('click',function(e){if(e.target===this){closeUpload();}});");
            sb.Append("</script>");
            sb.Append("<footer><small>IPP Server &copy; ")
              .Append(DateTime.Now.Year)
              .Append("</small></footer>");
            sb.Append("</div></div>");
            sb.Append("</body></html>");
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

        /// <summary>
        /// 启动时清理过期的作业缓存文件。
        /// payload 里是用户文档原文，既占空间也不该长期留存，只保留最近 2 天（供"重打"用）。
        /// </summary>
        private void CleanupJobCacheDirectory()
        {
            try
            {
                var cutoff = DateTime.Now.AddDays(-2);
                foreach (var file in Directory.GetFiles(_jobCacheDirectory, "payload-*"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                        {
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                        // 单个文件删除失败忽略
                    }
                }
            }
            catch
            {
                // 清理失败不影响启动
            }
        }
        private string TryPersistJobPayload(int jobId, byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return null;
            }
            if (data.LongLength > MaxReplayJobSizeBytes)
            {
                return null;
            }
            try
            {
                Directory.CreateDirectory(_jobCacheDirectory);
                var fileName = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{jobId}.ippjob";
                var path = Path.Combine(_jobCacheDirectory, fileName);
                File.WriteAllBytes(path, data);
                return path;
            }
            catch (Exception ex)
            {
                Log($"保存作业缓存失败：job-id={jobId}, error={ex.Message}");
                return null;
            }
        }

        private void CleanupJobResources(CompletedJob job)
        {
            if (job == null)
            {
                return;
            }

            _jobIdToQueue.TryRemove(job.JobId, out _);

            if (!string.IsNullOrEmpty(job.PayloadPath))
            {
                try
                {
                    if (File.Exists(job.PayloadPath))
                    {
                        File.Delete(job.PayloadPath);
                    }
                }
                catch (Exception ex)
                {
                    Log($"删除作业缓存失败：job-id={job.JobId}, error={ex.Message}");
                }
            }
        }

        private bool TryGetJobList(int jobId, out string queueName, out List<CompletedJob> jobList)
        {
            jobList = null;
            queueName = null;
            
            if (!_jobIdToQueue.TryGetValue(jobId, out queueName))
            {
                return false;
            }
            
            if (!_completedJobs.TryGetValue(queueName, out jobList))
            {
                return false;
            }
            
            return true;
        }

        private (bool Success, string Message) StopJobInternal(int jobId, bool deleteRecord)
        {
            if (!TryGetJobList(jobId, out var queueName, out var jobList))
            {
                return (false, "未找到指定作业");
            }

            CompletedJob targetJob = null;
            var jobListChanged = false;
            lock (jobList)
            {
                targetJob = jobList.FirstOrDefault(j => j.JobId == jobId);
                if (targetJob == null)
                {
                    return (false, "作业记录已不存在");
                }

                if (!deleteRecord && targetJob.JobState == 9)
                {
                    return (false, "作业已完成，无法停止");
                }

                if (deleteRecord)
                {
                    jobList.Remove(targetJob);
                    _jobIdToQueue.TryRemove(jobId, out _);
                    jobListChanged = true;
                }
                else
                {
                    targetJob.JobState = 7; // canceled
                    targetJob.CompletedTime = DateTime.Now;
                    targetJob.ErrorMessage = "管理员手动停止作业";
                    targetJob.ProcessingHoldUntil = DateTime.Now.AddSeconds(CompletedJobVisibleSeconds);
                    jobListChanged = true;
                }
            }

            if (jobListChanged)
            {
                PersistJobHistory();
            }

            if (_jobCancellationTokens.TryGetValue(jobId, out var cts))
            {
                cts.Cancel();
            }

            if (deleteRecord)
            {
                CleanupJobResources(targetJob);
                return (true, "已删除作业记录");
            }

            return (true, "已发送停止指令");
        }

        private async Task<(bool Success, string Message)> StopJobAsync(int jobId)
        {
            return await Task.FromResult(StopJobInternal(jobId, deleteRecord: false)).ConfigureAwait(false);
        }

        private async Task<(bool Success, string Message)> DeleteJobAsync(int jobId)
        {
            return await Task.FromResult(StopJobInternal(jobId, deleteRecord: true)).ConfigureAwait(false);
        }

        private async Task<(bool Success, string Message)> ReplayJobAsync(int jobId)
        {
            if (!TryGetJobList(jobId, out var queueName, out var jobList))
            {
                return (false, "未找到指定作业");
            }

            CompletedJob targetJob;
            lock (jobList)
            {
                targetJob = jobList.FirstOrDefault(j => j.JobId == jobId);
                if (targetJob == null)
                {
                    return (false, "作业记录已不存在");
                }
            }

            if (!targetJob.CanReplay || string.IsNullOrEmpty(targetJob.PayloadPath) || !File.Exists(targetJob.PayloadPath))
            {
                return (false, "该作业不支持重打或缓存已过期");
            }

            byte[] payload;
            try
            {
                payload = await Task.Run(() => File.ReadAllBytes(targetJob.PayloadPath)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (false, $"读取作业缓存失败：{ex.Message}");
            }

            var replayJobId = await StartManualPrintJobAsync(
                queueName,
                targetJob.PrinterName,
                payload,
                targetJob.JobName ?? "(未指定)",
                targetJob.UserName ?? "管理员重打",
                targetJob.DocumentFormat,
                targetJob.PayloadPath,
                targetJob.OrientationRequested,
                $"{targetJob.ClientIp} / Web").ConfigureAwait(false);

            return (true, $"已提交重打任务（新作业ID：{replayJobId}）");
        }

        private async Task<int> StartManualPrintJobAsync(
            string queueName,
            string printerName,
            byte[] documentData,
            string originalJobName,
            string userName,
            string documentFormat,
            string payloadPath,
            int? orientationRequested,
            string clientIp)
        {
            if (documentData == null || documentData.Length == 0)
            {
                throw new InvalidOperationException("重打数据为空，无法提交打印任务");
            }

            var queueLock = GetPrinterLock(printerName);
            var lockAcquired = false;
            CancellationTokenSource timeoutCts = null;

            try
            {
                // 手动重打同样遵守打印机串行与等待超时
                if (!await queueLock.WaitAsync(QueueWaitTimeout, _cts.Token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"打印机 [{printerName}] 繁忙，等待超过 {QueueWaitTimeout.TotalSeconds:F0} 秒");
                }
                lockAcquired = true;

                timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeoutCts.CancelAfter(PrintJobTimeout);

                var jobId = Interlocked.Increment(ref _nextJobId);
                var printerUri = BuildPrinterUri(queueName);
                var job = new CompletedJob
                {
                    JobId = jobId,
                    JobState = 5,
                    JobUri = printerUri.TrimEnd('/') + $"/{jobId}",
                    JobName = $"{originalJobName ?? "(未指定)"} (重打)",
                    UserName = $"{userName ?? "Web管理员"} (重打)",
                    ClientIp = clientIp ?? "WebAdmin",
                    QueueName = queueName,
                    PrinterName = printerName,
                    DocumentFormat = documentFormat,
                    DocumentSizeBytes = documentData.LongLength,
                    OrientationRequested = orientationRequested,
                    CreatedTime = DateTime.Now,
                    CompletedTime = DateTime.MaxValue,
                    ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds),
                    PayloadPath = payloadPath,
                    CanReplay = !string.IsNullOrEmpty(payloadPath) && File.Exists(payloadPath),
                    ErrorMessage = string.Empty
                };

                var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                var jobListChanged = false;
                lock (jobList)
                {
                    jobList.Add(job);
                    jobListChanged = true;
                    jobListChanged |= CleanupCompletedJobs(jobList, DateTime.Now);
                }
                if (jobListChanged)
                {
                    PersistJobHistory();
                }

                _jobIdToQueue[jobId] = queueName;
                _jobCancellationTokens[jobId] = timeoutCts;

                var docName = $"ADMIN-REPLAY-{DateTime.Now:yyyyMMddHHmmss}";
                StartPrintWorker(job, documentData, printerName, docName, queueName, job.ClientIp, queueLock, true, timeoutCts, jobList);
                return jobId;
            }
            catch
            {
                timeoutCts?.Dispose();
                if (lockAcquired)
                {
                    queueLock.Release();
                }
                throw;
            }
        }

        private void StartPrintWorker(
            CompletedJob job,
            byte[] documentData,
            string printerName,
            string docName,
            string queueName,
            string clientIp,
            SemaphoreSlim queueLock,
            bool releaseLock,
            CancellationTokenSource timeoutCts,
            List<CompletedJob> jobList)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var printStartTime = DateTime.Now;
                    int spoolerJobId = 0;
                    try
                    {
                        // PDF：服务端渲染后用本机驱动打印（客户端无需安装驱动）
                        if (IsPdfPayload(documentData))
                        {
                            var pages = Printing.PdfRenderer.PrintPdf(documentData, printerName, docName, 300, Log, job.OrientationRequested);
                            spoolerJobId = 0;
                            Log($"[{clientIp}] PDF 服务端渲染完成：job-id={job.JobId}, {pages} 页 → 已提交打印机");
                        }
                        else if (Printing.UrfRasterRenderer.IsUrf(documentData))
                        {
                            var pages = Printing.UrfRasterRenderer.PrintUrf(documentData, printerName, docName, Log, job.OrientationRequested);
                            spoolerJobId = 0;
                            Log($"[{clientIp}] URF（Apple Raster）解码打印完成：job-id={job.JobId}, {pages} 页 → 已提交打印机");
                        }
                        else if (IsPwgRasterPayload(documentData))
                        {
                            var pages = Printing.PwgRasterRenderer.PrintPwg(documentData, printerName, docName, Log, job.OrientationRequested);
                            spoolerJobId = 0;
                            Log($"[{clientIp}] PWG Raster 解码打印完成：job-id={job.JobId}, {pages} 页 → 已提交打印机");
                        }
                        else
                        {
                            // GDI(主机型)打印机不理解 PostScript/PCL/ESC-P：
                            // 直通只会让数据变成"打印机看不懂的垃圾"，作业永远卡在"正在打印"。
                            // 明确报错，让客户端知道要改用无驱动（PDF/PWG/URF）方式。
                            var payloadKind = Printing.PayloadInspector.Inspect(documentData).Kind;
                            if (payloadKind == "PostScript" || payloadKind == "PCL" || payloadKind == "ESC/P")
                            {
                                var printerKind = Diagnostics.PrinterKindDetector.DetectCached(printerName);
                                if (printerKind.IsHostBased)
                                {
                                    throw new NotSupportedException(
                                        $"打印机 [{printerName}] 是主机型(GDI)打印机，无法直接解释 {payloadKind} 数据。"
                                        + "请在客户端改用无驱动方式（IPP Everywhere / AirPrint，服务端会渲染 PDF/PWG/URF）。");
                                }
                            }

                            spoolerJobId = WindowsPrinterDispatcher.SendToPrinter(printerName, documentData, docName, timeoutCts.Token);
                        }
                    }
                    finally
                    {
                        // 队列锁只保护"写入 spooler"这一段。
                        // 若等作业保留窗口结束才释放，队列会被锁住整个窗口，后续作业全部阻塞。
                        if (releaseLock)
                        {
                            releaseLock = false;
                            try { queueLock?.Release(); } catch { }
                        }
                    }
                    var writeDuration = (DateTime.Now - printStartTime).TotalSeconds;

                    // 轮询 spooler 中该作业的真实状态。
                    // 写进队列 ≠ 打印完成：缺纸、卡纸、脱机都必须反映到 job-state，
                    // 否则客户端会在打印机根本没出纸的情况下看到"已完成"。
                    var finished = spoolerJobId == 0;   // 渲染路径已由驱动完成提交
                    string problem = null;
                    var pollDeadline = DateTime.UtcNow.AddSeconds(90);
                    while (spoolerJobId > 0 && DateTime.UtcNow < pollDeadline && !timeoutCts.IsCancellationRequested)
                    {
                        // 缺纸/卡纸/脱机体现在"打印机状态"上，而不是"作业状态"上
                        var printerStatus = WindowsPrinterDispatcher.QueryPrinterStatus(printerName);
                        if ((printerStatus & WindowsPrinterDispatcher.PrinterProblemMask) != 0)
                        {
                            problem = DescribePrinterProblem(printerStatus);
                            break;
                        }

                        var spoolerState = WindowsPrinterDispatcher.QueryJobState(printerName, spoolerJobId);

                        if (spoolerState == null)
                        {
                            // 作业已从队列消失：通常是打印完并被清理
                            finished = true;
                            break;
                        }

                        if (spoolerState.IsFinished)
                        {
                            finished = true;
                            break;
                        }

                        if (spoolerState.HasProblem)
                        {
                            problem = DescribeSpoolerProblem(spoolerState);
                            break;
                        }

                        await Task.Delay(500).ConfigureAwait(false);
                    }

                    if (spoolerJobId > 0 && !finished && problem == null)
                    {
                        // 超时也必须给出结论：留在 processing 会让作业永远出现在 Get-Jobs 里，
                        // 客户端作业就永远不消失（实测缺纸时卡死）。
                        problem = "打印机未在 90 秒内确认完成（可能缺纸、卡纸或脱机）";
                    }

                    var stateUpdated = false;
                    lock (jobList)
                    {
                        if (job.JobState == 5)
                        {
                            if (problem != null)
                            {
                                job.JobState = 6;   // processing-stopped：需要人工干预
                                job.ErrorMessage = problem;
                            }
                            else
                            {
                                job.JobState = 9;   // completed
                            }

                            job.CompletedTime = DateTime.Now;
                            job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                            stateUpdated = true;
                        }
                    }

                    if (problem != null)
                    {
                        Log($"[{clientIp}] 打印异常：job-id={job.JobId}, {problem}");
                    }
                    else if (finished)
                    {
                        Log($"[{clientIp}] 打印完成：job-id={job.JobId}, 写入耗时={writeDuration:F2} 秒");
                    }
                    else
                    {
                        Log($"[{clientIp}] 打印状态未知（轮询 90 秒超时）：job-id={job.JobId}, 队列作业号={spoolerJobId}");
                    }

                    if (stateUpdated)
                    {
                        PersistJobHistory();
                    }
                    ExtendQueueProcessingHold(queueName);

                    await Task.Delay(TimeSpan.FromSeconds(CompletedJobVisibleSeconds)).ConfigureAwait(false);
                    var removedByCleanup = false;
                    lock (jobList)
                    {
                        removedByCleanup = CleanupCompletedJobs(jobList, DateTime.Now);
                    }
                    if (removedByCleanup)
                    {
                        PersistJobHistory();
                    }

                    Log($"[{clientIp}] 作业已从列表移除：job-id={job.JobId}, 打印机={printerName}"
                        + $"（保留 {CompletedJobVisibleSeconds} 秒供客户端查询后清理）");
                }
                catch (OperationCanceledException)
                {
                    lock (jobList)
                    {
                        job.JobState = 7;
                        job.CompletedTime = DateTime.Now;
                        job.ErrorMessage = "作业已取消";
                        job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                    }
                    PersistJobHistory();
                    ExtendQueueProcessingHold(queueName);
                    Log($"[{clientIp}] 打印任务被取消：job-id={job.JobId}");
                }
                catch (Exception ex)
                {
                    lock (jobList)
                    {
                        job.JobState = 6;
                        job.CompletedTime = DateTime.Now;
                        job.ErrorMessage = ex.Message;
                        job.ProcessingHoldUntil = DateTime.Now.AddMilliseconds(ProcessingStateHoldMilliseconds);
                    }
                    PersistJobHistory();
                    ExtendQueueProcessingHold(queueName);
                    Log($"[{clientIp}] 打印任务失败：job-id={job.JobId}, 错误={ex.Message}");
                }
                finally
                {
                    _jobCancellationTokens.TryRemove(job.JobId, out _);
                    timeoutCts?.Dispose();
                    if (releaseLock)
                    {
                        queueLock?.Release();
                    }
                }
            });
        }

        /// <summary>把 spooler 的状态位翻译成可读原因</summary>
        /// <summary>把打印机整体状态位翻译成可读原因</summary>
        private static string DescribePrinterProblem(uint status)
        {
            var parts = new List<string>();
            if ((status & WindowsPrinterDispatcher.PrinterStatusPaperOut) != 0) parts.Add("缺纸");
            if ((status & WindowsPrinterDispatcher.PrinterStatusPaperJam) != 0) parts.Add("卡纸");
            if ((status & WindowsPrinterDispatcher.PrinterStatusOffline) != 0) parts.Add("打印机脱机");
            if ((status & WindowsPrinterDispatcher.PrinterStatusDoorOpen) != 0) parts.Add("打印机门未关");
            if ((status & WindowsPrinterDispatcher.PrinterStatusError) != 0) parts.Add("打印机错误");
            if ((status & WindowsPrinterDispatcher.PrinterStatusUserIntervention) != 0) parts.Add("需要人工干预");

            return parts.Count == 0 ? "打印机状态异常" : string.Join("；", parts);
        }


        /// <summary>把数据前 N 字节转成可读文本（控制字符转义），用于诊断</summary>
        private static string DescribeBytes(byte[] data, int count)
        {
            if (data == null || data.Length == 0)
            {
                return "(空)";
            }

            var sb = new System.Text.StringBuilder();
            var limit = Math.Min(count, data.Length);
            for (var i = 0; i < limit; i++)
            {
                var b = data[i];
                if (b == 0x0A) sb.Append("\\n");
                else if (b == 0x0D) sb.Append("\\r");
                else if (b == 0x0C) sb.Append("\\f");
                else if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
                else sb.Append("." + b.ToString("X2"));
            }

            return sb.ToString();
        }

        /// <summary>载荷是否为 PWG Raster（同步字 RaS2 / 2SaR）——CUPS 无驱动驱动默认发这个</summary>
        private static bool IsPwgRasterPayload(byte[] data)
        {
            return data != null && data.Length >= 4
                   && ((data[0] == 0x52 && data[1] == 0x61 && data[2] == 0x53 && data[3] == 0x32)
                       || (data[0] == 0x32 && data[1] == 0x53 && data[2] == 0x61 && data[3] == 0x52));
        }

        /// <summary>载荷是否为 PDF 原文（魔术字节 %PDF）——是则走服务端渲染</summary>
        private static bool IsPdfPayload(byte[] data)
        {
            return data != null && data.Length >= 4
                   && data[0] == 0x25 && data[1] == 0x50 && data[2] == 0x44 && data[3] == 0x46;
        }


        private static string DescribeSpoolerProblem(WindowsPrinterDispatcher.SpoolerJobState state)
        {
            var parts = new List<string>();
            if ((state.Status & WindowsPrinterDispatcher.JobStatusPaperOut) != 0) parts.Add("缺纸");
            if ((state.Status & WindowsPrinterDispatcher.JobStatusOffline) != 0) parts.Add("打印机脱机");
            if ((state.Status & WindowsPrinterDispatcher.JobStatusError) != 0) parts.Add("打印机错误");
            if ((state.Status & WindowsPrinterDispatcher.JobStatusBlockedDevQ) != 0) parts.Add("打印队列被阻塞");
            if ((state.Status & WindowsPrinterDispatcher.JobStatusUserIntervention) != 0) parts.Add("需要人工干预");
            if (!string.IsNullOrWhiteSpace(state.StatusText)) parts.Add(state.StatusText.Trim());

            return parts.Count == 0 ? "未知打印错误" : string.Join("；", parts);
        }


        private string BuildPrinterUri(string queueName)
        {
            var prefix = GetDisplayBasePrefix() ?? _config.BasePrefix ?? string.Empty;
            if (!prefix.EndsWith("/", StringComparison.Ordinal))
            {
                prefix += "/";
            }

            var trimmedQueue = string.IsNullOrWhiteSpace(queueName) ? string.Empty : queueName.Trim().Trim('/');
            return string.IsNullOrEmpty(trimmedQueue)
                ? prefix.TrimEnd('/')
                : $"{prefix.TrimEnd('/')}/{trimmedQueue}";
        }

        public string DisplayBasePrefix => GetDisplayBasePrefix();

        private string GetDisplayBasePrefix()
        {
            string basePrefix;
            lock (_configLock)
            {
                basePrefix = _config.BasePrefix;
            }
            return NormalizeBasePrefix(basePrefix);
        }

        private string NormalizeBasePrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return prefix;
            }

            var sanitized = prefix;
            var containsWildcardPlus = prefix.Contains("://+");
            var containsWildcardStar = prefix.Contains("://*");
            var containsWildcardAny = prefix.Contains("://0.0.0.0");
            if (containsWildcardPlus || containsWildcardStar)
            {
                sanitized = sanitized.Replace("://+", "://localhost").Replace("://*", "://localhost");
            }

            if (!Uri.TryCreate(sanitized, UriKind.Absolute, out var uri))
            {
                return prefix;
            }

            var host = uri.Host;
            var isWildcardHost = containsWildcardPlus || containsWildcardStar || containsWildcardAny ||
                                 host == "+" || host == "*" || host == "0.0.0.0";

            if (isWildcardHost)
            {
                var localIps = GetLocalIpAddresses();
                var preferred = localIps.FirstOrDefault(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal));
                host = preferred ?? localIps.FirstOrDefault() ?? "127.0.0.1";
            }

            var builder = new UriBuilder(uri)
            {
                Host = host
            };

            var normalized = builder.Uri.ToString();
            if (!normalized.EndsWith("/", StringComparison.Ordinal))
            {
                normalized += "/";
            }
            return normalized;
        }

        private void LoadJobHistory()
        {
            try
            {
                if (!File.Exists(_jobHistoryFile))
                {
                    return;
                }

                using (var stream = File.OpenRead(_jobHistoryFile))
                {
                    if (stream.Length == 0)
                    {
                        return;
                    }

                    var serializer = new DataContractJsonSerializer(typeof(List<CompletedJobSnapshot>));
                    if (!(serializer.ReadObject(stream) is List<CompletedJobSnapshot> snapshots) || snapshots.Count == 0)
                    {
                        return;
                    }

                    var now = DateTime.Now;
                    var maxId = 0;
                    foreach (var snapshot in snapshots)
                    {
                        if (snapshot == null || snapshot.JobId <= 0)
                        {
                            continue;
                        }

                        // 只恢复"已结束"的作业（9=completed / 7=canceled / 8=aborted）。
                        // 非终态说明是异常中断残留，恢复后会一直出现在 Get-Jobs 里，
                        // 客户端会以为还有作业没完成，从而提示"打印异常"（实测踩坑）。
                        if (snapshot.JobState != 9 && snapshot.JobState != 7 && snapshot.JobState != 8)
                        {
                            continue;
                        }

                        var queueName = string.IsNullOrWhiteSpace(snapshot.QueueName) ? "default" : snapshot.QueueName;
                        var job = new CompletedJob
                        {
                            JobId = snapshot.JobId,
                            JobState = snapshot.JobState,
                            JobUri = snapshot.JobUri,
                            JobName = snapshot.JobName,
                            UserName = snapshot.UserName,
                            ClientIp = snapshot.ClientIp,
                            QueueName = queueName,
                            PrinterName = snapshot.PrinterName,
                            DocumentFormat = snapshot.DocumentFormat,
                            DocumentSizeBytes = snapshot.DocumentSizeBytes,
                            OrientationRequested = snapshot.OrientationRequested,
                            PageCount = snapshot.PageCount,
                            PayloadPath = snapshot.PayloadPath,
                            CanReplay = snapshot.CanReplay && !string.IsNullOrEmpty(snapshot.PayloadPath) && File.Exists(snapshot.PayloadPath),
                            ErrorMessage = snapshot.ErrorMessage,
                            CompletedTime = snapshot.CompletedTime == default(DateTime) ? DateTime.MaxValue : snapshot.CompletedTime,
                            CreatedTime = snapshot.CreatedTime == default(DateTime) ? now : snapshot.CreatedTime,
                            ProcessingHoldUntil = now
                        };

                        // 使用当前前缀重新构建可访问的 URI，避免显示 localhost/+ 等占位符
                        if (string.IsNullOrWhiteSpace(job.JobUri) ||
                            job.JobUri.Contains("://+") ||
                            job.JobUri.Contains("://*") ||
                            job.JobUri.Contains("://localhost"))
                        {
                            job.JobUri = BuildPrinterUri(queueName).TrimEnd('/') + $"/{job.JobId}";
                        }

                        var jobList = _completedJobs.GetOrAdd(queueName, _ => new List<CompletedJob>());
                        lock (jobList)
                        {
                            if (jobList.All(j => j.JobId != job.JobId))
                            {
                                jobList.Add(job);
                            }
                        }

                        _jobIdToQueue[job.JobId] = queueName;
                        if (job.JobId > maxId)
                        {
                            maxId = job.JobId;
                        }
                    }

                    if (maxId >= _nextJobId)
                    {
                        _nextJobId = maxId + 1;
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"加载历史作业失败：{ex.Message}");
            }
        }

        private void PersistJobHistory()
        {
            try
            {
                var snapshots = new List<CompletedJobSnapshot>();
                foreach (var kvp in _completedJobs)
                {
                    var queueName = kvp.Key;
                    var jobList = kvp.Value;
                    lock (jobList)
                    {
                        foreach (var job in jobList)
                        {
                            snapshots.Add(new CompletedJobSnapshot
                            {
                                JobId = job.JobId,
                                JobState = job.JobState,
                                JobUri = job.JobUri,
                                JobName = job.JobName,
                                UserName = job.UserName,
                                ClientIp = job.ClientIp,
                                QueueName = queueName,
                                PrinterName = job.PrinterName,
                                DocumentFormat = job.DocumentFormat,
                                DocumentSizeBytes = job.DocumentSizeBytes,
                                OrientationRequested = job.OrientationRequested,
                                PageCount = job.PageCount,
                                PayloadPath = job.PayloadPath,
                                CanReplay = job.CanReplay,
                                ErrorMessage = job.ErrorMessage,
                                CompletedTime = job.CompletedTime,
                                CreatedTime = job.CreatedTime
                            });
                        }
                    }
                }

                var serializer = new DataContractJsonSerializer(typeof(List<CompletedJobSnapshot>));
                using (var ms = new MemoryStream())
                {
                    serializer.WriteObject(ms, snapshots);
                    lock (_jobHistoryLock)
                    {
                        File.WriteAllBytes(_jobHistoryFile, ms.ToArray());
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"保存作业历史失败：{ex.Message}");
            }
        }

        private bool CleanupCompletedJobs(List<CompletedJob> jobList, DateTime now)
        {
            if (jobList == null)
            {
                return false;
            }

            // 清理僵尸作业：早期版本在解析失败时会把作业永远留在 pending(3)，
            // 客户端 Get-Jobs 会一直看到"还有作业"，从而提示打印异常。
            var removed = false;
            var staleCutoff = now.AddMinutes(-10);
            var stale = jobList
                .Where(j => j.JobState == 3 && j.CreatedTime < staleCutoff)
                .ToList();

            foreach (var job in stale)
            {
                jobList.Remove(job);
                _jobIdToQueue.TryRemove(job.JobId, out _);
                CleanupJobResources(job);
                removed = true;
            }

            if (jobList.Count <= MaxJobsPerQueue)
            {
                return removed;
            }

            var removable = jobList
                .Where(j => j.JobState != 5)
                .OrderBy(j =>
                {
                    if (j.CompletedTime != DateTime.MaxValue)
                    {
                        return j.CompletedTime;
                    }
                    return j.CreatedTime;
                })
                .ToList();

            foreach (var job in removable)
            {
                if (jobList.Count <= MaxJobsPerQueue)
                {
                    break;
                }
                jobList.Remove(job);
                _jobIdToQueue.TryRemove(job.JobId, out _);
                CleanupJobResources(job);
                removed = true;
            }

            return removed;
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

            // 停止 80 端口监听循环
            try
            {
                if (_port80ListenerLoop != null && !_port80ListenerLoop.IsCompleted)
                {
                    _port80ListenerLoop.Wait(TimeSpan.FromSeconds(2));
                }
            }
            catch
            {
                // 忽略停止时的错误
            }

            // 停止并释放 80 端口监听
            if (_port80Listener != null)
            {
                try
                {
                    if (_port80Listener.IsListening)
                    {
                        _port80Listener.Stop();
                    }
                }
                catch
                {
                    // 忽略停止时的错误
                }
                try
                {
                    _port80Listener.Close();
                }
                catch
                {
                    // 忽略关闭时的错误
                }
                _port80Listener = null;
            }

            // 停止私有 UDP 发现服务
            try
            {
                _privateDiscovery?.Stop();
            }
            catch (Exception ex)
            {
                Log($"停止私有发现服务时发生错误：{ex.Message}");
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
            lock (_serviceStateLock)
            {
                _ippServiceEnabled = false;
            }
            NotifyIppServiceStateChanged(false);
            Log("监听已停止。");
        }
        
        /// <summary>
        /// 重新加载配置（热更新）
        /// </summary>
        public void ReloadConfig()
        {
            string oldBasePrefix = null;
            bool needsRestart = false;
            
            lock (_configLock)
            {
                try
                {
                    // 保存旧的 BasePrefix，用于检测是否需要重启
                    oldBasePrefix = _config?.BasePrefix;
                    
                    // 从配置文件重新加载
                    var settings = Configuration.AppSettingsStore.Load();
                    var newConfig = ServerConfig.FromUserInput(settings.BasePrefix, settings.PrinterMappings, settings.ServiceRestartMinutes);
                    
                    // 更新IP/MAC限制配置
                    lock (_restrictionLock)
                    {
                        _ipMacRestriction = settings.IpMacRestriction ?? Configuration.IpMacRestriction.CreateDefault();
                    }

                    // 更新私有 UDP 发现服务的共享打印机配置
                    try
                    {
                        _privateDiscovery?.UpdateConfig(newConfig.BasePrefix, newConfig.QueueToPrinter, GetTcpTasks());
                    }
                    catch (Exception ex)
                    {
                        Log($"更新私有发现服务配置失败：{ex.Message}");
                    }
                    
                    // 检测端口或路径是否改变
                    if (oldBasePrefix != null && _listener.IsListening)
                    {
                        var oldPort = ExtractPortFromPrefix(oldBasePrefix);
                        var oldPath = ExtractPathFromPrefix(oldBasePrefix);
                        var newPort = ExtractPortFromPrefix(newConfig.BasePrefix);
                        var newPath = ExtractPathFromPrefix(newConfig.BasePrefix);
                        
                        if (oldPort != newPort || oldPath != newPath)
                        {
                            needsRestart = true;
                            Log($"检测到端口或路径改变（{oldPort}{oldPath} -> {newPort}{newPath}），需要重启服务");
                        }
                    }
                    
                    // 更新配置
                    _config = newConfig;
                    
                    // 更新AdminWebUI的配置引用
                    _adminWebUI?.UpdateConfig(_config);
                    
                    // 更新mDNS服务发现（如果启用）
                    if (_enableMdnsDiscovery && _mdnsDiscovery != null)
                    {
                        UpdateMdnsDiscovery();
                    }
                    
                    if (needsRestart)
                    {
                        // 在后台任务中重启服务，避免阻塞当前请求
                        _ = Task.Run(() => RestartListenerAsync());
                    }
                    else
                    {
                        Log("配置已重新加载（热更新）");
                    }
                }
                catch (Exception ex)
                {
                    Log($"重新加载配置失败：{ex.Message}");
                }
            }
        }
        
        /// <summary>
        /// 重启 HttpListener（用于端口或路径改变时）
        /// </summary>
        private async Task RestartListenerAsync()
        {
            try
            {
                Log("正在重启服务以应用新配置...");
                
                // 停止当前的监听循环
                var oldCts = _cts;
                oldCts.Cancel();
                
                // 停止 HttpListener（这会中断 GetContextAsync，使监听循环退出）
                if (_listener.IsListening)
                {
                    _listener.Stop();
                }

                // 停止 80 端口监听（如果已启用）
                if (_port80Listener != null && _port80Listener.IsListening)
                {
                    try
                    {
                        _port80Listener.Stop();
                    }
                    catch
                    {
                        // 忽略停止错误
                    }
                }
                
                // 等待监听循环结束（最多等待 3 秒）
                try
                {
                    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(3));
                    var tasks = new List<Task>();
                    if (_listenerLoop != null)
                    {
                        tasks.Add(_listenerLoop);
                    }
                    if (_port80ListenerLoop != null)
                    {
                        tasks.Add(_port80ListenerLoop);
                    }

                    if (tasks.Count > 0)
                    {
                        var combined = Task.WhenAll(tasks);
                        var completedTask = await Task.WhenAny(combined, timeoutTask).ConfigureAwait(false);
                        if (completedTask == timeoutTask)
                        {
                            Log("警告：监听循环未在预期时间内结束，继续执行重启");
                        }
                    }
                }
                catch (Exception)
                {
                    // 忽略异常
                }
                
                // 清除旧的 Prefixes 并添加新的
                _listener.Prefixes.Clear();
                lock (_configLock)
                {
                    _listener.Prefixes.Add(_config.BasePrefix);
                    // 添加根路径监听前缀
                    var rootPrefix = BuildRootPrefix(_config.BasePrefix);
                    if (!string.IsNullOrEmpty(rootPrefix) && rootPrefix != _config.BasePrefix)
                    {
                        _listener.Prefixes.Add(rootPrefix);
                    }
                }
                
                // 创建新的 CancellationTokenSource
                oldCts.Dispose();
                _cts = new CancellationTokenSource();
                
                // 重新启动 HttpListener
                _listener.Start();
                
                // 重新启动监听循环
                _listenerLoop = Task.Run(() => ListenLoopAsync());
                
                // 重新尝试在 80 端口上启动重定向监听
                var port = ExtractPortFromPrefix(_config.BasePrefix);
                var path = ExtractPathFromPrefix(_config.BasePrefix);
                if (port != 80)
                {
                    TryStartPort80RedirectListener(port, path);
                }
                
                // 获取本机IP地址
                var localIps = GetLocalIpAddresses();
                
                Log("=".PadRight(60, '='));
                Log("服务已重启，新配置已生效");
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
                    Log($"监听地址：{GetDisplayBasePrefix() ?? _config.BasePrefix}");
                }
                
                Log("配置已重新加载并生效");
            }
            catch (Exception ex)
            {
                Log($"重启服务失败：{ex.Message}");
                Log($"详细错误：{ex}");
            }
        }
        
        /// <summary>
        /// 更新mDNS服务发现（根据当前配置）
        /// </summary>
        private void UpdateMdnsDiscovery()
        {
            try
            {
                if (_mdnsDiscovery == null)
                {
                    return;
                }
                
                var localIps = GetLocalIpAddresses();
                var port = ExtractPortFromPrefix(_config.BasePrefix);
                
                // 停止并重新启动mDNS服务发现（最简单的方式）
                _mdnsDiscovery.Stop();
                
                // 准备新的打印机服务信息
                var printerServices = new List<Discovery.MdnsServiceDiscovery.PrinterServiceInfo>();
                lock (_configLock)
                {
                    foreach (var kvp in _config.QueueToPrinter)
                    {
                        printerServices.Add(new Discovery.MdnsServiceDiscovery.PrinterServiceInfo
                        {
                            ServiceName = $"{kvp.Value} ({kvp.Key})",
                            QueueName = kvp.Key,
                            PrinterName = kvp.Value
                        });
                    }
                }
                
                // 重新启动
                if (printerServices.Count > 0)
                {
                    _mdnsDiscovery.Start(printerServices, port, Log);
                    Log($"mDNS服务发现已更新，当前注册 {printerServices.Count} 个打印机服务");
                }
            }
            catch (Exception ex)
            {
                Log($"更新mDNS服务发现失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 仅存入日志列表（供 WebUI 显示），不回调 _logCallback。
        /// 用于 MainForm 把 UI 日志同步到 WebUI：若走 Log() 会被回调回 AppendLog，造成日志重复。
        /// </summary>
        public void AddLogOnly(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            lock (_logsLock)
            {
                _logs.Add(new LogEntry
                {
                    Timestamp = DateTime.Now,
                    Message = message
                });

                if (_logs.Count > MaxLogEntries)
                {
                    _logs.RemoveRange(0, _logs.Count - MaxLogEntries);
                }
            }
        }

        public void Log(string message)
        {
            // 先存储日志用于WEB界面显示
            lock (_logsLock)
            {
                _logs.Add(new LogEntry
                {
                    Timestamp = DateTime.Now,
                    Message = message
                });
                
                // 限制日志数量，保留最新的
                if (_logs.Count > MaxLogEntries)
                {
                    _logs.RemoveRange(0, _logs.Count - MaxLogEntries);
                }
            }
            
            // 然后调用回调（通常是 AppendLog，用于GUI显示）
            // 注意：如果回调内部又调用 Log，需要防止循环调用
            _logCallback?.Invoke(message);
        }
        
        /// <summary>
        /// 获取所有日志
        /// </summary>
        public List<LogEntry> GetLogs()
        {
            lock (_logsLock)
            {
                return new List<LogEntry>(_logs);
            }
        }
        
        /// <summary>
        /// 清除所有日志
        /// </summary>
        public void ClearLogs()
        {
            lock (_logsLock)
            {
                _logs.Clear();
            }
        }
        
        /// <summary>
        /// 导出日志为文本
        /// </summary>
        public string ExportLogs()
        {
            lock (_logsLock)
            {
                var sb = new StringBuilder();
                foreach (var log in _logs)
                {
                    sb.AppendLine($"[{log.Timestamp:yyyy-MM-dd HH:mm:ss}] {log.Message}");
                }
                return sb.ToString();
            }
        }
        
        /// <summary>
        /// 日志条目
        /// </summary>
        public sealed class LogEntry
        {
            public DateTime Timestamp { get; set; }
            public string Message { get; set; }
        }
    }
}