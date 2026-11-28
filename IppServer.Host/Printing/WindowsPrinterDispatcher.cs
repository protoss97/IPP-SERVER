using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// 把 IPP 文档提交到 Windows 打印队列，并可查询该队列作业的真实状态。
    ///
    /// 为什么要查询真实状态：
    ///   WritePrinter 只代表"数据交给了 spooler"，不代表打印机真的打出来了。
    ///   之前一旦写完就报 completed，导致缺纸/卡纸/脱机时客户端仍然显示"已完成"。
    ///   这里通过 GetJob 拿到 spooler 作业的 Status 位（打印中/已打印/缺纸/错误…），
    ///   由调用方据此决定 IPP 的 job-state。
    /// </summary>
    internal static class WindowsPrinterDispatcher
    {
        // spooler 作业状态位（winspool.h）
        internal const uint JobStatusPaused = 0x00000001;
        internal const uint JobStatusError = 0x00000002;
        internal const uint JobStatusDeleting = 0x00000004;
        internal const uint JobStatusSpooling = 0x00000008;
        internal const uint JobStatusPrinting = 0x00000010;
        internal const uint JobStatusOffline = 0x00000020;
        internal const uint JobStatusPaperOut = 0x00000040;
        internal const uint JobStatusPrinted = 0x00000080;
        internal const uint JobStatusDeleted = 0x00000100;
        internal const uint JobStatusBlockedDevQ = 0x00000200;
        internal const uint JobStatusUserIntervention = 0x00000400;
        internal const uint JobStatusRestart = 0x00000800;
        internal const uint JobStatusComplete = 0x00001000;

        /// <summary>需要人工干预的状态位集合</summary>
        internal const uint ProblemMask =
            JobStatusError | JobStatusOffline | JobStatusPaperOut | JobStatusBlockedDevQ | JobStatusUserIntervention;

        /// <summary>spooler 作业状态快照</summary>
        internal sealed class SpoolerJobState
        {
            public uint Status { get; set; }
            public int TotalPages { get; set; }
            public int PagesPrinted { get; set; }
            public string StatusText { get; set; }

            public bool IsFinished => (Status & (JobStatusPrinted | JobStatusComplete)) != 0;
            public bool HasProblem => (Status & ProblemMask) != 0;
        }

        /// <summary>提交文档到打印队列；返回 spooler 作业号（失败抛异常）</summary>
        public static int SendToPrinter(string printerName, byte[] documentData, string documentName, CancellationToken cancellationToken)
        {
            if (documentData == null || documentData.Length == 0)
            {
                throw new ArgumentException("Document data is empty.", nameof(documentData));
            }

            using (var printerHandle = OpenPrinterHandle(printerName))
            {
                var docInfo = new DOC_INFO_1
                {
                    pDocName = documentName,
                    pDatatype = "RAW",
                    pOutputFile = null
                };

                var jobId = NativeMethods.StartDocPrinter(printerHandle, 1, ref docInfo);
                if (jobId == 0)
                {
                    throw new InvalidOperationException($"StartDocPrinter failed: {Marshal.GetLastWin32Error()}");
                }

                if (!NativeMethods.StartPagePrinter(printerHandle))
                {
                    NativeMethods.EndDocPrinter(printerHandle);
                    throw new InvalidOperationException($"StartPagePrinter failed: {Marshal.GetLastWin32Error()}");
                }

                const int chunkSize = 32 * 1024;
                var buffer = new byte[Math.Min(chunkSize, documentData.Length)];
                try
                {
                    var offset = 0;
                    while (offset < documentData.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var toWrite = Math.Min(chunkSize, documentData.Length - offset);
                        Buffer.BlockCopy(documentData, offset, buffer, 0, toWrite);

                        if (!NativeMethods.WritePrinter(printerHandle, buffer, toWrite, out var written) || written != toWrite)
                        {
                            throw new InvalidOperationException($"WritePrinter failed: {Marshal.GetLastWin32Error()}");
                        }

                        offset += toWrite;
                    }
                }
                finally
                {
                    NativeMethods.EndPagePrinter(printerHandle);
                    NativeMethods.EndDocPrinter(printerHandle);
                }

                return (int)jobId;
            }
        }

        /// <summary>
        /// 查询 spooler 作业状态。
        /// 返回 null 表示作业已从队列消失（通常=已打印完并被清理，或作业号无效）。
        /// </summary>
        public static SpoolerJobState QueryJobState(string printerName, int spoolerJobId)
        {
            if (spoolerJobId <= 0)
            {
                return null;
            }

            IntPtr handle = IntPtr.Zero;
            try
            {
                if (!NativeMethods.OpenPrinterRaw(printerName, out handle, IntPtr.Zero))
                {
                    return null;
                }

                var needed = 0;
                NativeMethods.GetJob(handle, spoolerJobId, 1, IntPtr.Zero, 0, ref needed);
                if (needed <= 0)
                {
                    return null;   // 作业不存在（已打完被删除）
                }

                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!NativeMethods.GetJob(handle, spoolerJobId, 1, buffer, needed, ref needed))
                    {
                        return null;
                    }

                    var info = (JOB_INFO_1)Marshal.PtrToStructure(buffer, typeof(JOB_INFO_1));
                    return new SpoolerJobState
                    {
                        Status = info.Status,
                        TotalPages = (int)info.TotalPages,
                        PagesPrinted = (int)info.PagesPrinted,
                        StatusText = info.pStatus ?? string.Empty
                    };
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    try { NativeMethods.ClosePrinter(handle); } catch { }
                }
            }
        }

        // 打印机整体状态位（winspool.h 的 PRINTER_INFO_2.Status）
        internal const uint PrinterStatusError = 0x00000002;
        internal const uint PrinterStatusPaperJam = 0x00000008;
        internal const uint PrinterStatusPaperOut = 0x00000010;
        internal const uint PrinterStatusOffline = 0x00000080;
        internal const uint PrinterStatusUserIntervention = 0x00100000;
        internal const uint PrinterStatusDoorOpen = 0x00400000;

        internal const uint PrinterProblemMask =
            PrinterStatusError | PrinterStatusPaperJam | PrinterStatusPaperOut |
            PrinterStatusOffline | PrinterStatusUserIntervention | PrinterStatusDoorOpen;

        /// <summary>
        /// 查询打印机整体状态（缺纸、卡纸、脱机等在打印机状态上，而不在作业状态上）。
        /// 返回 0 表示无法获取。
        /// </summary>
        public static uint QueryPrinterStatus(string printerName)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                if (!NativeMethods.OpenPrinterRaw(printerName, out handle, IntPtr.Zero))
                {
                    return 0;
                }

                var needed = 0;
                NativeMethods.GetPrinter(handle, 2, IntPtr.Zero, 0, ref needed);
                if (needed <= 0)
                {
                    return 0;
                }

                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!NativeMethods.GetPrinter(handle, 2, buffer, needed, ref needed))
                    {
                        return 0;
                    }

                    var info = (PRINTER_INFO_2)Marshal.PtrToStructure(buffer, typeof(PRINTER_INFO_2));
                    return info.Status;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return 0;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    try { NativeMethods.ClosePrinter(handle); } catch { }
                }
            }
        }


        private static SafePrinterHandle OpenPrinterHandle(string printerName)
        {
            if (!NativeMethods.OpenPrinter(printerName, out var handle, IntPtr.Zero))
            {
                throw new InvalidOperationException($"无法打开打印机 \"{printerName}\": {Marshal.GetLastWin32Error()}");
            }

            return handle;
        }

        private static class NativeMethods
        {
            [DllImport("winspool.drv", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern bool OpenPrinter(string pPrinterName, out SafePrinterHandle phPrinter, IntPtr pDefault);

            [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern bool OpenPrinterRaw(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

            [DllImport("winspool.drv", SetLastError = true)]
            internal static extern bool ClosePrinter(IntPtr hPrinter);

            [DllImport("winspool.drv", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern uint StartDocPrinter(SafePrinterHandle hPrinter, int level, [In] ref DOC_INFO_1 pDocInfo);

            [DllImport("winspool.drv", SetLastError = true)]
            internal static extern bool EndDocPrinter(SafePrinterHandle hPrinter);

            [DllImport("winspool.drv", SetLastError = true)]
            internal static extern bool StartPagePrinter(SafePrinterHandle hPrinter);

            [DllImport("winspool.drv", SetLastError = true)]
            internal static extern bool EndPagePrinter(SafePrinterHandle hPrinter);

            [DllImport("winspool.drv", SetLastError = true)]
            internal static extern bool WritePrinter(SafePrinterHandle hPrinter, byte[] pBytes, int dwCount, out int dwWritten);

            [DllImport("winspool.drv", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern bool GetPrinter(IntPtr hPrinter, int level, IntPtr pPrinter, int cbBuf, ref int pcbNeeded);

            [DllImport("winspool.drv", SetLastError = true, CharSet = CharSet.Unicode)]
            internal static extern bool GetJob(IntPtr hPrinter, int jobId, int level, IntPtr pJob, int cbBuf, ref int pcbNeeded);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DOC_INFO_1
        {
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pDocName;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string pOutputFile;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string pDatatype;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PRINTER_INFO_2
        {
            public string pServerName;
            public string pPrinterName;
            public string pShareName;
            public string pPortName;
            public string pDriverName;
            public string pComment;
            public string pLocation;
            public IntPtr pDevMode;
            public string pSepFile;
            public string pPrintProcessor;
            public string pDatatype;
            public string pParameters;
            public IntPtr pSecurityDescriptor;
            public uint Attributes;
            public uint Priority;
            public uint DefaultPriority;
            public uint StartTime;
            public uint UntilTime;
            public uint Status;
            public uint cJobs;
            public uint AveragePPM;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct JOB_INFO_1
        {
            public uint JobId;
            public string pPrinterName;
            public string pMachineName;
            public string pUserName;
            public string pDocument;
            public string pDatatype;
            public string pStatus;
            public uint Status;
            public uint Priority;
            public uint Position;
            public uint TotalPages;
            public uint PagesPrinted;
        }

        private sealed class SafePrinterHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafePrinterHandle() : base(true)
            {
            }

            protected override bool ReleaseHandle()
            {
                return NativeMethods.ClosePrinter(handle);
            }
        }
    }
}
