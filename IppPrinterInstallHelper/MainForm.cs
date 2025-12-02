using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Windows.Forms;
using System.IO;

namespace IppPrinterInstallHelper
{
    internal sealed class MainForm : Form
    {
        private const int ServerPort = 36669;
        private const string RequestMagic = "IPP_DISCOVERY_REQUEST";

        private readonly ListView _printerListView;
        private readonly Button _nextButton;
        private readonly Button _cancelButton;
        private readonly Label _titleLabel;
        private readonly Label _subtitleLabel;
        private readonly LinkLabel _refreshLinkLabel;
        private readonly LinkLabel _linkLabel;
        private readonly ProgressBar _progressBar;

        private readonly ImageList _imageList;
        private readonly Bitmap _printerBitmap;

        private readonly List<DiscoveredPrinter> _printers = new List<DiscoveredPrinter>();

        public MainForm()
        {
            Text = "添加设备";
            Font = SystemFonts.MessageBoxFont;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            // 尺寸和比例参考 Windows 自带“添加设备”向导，这里整体再缩小一些
            ClientSize = new Size(600, 380);

            _titleLabel = new Label
            {
                AutoSize = true,
                Text = "选择要添加到这台电脑的设备或打印机",
                Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 14f, FontStyle.Regular),
                ForeColor = Color.FromArgb(0, 114, 198),
                Location = new Point(20, 20)
            };

            _subtitleLabel = new Label
            {
                AutoSize = true,
                Text = "请选择要添加的打印机。",
                ForeColor = Color.FromArgb(96, 96, 96),
                Location = new Point(20, 55)
            };

            _refreshLinkLabel = new LinkLabel
            {
                AutoSize = true,
                Text = "刷新",
                Location = new Point(550, 55),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                LinkBehavior = LinkBehavior.HoverUnderline
            };
            _refreshLinkLabel.LinkClicked += RefreshLinkLabel_LinkClicked;

            _printerListView = new ListView
            {
                Location = new Point(20, 85),
                Size = new Size(560, 220),
                View = View.Tile,
                MultiSelect = false,
                HideSelection = false,
                UseCompatibleStateImageBehavior = false,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            _printerListView.Columns.Add("设备", 240);
            _printerListView.Columns.Add("类型", 80);
            // 调整 Tile 宽度为 ListView 宽度的一半左右，以便一行显示两个设备
            _printerListView.TileSize = new Size(260, 56);

            _imageList = new ImageList
            {
                ImageSize = new Size(32, 32),
                ColorDepth = ColorDepth.Depth32Bit
            };
            _printerBitmap = LoadPrinterBitmap();
            _imageList.Images.Add(_printerBitmap ?? SystemIcons.Application.ToBitmap());
            _printerListView.LargeImageList = _imageList;

            _linkLabel = new LinkLabel
            {
                AutoSize = true,
                Text = "我所需的打印机未列出",
                Location = new Point(20, 345),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
                LinkBehavior = LinkBehavior.HoverUnderline
            };
            _linkLabel.LinkClicked += LinkLabel_LinkClicked;

            _progressBar = new ProgressBar
            {
                Location = new Point(20, 330),
                Size = new Size(560, 10),
                Style = ProgressBarStyle.Marquee,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };

            _nextButton = new Button
            {
                Text = "下一步(&N)",
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                Location = new Point(420, 345),
                Size = new Size(75, 25),
                Enabled = false
            };
            _nextButton.Click += NextButton_Click;

            _cancelButton = new Button
            {
                Text = "取消",
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
                Location = new Point(505, 345),
                Size = new Size(65, 25)
            };
            _cancelButton.Click += (s, e) => Close();

            Controls.Add(_titleLabel);
            Controls.Add(_subtitleLabel);
            Controls.Add(_refreshLinkLabel);
            Controls.Add(_printerListView);
            Controls.Add(_progressBar);
            Controls.Add(_linkLabel);
            Controls.Add(_nextButton);
            Controls.Add(_cancelButton);

            Shown += MainForm_Shown;
        }

