using System;
using System.Windows.Forms;

namespace IppServer.Host.Tools
{
    /// <summary>
    /// 诊断工具启动器 - 从主程序调用
    /// </summary>
    public static class DiagnosticLauncher
    {
        public static void LaunchDiagnostic(string printerUri = null)
        {
            IppClientDiagnosticTool.RunDiagnostic(printerUri);
        }
    }
}


