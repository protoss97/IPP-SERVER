using System;
using System.Windows.Forms;

namespace IppServer.Host.Tools
{
    /// <summary>
    /// IPP 客户端诊断程序入口
    /// 编译为独立程序后，可在客户端机器上运行
    /// </summary>
    public static class DiagnosticProgram
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string printerUri = null;
            if (args.Length > 0)
            {
                printerUri = args[0];
            }

            IppClientDiagnosticTool.RunDiagnostic(printerUri);
        }
    }
}