        private void MainForm_Shown(object sender, EventArgs e)
        {
            BeginSearch();
        }

        private void BeginSearch()
        {
            _printers.Clear();
            _printerListView.Items.Clear();
            _subtitleLabel.Text = "正在搜索设备";
            _progressBar.Style = ProgressBarStyle.Marquee;
            _nextButton.Enabled = false;

            // 后台线程执行发现逻辑，避免阻塞 UI
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var discovered = DiscoverPrinters();

                    Invoke((Action)(() =>
                    {
                        foreach (var printer in discovered)
                        {
                            _printers.Add(printer);
                            var friendlyName = RemoveQueueSuffix(printer.DisplayName);
                            var item = new ListViewItem(friendlyName, 0)
                            {
                                Tag = printer
                            };
                            item.SubItems.Add("打印机");
                            _printerListView.Items.Add(item);
                        }

                        if (_printers.Count == 0)
                        {
                            _subtitleLabel.Text = "未发现任何打印机。";
                        }
                        else
                        {
                            _subtitleLabel.Text = "请选择要添加的打印机。";
                            _nextButton.Enabled = true;
                        }

                        _progressBar.Style = ProgressBarStyle.Blocks;
                    }));
                }
                catch (Exception ex)
                {
                    Invoke((Action)(() =>
                    {
                        _subtitleLabel.Text = "搜索过程中出错。";
                        _progressBar.Style = ProgressBarStyle.Blocks;
                        MessageBox.Show(this, ex.Message, "搜索出错",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }));
                }
            });
        }

        private void RefreshLinkLabel_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            BeginSearch();
        }

        private void LinkLabel_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            try
            {
                // 调用系统原生的“添加打印机”向导（/im 参数打开完整的添加打印机窗口）
                var psi = new ProcessStartInfo
                {
                    FileName = "rundll32.exe",
                    Arguments = "printui.dll,PrintUIEntry /im",
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this,
                    "无法打开系统添加打印机向导：\n" + ex.Message,
                    "错误",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void NextButton_Click(object sender, EventArgs e)
        {
            if (_printerListView.SelectedItems.Count == 0)
            {
                MessageBox.Show(this, "请先选择一个要添加的打印机。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var printer = (DiscoveredPrinter)_printerListView.SelectedItems[0].Tag;
            if (printer == null)
            {
                return;
            }

            // 默认使用发现到的友好名称（去掉队列后缀）
            var friendlyDisplay = RemoveQueueSuffix(printer.DisplayName);
            var printerName = string.IsNullOrWhiteSpace(friendlyDisplay)
                ? printer.DisplayName
                : friendlyDisplay;

            // 第一步：选择驱动型号
            string driverName = null;
            using (var driverForm = new DriverSelectionForm())
            {
                if (driverForm.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                driverName = driverForm.SelectedDriverName;
            }

            if (string.IsNullOrWhiteSpace(driverName))
            {
                return;
            }

            // 第二步：执行安装
            bool success = TryInstallPrinter(printerName.Trim(), printer.Uri, driverName);

            // 第三步：显示完成页（成功/失败信息、测试页、设为默认等）
            using (var resultForm = new InstallResultForm(success, printerName.Trim(), printer.Uri))
            {
                resultForm.ShowDialog(this);
            }

            // 完成后自动关闭整个窗口，符合用户期望的向导行为
            Close();
        }

        private bool TryInstallPrinter(string printerName, string printerUri, string driverName)
        {
            try
            {
                // 使用 PrintUIEntry 安装 IPP 打印机：
                // /if 安装本地或网络打印机
                // /b 本地显示名称
                // /r 端口名（这里是 IPP URI）
                // /m 指定驱动名称（来自驱动选择窗口）
                var args =
                    $"printui.dll,PrintUIEntry /if /b \"{printerName}\" /r \"{printerUri}\" /m \"{driverName}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = "rundll32.exe",
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        MessageBox.Show(this, "无法启动 printui.dll 命令。", "错误",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return false;
                    }

                    proc.WaitForExit();
                    if (proc.ExitCode == 0)
                    {
                        return true;
                    }

                    var error = proc.StandardError.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(error))
                    {
                        error = proc.StandardOutput.ReadToEnd();
                    }

                    MessageBox.Show(this,
                        $"打印机安装命令返回代码: {proc.ExitCode}。\n{error}",
                        "添加打印机失败",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return false;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "添加打印机失败：\n" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private static List<DiscoveredPrinter> DiscoverPrinters()
        {
            var result = new List<DiscoveredPrinter>();

            using (var udp = new UdpClient())
            {
                udp.EnableBroadcast = true;

                byte[] requestBytes = Encoding.UTF8.GetBytes(RequestMagic);
                var targets = new List<IPEndPoint>();
                targets.AddRange(GetBroadcastEndpoints(ServerPort));
                if (targets.Count == 0)
                {
                    targets.Add(new IPEndPoint(IPAddress.Broadcast, ServerPort));
                }

                foreach (var target in targets)
                {
                    udp.Send(requestBytes, requestBytes.Length, target);
                }

                udp.Client.ReceiveTimeout = 3000;

                var endTime = DateTime.UtcNow.AddMilliseconds(3000);
                while (DateTime.UtcNow < endTime)
                {
                    try
                    {
                        IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data = udp.Receive(ref remoteEp);
                        string text = Encoding.UTF8.GetString(data ?? new byte[0]);

                        var printers = ParseResponse(text);
                        if (printers != null && printers.Count > 0)
                        {
                            result.AddRange(printers);
                        }
                    }
                    catch (SocketException sex)
                    {
                        if (sex.SocketErrorCode == SocketError.TimedOut)
                        {
                            break;
                        }
                        break;
                    }
                }
            }

            return result;
        }

        private static List<IPEndPoint> GetBroadcastEndpoints(int port)
        {
            var list = new List<IPEndPoint>();
            var seen = new HashSet<string>();

            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var nic in nics)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    var ipProps = nic.GetIPProperties();
                    foreach (var ua in ipProps.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;
                        if (ua.IPv4Mask == null)
                            continue;

                        var ipBytes = ua.Address.GetAddressBytes();
                        var maskBytes = ua.IPv4Mask.GetAddressBytes();
                        if (ipBytes.Length != 4 || maskBytes.Length != 4)
                            continue;

                        var broadcastBytes = new byte[4];
                        for (int i = 0; i < 4; i++)
                        {
                            broadcastBytes[i] = (byte)(ipBytes[i] | (~maskBytes[i]));
                        }

                        var key = broadcastBytes[0] + "." + broadcastBytes[1] + "." + broadcastBytes[2] + "." + broadcastBytes[3];
                        if (seen.Add(key))
                        {
                            list.Add(new IPEndPoint(new IPAddress(broadcastBytes), port));
                        }
                    }
                }
            }
            catch
            {
            }

            return list;
        }

        private static List<DiscoveredPrinter> ParseResponse(string resp)
        {
            var list = new List<DiscoveredPrinter>();

            if (string.IsNullOrEmpty(resp))
                return list;

            if (!resp.StartsWith("IPP_SERVER|", StringComparison.OrdinalIgnoreCase))
            {
                return list;
            }

            string body = resp.Substring("IPP_SERVER|".Length);
            string[] parts = body.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);

            string serverName = "";
            string ip = "";
            string port = "";
            string printersRaw = "";

            foreach (var part in parts)
            {
                int idx = part.IndexOf('=');
                if (idx <= 0) continue;

                string key = part.Substring(0, idx);
                string value = part.Substring(idx + 1);

                switch (key)
                {
                    case "Name":
                        serverName = value;
                        break;
                    case "IP":
                        ip = value;
                        break;
                    case "Port":
                        port = value;
                        break;
                    case "Printers":
                        printersRaw = value;
                        break;
                }
            }

            if (!string.IsNullOrEmpty(printersRaw))
            {
                string[] printerItems = printersRaw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var item in printerItems)
                {
                    string[] kv = item.Split(new[] { ',' }, 2);
                    string pName = kv.Length > 0 ? kv[0] : "";
                    string pUri = kv.Length > 1 ? kv[1] : "";

                    if (string.IsNullOrWhiteSpace(pUri))
                    {
                        continue;
                    }

                    list.Add(new DiscoveredPrinter
                    {
                        ServerName = serverName,
                        ServerIp = ip,
                        Port = port,
                        DisplayName = pName,
                        Uri = pUri
                    });
                }
            }

            return list;
        }

        private static string RemoveQueueSuffix(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
            {
                return string.Empty;
            }

            var trimmed = displayName.Trim();
            var idx = trimmed.LastIndexOf(" (", StringComparison.Ordinal);
            if (idx > 0 && trimmed.EndsWith(")", StringComparison.Ordinal))
            {
                return trimmed.Substring(0, idx).TrimEnd();
            }

            return trimmed;
        }

        private Bitmap LoadPrinterBitmap()
        {
            // 1. 优先从嵌入资源中加载 printer.png（不依赖外部文件）
            try
            {
                var asm = typeof(MainForm).Assembly;
                // 资源名通常为 根命名空间.文件夹.文件名
                var resourceName = "IppPrinterInstallHelper.Resources.printer.png";
                using (var stream = asm.GetManifestResourceStream(resourceName))
                {
                    if (stream != null)
                    {
                        return new Bitmap(stream);
                    }
                }
            }
            catch
            {
            }

            // 2. 退回到系统内置的打印机图标
            try
            {
                var info = new SHSTOCKICONINFO();
                info.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(SHSTOCKICONINFO));
                var hr = SHGetStockIconInfo(SIID_PRINTER, SHGSI_ICON | SHGSI_LARGEICON, ref info);
                if (hr == 0 && info.hIcon != IntPtr.Zero)
                {
                    using (var icon = Icon.FromHandle(info.hIcon))
                    {
                        var bmp = icon.ToBitmap();
                        IconExtractor.DestroyIcon(info.hIcon);
                        return bmp;
                    }
                }
            }
            catch
            {
            }

            // 3. 最后兜底：通用应用程序图标
            return SystemIcons.Application.ToBitmap();
        }

        #region Native

        private const int SIID_PRINTER = 16;
        private const uint SHGSI_ICON = 0x000000100;
        private const uint SHGSI_LARGEICON = 0x000000000;

        [System.Runtime.InteropServices.DllImport("Shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SHGetStockIconInfo(int siid, uint uFlags, ref SHSTOCKICONINFO psii);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private struct SHSTOCKICONINFO
        {
            public uint cbSize;
            public IntPtr hIcon;
            public int iSysIconIndex;
            public int iIcon;
            public System.Drawing.Rectangle rc;
            public uint dwState;
            public uint dwAttr;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        #endregion

        private static class IconExtractor
        {
            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
            public static extern bool DestroyIcon(IntPtr hIcon);

            [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "ExtractIconExW")]
            private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

            public static Icon Extract(string path, int index, bool loadLarge)
            {
                var icons = new IntPtr[1];
                var result = ExtractIconEx(path, index, loadLarge ? icons : null, loadLarge ? null : icons, 1);
                if (result > 0 && icons[0] != IntPtr.Zero)
                {
                    var icon = (Icon)Icon.FromHandle(icons[0]).Clone();
                    DestroyIcon(icons[0]);
                    return icon;
                }
                return null;
            }
        }

        private sealed class DiscoveredPrinter
        {
            public string ServerName { get; set; }
            public string ServerIp { get; set; }
            public string Port { get; set; }
            public string DisplayName { get; set; }
            public string Uri { get; set; }
        }

        // 不再需要手动输入打印机名称的对话框，保持主界面简单
    }
}


