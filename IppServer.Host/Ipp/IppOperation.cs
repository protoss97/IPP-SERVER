namespace IppServer.Host.Ipp
{
    internal enum IppOperation : ushort
    {
        PrintJob = 0x0002,
        ValidateJob = 0x0004,
        CreateJob = 0x0005,
        SendDocument = 0x0006,
        CancelJob = 0x0008,
        GetJobAttributes = 0x0009,
        GetJobs = 0x000A,
        GetPrinterAttributes = 0x000B,
        GetPrinterSupportedValues = 0x0013,
        Unknown = 0xFFFF
    }
}

