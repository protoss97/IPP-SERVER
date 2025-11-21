using System.Runtime.Serialization;

namespace IppServer.Host.Configuration
{
    [DataContract]
    internal sealed class PrinterMapping
    {
        [DataMember(Order = 0)]
        public string QueueName { get; set; }

        [DataMember(Order = 1)]
        public string PrinterName { get; set; }
    }
}

