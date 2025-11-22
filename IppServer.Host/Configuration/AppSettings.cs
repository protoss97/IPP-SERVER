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

        public static AppSettings CreateDefault()
        {
            return new AppSettings();
        }
    }
}

