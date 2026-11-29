using System;
using System.Collections.Generic;

namespace IppServer.Host
{
    internal sealed class ServerConfig
    {
        internal ServerConfig(string basePrefix, IReadOnlyDictionary<string, string> queueToPrinter, int serviceRestartMinutes = 60)
        {
            BasePrefix = basePrefix;
            QueueToPrinter = queueToPrinter;
            ServiceRestartMinutes = serviceRestartMinutes;
        }

        public string BasePrefix { get; }

        public IReadOnlyDictionary<string, string> QueueToPrinter { get; }

        /// <summary>自动重启间隔（分钟），0 表示禁用</summary>
        public int ServiceRestartMinutes { get; }

        public static ServerConfig Default => new ServerConfig(
            "http://+:8631/printers/",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public static ServerConfig FromUserInput(string prefix, IReadOnlyCollection<Configuration.PrinterMapping> mappings, int serviceRestartMinutes = 60)
        {
            var normalized = NormalizePrefix(prefix);

            var dictionary = mappings != null
                ? BuildMappingDictionary(mappings)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            return new ServerConfig(normalized, dictionary.Count > 0 ? dictionary : Default.QueueToPrinter, serviceRestartMinutes);
        }

        private static Dictionary<string, string> BuildMappingDictionary(IEnumerable<Configuration.PrinterMapping> mappings)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mapping in mappings)
            {
                if (string.IsNullOrWhiteSpace(mapping?.QueueName) || string.IsNullOrWhiteSpace(mapping.PrinterName))
                {
                    continue;
                }

                dict[mapping.QueueName.Trim()] = mapping.PrinterName.Trim();
            }
            return dict;
        }

        private static string NormalizePrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return Default.BasePrefix;
            }

            return prefix.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? (prefix.EndsWith("/") ? prefix : $"{prefix.TrimEnd('/')}/")
                : $"http://+:{prefix.Trim()}/printers/";
        }
    }
}

