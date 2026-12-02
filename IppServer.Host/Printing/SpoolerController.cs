using System;
using System.ServiceProcess;

namespace IppServer.Host.Printing
{
    /// <summary>
    /// Windows 打印后台处理程序（Print Spooler）控制。
    ///
    /// 用途：当打印任务卡在"正在打印"、打印机脱机、驱动异常时，
    /// 重启 Spooler 是业界标准做法（等价于"重启电脑"里最有效的那一步），
    /// 但不会像重启电脑那样影响其他程序。
    ///
    /// 注意：重启 Spooler 会中断该机器上**所有**打印任务，因此必须校验管理员密码。
    /// </summary>
    internal static class SpoolerController
    {
        private const string SpoolerServiceName = "Spooler";
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(40);

        /// <summary>校验 WEB 管理员密码</summary>
        internal static bool VerifyAdminPassword(string password, out string error)
        {
            error = null;

            Configuration.AppSettings settings;
            try
            {
                settings = Configuration.AppSettingsStore.Load();
            }
            catch (Exception ex)
            {
                error = "读取配置失败：" + ex.Message;
                return false;
            }

            if (string.IsNullOrEmpty(settings.AdminPasswordHash))
            {
                error = "尚未设置管理员密码，请先在「设置管理员密码」中设置";
                return false;
            }

            if (!WebUI.AuthManager.VerifyPassword(password ?? string.Empty, settings.AdminPasswordHash))
            {
                error = "管理员密码错误";
                return false;
            }

            return true;
        }

        /// <summary>重启打印后台处理程序（不做密码校验，调用方需自行校验）</summary>
        internal static (bool Success, string Message) Restart()
        {
            try
            {
                using (var controller = new ServiceController(SpoolerServiceName))
                {
                    var originalStatus = controller.Status;

                    if (controller.Status != ServiceControllerStatus.Stopped)
                    {
                        controller.Stop();
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, WaitTimeout);
                    }

                    controller.Start();
                    controller.WaitForStatus(ServiceControllerStatus.Running, WaitTimeout);

                    return (true, $"打印后台处理程序已重启（原状态：{DescribeStatus(originalStatus)}）");
                }
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return (false, $"重启超时：打印后台处理程序未在 {WaitTimeout.TotalSeconds:F0} 秒内完成状态切换");
            }
            catch (InvalidOperationException ex)
            {
                return (false, "重启失败：无法控制打印后台处理程序（" + ex.Message + "）。请确认程序以管理员权限运行");
            }
            catch (Exception ex)
            {
                return (false, "重启失败：" + ex.Message);
            }
        }

        /// <summary>查询当前状态（用于界面展示/提示）</summary>
        internal static string GetStatusText()
        {
            try
            {
                using (var controller = new ServiceController(SpoolerServiceName))
                {
                    return DescribeStatus(controller.Status);
                }
            }
            catch
            {
                return "未知";
            }
        }

        private static string DescribeStatus(ServiceControllerStatus status)
        {
            switch (status)
            {
                case ServiceControllerStatus.Running:
                    return "运行中";
                case ServiceControllerStatus.Stopped:
                    return "已停止";
                case ServiceControllerStatus.StartPending:
                    return "正在启动";
                case ServiceControllerStatus.StopPending:
                    return "正在停止";
                case ServiceControllerStatus.Paused:
                    return "已暂停";
                case ServiceControllerStatus.PausePending:
                    return "正在暂停";
                case ServiceControllerStatus.ContinuePending:
                    return "正在继续";
                default:
                    return status.ToString();
            }
        }
    }
}
