using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Principal;
using System.Text;

namespace IppServer.Host.Discovery
{
    /// <summary>
    /// mDNS 服务发现管理器（薄封装）。
    ///
    /// 历史上这里曾支持两条路：dns-sd.exe（Bonjour）和原生协议。
    /// 现已统一为**只使用内置原生响应器**（NativeMdnsPublisher）：
    ///   - 不再依赖 Bonjour；
    ///   - 不再启动 dns-sd.exe 子进程（曾导致孤儿进程占用端口）。
    /// </summary>
    internal sealed class MdnsServiceDiscovery : IDisposable
    {
        private const string FirewallRuleName = "IPP Server - mDNS (UDP 5353)";
        private const int MdnsPort = 5353;

        private readonly Action<string> _logCallback;
        private readonly List<Registration> _registrations = new List<Registration>();
        private readonly object _syncRoot = new object();
        private bool _disposed;

        public MdnsServiceDiscovery(Action<string> logCallback = null)
        {
            _logCallback = logCallback;
        }

        /// <summary>服务信息（由调用方填充）</summary>
        internal sealed class PrinterServiceInfo
        {
            public string ServiceName { get; set; }
            public string QueueName { get; set; }
            public string PrinterName { get; set; }
        }

        private sealed class Registration
        {
            public string QueueName { get; set; }
            public string PrinterName { get; set; }
            public NativeMdnsPublisher Publisher { get; set; }
        }

        /// <summary>开始广播所有队列；返回是否至少成功注册了一个</summary>
        public bool Start(List<PrinterServiceInfo> printerServices, int port, Action<string> logCallback = null)
        {
            var log = logCallback ?? _logCallback;

            if (_disposed)
            {
                return false;
            }

            if (printerServices == null || printerServices.Count == 0)
            {
                log?.Invoke("mDNS：没有可广播的打印机队列");
                return false;
            }

            EnsureFirewallRule(log);

            foreach (var service in printerServices)
            {
                Register(service, port, log);
            }

            int count;
            lock (_syncRoot)
            {
                count = _registrations.Count;
            }

            if (count == 0)
            {
                log?.Invoke("mDNS 启动失败：无法绑定 UDP 5353（端口可能被其他程序占用）");
                return false;
            }

            log?.Invoke($"mDNS 服务已启动：广播 {count} 个打印机（客户端可用「计算机名.local」访问）");
            return true;
        }

        public void Stop()
        {
            List<Registration> snapshot;
            lock (_syncRoot)
            {
                snapshot = _registrations.ToList();
                _registrations.Clear();
            }

            foreach (var registration in snapshot)
            {
                try
                {
                    registration.Publisher?.Stop();
                    registration.Publisher?.Dispose();
                }
                catch
                {
                    // 忽略注销错误
                }
            }

            if (snapshot.Count > 0)
            {
                _logCallback?.Invoke($"mDNS 已停止广播 {snapshot.Count} 个打印机");
            }
        }

        public void AddPrinterService(PrinterServiceInfo serviceInfo, int port)
        {
            Register(serviceInfo, port, _logCallback);
        }

        public void RemovePrinterService(string queueName)
        {
            if (string.IsNullOrWhiteSpace(queueName))
            {
                return;
            }

            Registration removed = null;
            lock (_syncRoot)
            {
                removed = _registrations.FirstOrDefault(
                    r => string.Equals(r.QueueName, queueName, StringComparison.OrdinalIgnoreCase));

                if (removed != null)
                {
                    _registrations.Remove(removed);
                }
            }

            if (removed == null)
            {
                return;
            }

            try
            {
                removed.Publisher?.Stop();
                removed.Publisher?.Dispose();
                _logCallback?.Invoke($"mDNS 已停止广播队列 {queueName}");
            }
            catch (Exception ex)
            {
                _logCallback?.Invoke($"停止 mDNS 广播时出错：{ex.Message}");
            }
        }

        private void Register(PrinterServiceInfo serviceInfo, int port, Action<string> log)
        {
            if (serviceInfo == null || string.IsNullOrWhiteSpace(serviceInfo.QueueName))
            {
                return;
            }

            lock (_syncRoot)
            {
                if (_registrations.Any(r => string.Equals(r.QueueName, serviceInfo.QueueName, StringComparison.OrdinalIgnoreCase)))
                {
                    log?.Invoke($"mDNS：队列 {serviceInfo.QueueName} 已在广播，跳过重复注册");
                    return;
                }

                var publisher = new NativeMdnsPublisher(
                    SanitizeServiceName(serviceInfo.PrinterName),
                    serviceInfo.PrinterName,
                    serviceInfo.QueueName,
                    port,
                    txtRecord: null,
                    log: log);

                if (!publisher.Start())
                {
                    publisher.Dispose();
                    log?.Invoke($"mDNS 注册失败：队列 {serviceInfo.QueueName}");
                    return;
                }

                _registrations.Add(new Registration
                {
                    QueueName = serviceInfo.QueueName,
                    PrinterName = serviceInfo.PrinterName,
                    Publisher = publisher
                });
            }
        }

        /// <summary>DNS 实例名只允许字母数字与连字符</summary>
        private static string SanitizeServiceName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "IPP-Printer";
            }

            var sb = new StringBuilder();
            foreach (var ch in name)
            {
                if (char.IsLetterOrDigit(ch) || ch == '-')
                {
                    sb.Append(ch);
                }
                else if (ch == ' ' || ch == '(' || ch == ')' || ch == '_' || ch == '.')
                {
                    sb.Append('-');
                }
            }

            var result = sb.ToString().Trim('-');
            return string.IsNullOrEmpty(result) ? "IPP-Printer" : result;
        }

        // ---------------- 防火墙 ----------------

        private static void EnsureFirewallRule(Action<string> log)
        {
            try
            {
                if (!IsRunningAsAdministrator())
                {
                    log?.Invoke("提示：非管理员运行，未能自动添加 mDNS 防火墙规则（UDP 5353）");
                    return;
                }

                // 先删后加：netsh 的 delete 会删除所有同名规则，
                // 这样既能清理历史遗留的重复规则（曾因语言判断 bug 累积了 200+ 条），
                // 又能保证永远只有一条，且不依赖 netsh 输出的本地化文案。
                RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
                RunNetsh($"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=UDP localport={MdnsPort}");
            }
            catch
            {
                // 防火墙配置失败不影响 mDNS 广播本身
            }
        }

        /// <summary>
        /// 旧的"规则是否存在"判断。
        /// 注意：它依赖英文 "Rule Name"，在中文系统上永远返回 false，
        /// 曾导致每次启动都重复添加 mDNS 规则（累积 200+ 条）。已改为"先删后加"，此方法不再使用。
        /// </summary>
        [Obsolete("改用先删后加，避免本地化文案导致的重复添加")]
        private static bool RuleExists()
        {
            var output = RunNetsh($"advfirewall firewall show rule name=\"{FirewallRuleName}\"");
            return !string.IsNullOrEmpty(output) && output.IndexOf("Rule Name", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string RunNetsh(string arguments)
        {
            try
            {
                var startInfo = new ProcessStartInfo("netsh", arguments)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (var process = Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        return string.Empty;
                    }

                    var output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(5000);
                    return output;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsRunningAsAdministrator()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Stop();
        }
    }
}
