using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace IppServer.Host.Configuration
{
    [DataContract]
    internal sealed class AppSettings
    {
        [DataMember(Order = 0)]
        public string BasePrefix { get; set; } = ServerConfig.Default.BasePrefix;

        [DataMember(Order = 1)]
        public bool AutoStart { get; set; }

        [DataMember(Order = 2)]
        public bool RunOnBoot { get; set; }

        [DataMember(Order = 3)]
        public List<PrinterMapping> PrinterMappings { get; set; } = new List<PrinterMapping>();

        [DataMember(Order = 4)]
        public int? LastUsedPort { get; set; }

        /// <summary>是否启用 mDNS 发现服务</summary>
        [DataMember(Order = 5)]
        public bool EnableMdnsDiscovery { get; set; } = true;

        [DataMember(Order = 6)]
        public bool EnableTcp9100Service { get; set; }

        [DataMember(Order = 7)]
        public List<TcpPrinterTask> TcpPrinterTasks { get; set; } = new List<TcpPrinterTask>();

        [DataMember(Order = 8, EmitDefaultValue = true)]
        public IpMacRestriction IpMacRestriction { get; set; } = IpMacRestriction.CreateDefault();

        /// <summary>管理员密码哈希（SHA256）</summary>
        [DataMember(Order = 9, EmitDefaultValue = false)]
        public string AdminPasswordHash { get; set; }

        /// <summary>
        /// 自动重启间隔（分钟）。长时间运行后 HttpListener 或打印机驱动可能失联
        /// （日志中曾出现 "HttpListenerException - 指定的网络名不再可用"），
        /// 定期在空闲时重启进程可以恢复。0 表示禁用，默认 60。
        /// </summary>
        [DataMember(Order = 10, EmitDefaultValue = true)]
        public int ServiceRestartMinutes { get; set; } = 60;

        /// <summary>日志单文件大小上限（KB），默认 1024（1MB）</summary>
        [DataMember(Order = 11, EmitDefaultValue = true)]
        public int LogMaxSizeKB { get; set; } = 1024;

        /// <summary>日志保留天数，默认 2 天</summary>
        [DataMember(Order = 12, EmitDefaultValue = true)]
        public int LogRetentionDays { get; set; } = 2;

        /// <summary>是否仍在使用默认管理员密码（首次运行时自动设为 123456，修改后置 false）</summary>
        [DataMember(Order = 13, EmitDefaultValue = true)]
        public bool IsDefaultPassword { get; set; }

        public static AppSettings CreateDefault()
        {
            return new AppSettings();
        }
    }
}
