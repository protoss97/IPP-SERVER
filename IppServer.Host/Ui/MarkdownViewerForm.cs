using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace IppServer.Host.Ui
{
    /// <summary>
    /// 内置 Markdown 查看窗口：把 README.md 渲染成 HTML 后用 WebBrowser 显示，
    /// 而不是让用户去看 .md 源文件（或跳转到外部浏览器）。
    /// </summary>
    internal sealed class MarkdownViewerForm : Form
    {
        private readonly WebBrowser _browser;
        private readonly string _documentPath;

        public MarkdownViewerForm(string title, string markdown, string documentPath)
        {
            _documentPath = documentPath;

            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(980, 760);
            MinimumSize = new Size(640, 480);
            Icon = SystemIcons.Information;

            // IE11 渲染模式，否则表格/代码块的 CSS 会很难看
            EnableModernBrowserEmulation();

            _browser = new WebBrowser
            {
                Dock = DockStyle.Fill,
                IsWebBrowserContextMenuEnabled = true,
                ScriptErrorsSuppressed = true,
                AllowNavigation = true
            };

            var toolStrip = new ToolStrip
            {
                GripStyle = ToolStripGripStyle.Hidden,
                BackColor = Color.White,
                Padding = new Padding(6, 3, 6, 3)
            };

            var reloadButton = new ToolStripButton("↻ 重新加载") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            reloadButton.Click += (_, _) => LoadMarkdownFile();

            var openFolderButton = new ToolStripButton("📂 打开所在文件夹") { DisplayStyle = ToolStripItemDisplayStyle.Text };
            openFolderButton.Click += (_, _) => OpenContainingFolder();

            var closeButton = new ToolStripButton("关闭") { DisplayStyle = ToolStripItemDisplayStyle.Text, Alignment = ToolStripItemAlignment.Right };
            closeButton.Click += (_, _) => Close();

            toolStrip.Items.Add(reloadButton);
            toolStrip.Items.Add(new ToolStripSeparator());
            toolStrip.Items.Add(openFolderButton);
            toolStrip.Items.Add(closeButton);

            Controls.Add(_browser);
            Controls.Add(toolStrip);

            // 外部链接交给系统浏览器打开，避免在嵌入的 IE 里乱跳
            _browser.Navigating += OnBrowserNavigating;

            LoadDocument(markdown);
        }

        private void LoadDocument(string markdown)
        {
            try
            {
                var html = MarkdownRenderer.ToHtml(markdown);
                _browser.DocumentText = html;
            }
            catch (Exception ex)
            {
                _browser.DocumentText =
                    "<html><body style=\"font-family:Microsoft YaHei\"><h2>渲染失败</h2><p>"
                    + System.Net.WebUtility.HtmlEncode(ex.Message)
                    + "</p></body></html>";
            }
        }

        private void LoadMarkdownFile()
        {
            try
            {
                if (File.Exists(_documentPath))
                {
                    LoadDocument(File.ReadAllText(_documentPath));
                }
                else
                {
                    MessageBox.Show(this, "使用说明文档已不存在：" + _documentPath, "使用说明",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "读取使用说明失败：" + ex.Message, "使用说明",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenContainingFolder()
        {
            try
            {
                var folder = Path.GetDirectoryName(_documentPath);
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
                }
            }
            catch
            {
                // 打开失败忽略
            }
        }

        private void OnBrowserNavigating(object sender, WebBrowserNavigatingEventArgs e)
        {
            var url = e.Url?.ToString() ?? string.Empty;

            // 页内锚点、about:blank 放行
            if (string.IsNullOrEmpty(url) || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // 其他链接（http/https/mailto 等）交给系统处理
            e.Cancel = true;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                // 打开失败忽略
            }
        }

        /// <summary>
        /// WebBrowser 默认可能按 IE7 模式渲染，设置为 IE11 模式（11001）。
        /// 写入 HKCU 的 FeatureControl，用户级、无需管理员权限。
        /// </summary>
        private static void EnableModernBrowserEmulation()
        {
            try
            {
                var exeName = Path.GetFileName(Application.ExecutablePath);
                const string keyPath = @"Software\Microsoft\Internet Explorer\Main\FeatureControl\FEATURE_BROWSER_EMULATION";

                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key != null)
                    {
                        key.SetValue(exeName, 11001, RegistryValueKind.DWord);
                        // 兼容调试宿主名称
                        key.SetValue(exeName + ".vshost", 11001, RegistryValueKind.DWord);
                    }
                }
            }
            catch
            {
                // 写注册表失败时仍可用，只是样式退化为旧内核
            }
        }
    }
}
