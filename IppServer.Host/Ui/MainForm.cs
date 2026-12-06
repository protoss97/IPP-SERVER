using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Printing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Management;
using System.Runtime.InteropServices;
using IppServer.Host.Configuration;
using IppServer.Host.Printing;
using IppServer.Host.TcpRaw;
using Microsoft.Win32;
using System.Reflection;

namespace IppServer.Host.Ui
{
    internal sealed class MainForm : Form
    {
        /// <summary>首次运行时的默认管理员密码</summary>
        internal const string DefaultAdminPassword = WebUI.AuthManager.DefaultPassword;

        private readonly BindingList<string> _installedPrinters = new BindingList<string>();

        /// <summary>TCP 任务表格的打印机选项（首位是空项，表示"尚未选择"，避免组合框抛"值无效"）</summary>
        private readonly BindingList<string> _tcpPrinterChoices = new BindingList<string>();
        private BindingList<PrinterMapping> _printerMappings;

        /// <summary>IPP 映射表的打印机选项（含已映射但可能已卸载的打印机，避免组合框抛"值无效"）</summary>
        private readonly BindingList<string> _mappingPrinterChoices = new BindingList<string>();

        private readonly TabControl _tabControl = new TabControl();
        private readonly TabPage _configTab = new TabPage("IPP打印服务");
        private readonly TabPage _tcpTab = new TabPage("TCP端口服务");
        private readonly TabPage _logTab = new TabPage("运行日志");
        private readonly TabPage _restrictionTab = new TabPage("IP/MAC限制");
        private readonly TabPage _aboutTab = new TabPage("关于");
        private readonly ComboBox _interfaceCombo = new ComboBox();
        private readonly Button _refreshInterfacesButton = new Button();
        private readonly NumericUpDown _portInput = new NumericUpDown();
        private readonly TextBox _pathTextBox = new TextBox();
        private readonly Label _effectiveUrlLabel = new Label();
        private readonly ListBox _installedPrintersListBox = new ListBox();
        private readonly TextBox _queueNameTextBox = new TextBox();
        private readonly Button _refreshPrintersButton = new Button();
        private readonly Button _addMappingButton = new Button();
        private readonly Button _removeMappingButton = new Button();
        private readonly DataGridView _mappingGrid = new DataGridView();
        private readonly DataGridView _tcpTaskGrid = new DataGridView();
        private readonly Button _tcpAddButton = new Button();
        private readonly Button _tcpRemoveButton = new Button();
        private readonly Button _tcpStartButton = new Button();
        private readonly Button _tcpStopButton = new Button();
        private readonly CheckBox _enableTcpServiceCheckBox = new CheckBox();
        private readonly Label _tcpStatusLabel = new Label();
        private readonly Button _startButton = new Button();
        private readonly Button _stopButton = new Button();
        private readonly Button _saveButton = new Button();
        private readonly Button _installServiceButton = new Button();
        private readonly Button _restartSpoolerButton = new Button();
        private readonly CheckBox _autoStartCheckBox = new CheckBox();
        private readonly CheckBox _runOnBootCheckBox = new CheckBox();
        private readonly CheckBox _enableMdnsCheckBox = new CheckBox();

        /// <summary>自动重启间隔（分钟，0 = 禁用）</summary>
        private readonly NumericUpDown _restartMinutesInput = new NumericUpDown();
        private readonly Label _statusLabel = new Label();
        private readonly Label _sharedStatusLabel = new Label();
        private readonly RichTextBox _logTextBox = new RichTextBox();
        private readonly Button _clearLogButton = new Button();
        private readonly BindingList<InterfaceOption> _interfaceOptions = new BindingList<InterfaceOption>();
        private bool _isUpdatingNetworkInputs;
        private DataGridViewComboBoxColumn _printerComboColumn;
        private DataGridViewComboBoxColumn _tcpPrinterComboColumn;
        private DataGridViewComboBoxColumn _tcpModeComboColumn;
        private bool _queueNameDirty;
        private bool _suppressQueueSuggestion;
        private bool _initializingOptions;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayStartMenuItem;
        private ToolStripMenuItem _trayStopMenuItem;
        /// <summary>开机自启动计划任务的名称</summary>
        private const string AutoRunTaskName = "IppServerAutoStart";

        private readonly bool _launchedFromAutorun;
        private bool _trayBalloonShown;
        private Icon _appIcon;
        private const string AutoRunRegistryValue = "IPPServerHost";

        private AppSettings _settings;
        private IppServerHost _host;
        private Tcp9100PrintServer _tcpServer;
        private System.IO.FileSystemWatcher _configWatcher;
        private bool _isReloadingConfig;
        private BindingList<TcpPrinterTask> _tcpTasks;
        private bool _suppressAutoSave;
        private readonly HostBasedPrinterDetector _hostPrinterDetector = new HostBasedPrinterDetector();
        private string _lastTcpPrinterSelection = string.Empty;
        
        // IP/MAC限制管理控件
        private readonly CheckBox _enableRestrictionCheckBox = new CheckBox();
        private readonly RadioButton _whitelistRadioButton = new RadioButton();
        private readonly RadioButton _blacklistRadioButton = new RadioButton();
        private readonly DataGridView _ipRulesGrid = new DataGridView();
        private readonly DataGridView _macRulesGrid = new DataGridView();
        private readonly Button _addIpRuleButton = new Button();
        private readonly Button _removeIpRuleButton = new Button();
        private readonly Button _addMacRuleButton = new Button();
        private readonly Button _removeMacRuleButton = new Button();
        private readonly BindingList<string> _ipRulesList = new BindingList<string>();
        private readonly BindingList<string> _macRulesList = new BindingList<string>();

        public MainForm(bool launchedFromAutorun = false)
        {
            _launchedFromAutorun = launchedFromAutorun;
            Text = "IPP Server 管理控制台";
            Width = 900;
            Height = 700;
            Font = new System.Drawing.Font("Segoe UI", 9F);
            BackColor = System.Drawing.Color.WhiteSmoke;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;

            _settings = AppSettingsStore.Load();
            _suppressAutoSave = true;
            SetPrinterMappingsList(new BindingList<PrinterMapping>(_settings.PrinterMappings ?? new List<PrinterMapping>()));
            SetTcpTaskList(new BindingList<TcpPrinterTask>(_settings.TcpPrinterTasks ?? new List<TcpPrinterTask>()));
            _suppressAutoSave = false;
            _tcpServer = new Tcp9100PrintServer(AppendLog);

            // 清理历史遗留的无效 TCP 9100 任务（旧版本允许把主机型/GDI 打印机加进来）
            PurgeInvalidTcpTasks();
            
            // 首次运行：自动设置默认管理员密码 123456，避免 Web 管理界面无法登录
            if (string.IsNullOrEmpty(_settings.AdminPasswordHash))
            {
                _settings.AdminPasswordHash = WebUI.AuthManager.HashPassword(DefaultAdminPassword);
                _settings.IsDefaultPassword = true;
                Configuration.AppSettingsStore.Save(_settings);
                Configuration.AdminPasswordInitializer.RemoveInitToken();

                AppendLog($"提示：已设置默认管理员密码 {DefaultAdminPassword}（首次运行自动生成）");
                AppendLog("      请尽快在「系统管理 → 系统参数」中修改为自定义密码。");
            }

            LoadApplicationIcon();
            InitializeLayout();
            InitializeTrayIcon();
            LoadNetworkInterfaceOptions();
            BindData();
            WireEvents();
            LoadInstalledPrinters();
            InitializeOptionStates();
            InitializeConfigWatcher();
            TryAutoStartServiceOnLaunch();
        }
        
        private void InitializeConfigWatcher()
        {
            try
            {
                // 与 AppSettingsStore 使用相同的配置文件路径（%ProgramData%\IppServer\appsettings.json）
                var configPath = Configuration.AppSettingsStore.GetPath();
                var configDir = System.IO.Path.GetDirectoryName(configPath);
                var configFile = System.IO.Path.GetFileName(configPath);
                
                _configWatcher = new System.IO.FileSystemWatcher(configDir, configFile)
                {
                    NotifyFilter = System.IO.NotifyFilters.LastWrite | System.IO.NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                
                _configWatcher.Changed += (sender, e) =>
                {
                    // 延迟一下，避免文件还在写入时读取
                    System.Threading.Thread.Sleep(100);
                    
                    // 确保在UI线程中执行
                    if (InvokeRequired)
                    {
                        Invoke(new System.Action(() => ReloadConfigFromFile()));
                    }
                    else
                    {
                        ReloadConfigFromFile();
                    }
                };
            }
            catch (Exception ex)
            {
                AppendLog($"初始化配置文件监控失败：{ex.Message}");
            }
        }
        
        private void ReloadConfigFromFile()
        {
            if (_isReloadingConfig)
            {
                return; // 避免重复加载
            }
            
            try
            {
                _isReloadingConfig = true;

                var newSettings = AppSettingsStore.Load();

                if (!AreSettingsEqual(_settings, newSettings))
                {
                    ExecuteWithAutoSaveSuspended(() =>
                    {
                        _settings = newSettings;
                        SetPrinterMappingsList(new BindingList<PrinterMapping>(_settings.PrinterMappings ?? new List<PrinterMapping>()));
                        SetTcpTaskList(new BindingList<TcpPrinterTask>(_settings.TcpPrinterTasks ?? new List<TcpPrinterTask>()));

                        BindData();
                        LoadNetworkInterfaceOptions();
                        InitializeOptionStates();
                    });

                    if (_host != null)
                    {
                        var displayPrefix = NormalizeBasePrefixForDisplay(_settings.BasePrefix);
                        UpdateStatus(true, displayPrefix);
                    }

                    AppendLog("检测到配置文件已更新，已自动刷新界面");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"重新加载配置失败：{ex.Message}");
            }
            finally
            {
                _isReloadingConfig = false;
            }
        }
        
        private bool AreSettingsEqual(AppSettings s1, AppSettings s2)
        {
            if (s1 == null || s2 == null)
            {
                return s1 == s2;
            }
            
            if (s1.BasePrefix != s2.BasePrefix)
            {
                return false;
            }

            if (s1.EnableTcp9100Service != s2.EnableTcp9100Service)
            {
                return false;
            }
            
            // 比较IP/MAC限制设置
            if (!AreIpMacRestrictionsEqual(s1.IpMacRestriction, s2.IpMacRestriction))
            {
                return false;
            }
            
            if (s1.PrinterMappings == null && s2.PrinterMappings == null)
            {
                return true;
            }
            
            if (s1.PrinterMappings == null || s2.PrinterMappings == null)
            {
                return false;
            }
            
            if (s1.PrinterMappings.Count != s2.PrinterMappings.Count)
            {
                return false;
            }
            
            var mappings1 = s1.PrinterMappings.OrderBy(m => m.QueueName).ThenBy(m => m.PrinterName).ToList();
            var mappings2 = s2.PrinterMappings.OrderBy(m => m.QueueName).ThenBy(m => m.PrinterName).ToList();
            
            for (int i = 0; i < mappings1.Count; i++)
            {
                if (mappings1[i].QueueName != mappings2[i].QueueName ||
                    mappings1[i].PrinterName != mappings2[i].PrinterName)
                {
                    return false;
                }
            }
            
            return AreTcpTasksEqual(s1.TcpPrinterTasks, s2.TcpPrinterTasks);
        }
        
        private static bool AreIpMacRestrictionsEqual(Configuration.IpMacRestriction r1, Configuration.IpMacRestriction r2)
        {
            if (r1 == null && r2 == null)
            {
                return true;
            }
            
            if (r1 == null || r2 == null)
            {
                return false;
            }
            
            if (r1.Enabled != r2.Enabled)
            {
                return false;
            }
            
            if (r1.WhitelistMode != r2.WhitelistMode)
            {
                return false;
            }
            
            // 比较IP规则
            if (r1.IpRules == null && r2.IpRules == null)
            {
                // 继续比较MAC规则
            }
            else if (r1.IpRules == null || r2.IpRules == null)
            {
                return false;
            }
            else if (r1.IpRules.Count != r2.IpRules.Count)
            {
                return false;
            }
            else
            {
                var rules1 = r1.IpRules.OrderBy(r => r).ToList();
                var rules2 = r2.IpRules.OrderBy(r => r).ToList();
                for (int i = 0; i < rules1.Count; i++)
                {
                    if (rules1[i] != rules2[i])
                    {
                        return false;
                    }
                }
            }
            
            // 比较MAC规则
            if (r1.MacRules == null && r2.MacRules == null)
            {
                return true;
            }
            
            if (r1.MacRules == null || r2.MacRules == null)
            {
                return false;
            }
            
            if (r1.MacRules.Count != r2.MacRules.Count)
            {
                return false;
            }
            
            var macRules1 = r1.MacRules.OrderBy(r => r).ToList();
            var macRules2 = r2.MacRules.OrderBy(r => r).ToList();
            for (int i = 0; i < macRules1.Count; i++)
            {
                if (macRules1[i] != macRules2[i])
                {
                    return false;
                }
            }
            
            return true;
        }

        private static bool AreTcpTasksEqual(List<TcpPrinterTask> first, List<TcpPrinterTask> second)
        {
            if ((first == null || first.Count == 0) && (second == null || second.Count == 0))
            {
                return true;
            }

            if (first == null || second == null)
            {
                return false;
            }

            if (first.Count != second.Count)
            {
                return false;
            }

            var ordered1 = first.OrderBy(t => t.Port)
                .ThenBy(t => t.PrinterName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.PrintMode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var ordered2 = second.OrderBy(t => t.Port)
                .ThenBy(t => t.PrinterName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.PrintMode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (int i = 0; i < ordered1.Count; i++)
            {
                if (!string.Equals(ordered1[i].PrinterName, ordered2[i].PrinterName, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ordered1[i].PrintMode, ordered2[i].PrintMode, StringComparison.OrdinalIgnoreCase) ||
                    ordered1[i].Port != ordered2[i].Port)
                {
                    return false;
                }
            }

            return true;
        }

        private void InitializeLayout()
        {
            var rootLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2,
                Padding = new Padding(0),
                BackColor = System.Drawing.Color.White
            };
            rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            // 底部状态栏高度控制得更紧凑一些
            rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));

            _tabControl.Dock = DockStyle.Fill;
            rootLayout.Controls.Add(_tabControl, 0, 0);
            rootLayout.Controls.Add(CreateSharedStatusPanel(), 0, 1);
            Controls.Add(rootLayout);

            var mainLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 3,
                Padding = new Padding(12),
                BackColor = System.Drawing.Color.White
            };
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 190));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));

            mainLayout.Controls.Add(CreateListenerGroup(), 0, 0);
            mainLayout.Controls.Add(CreateSharingGroup(), 0, 1);
            mainLayout.Controls.Add(CreateAutoRestartGroup(), 0, 2);
            mainLayout.Controls.Add(CreateActionsPanel(), 0, 3);

            _configTab.Padding = new Padding(3);
            _configTab.Controls.Add(mainLayout);
            _tabControl.TabPages.Add(_configTab);

            InitializeTcpTab();
            InitializeRestrictionTab();
            InitializeLogTab();
            InitializeAboutTab();
        }

        private Control CreateListenerGroup()
        {
            var group = new GroupBox
            {
                Text = "监听设置",
                Dock = DockStyle.Fill
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 4,
                Padding = new Padding(10, 8, 10, 8)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            layout.Controls.Add(new Label { Text = "监听网卡：", TextAlign = System.Drawing.ContentAlignment.MiddleRight, Dock = DockStyle.Fill }, 0, 0);
            _interfaceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _interfaceCombo.Dock = DockStyle.Fill;
            layout.Controls.Add(_interfaceCombo, 1, 0);

            _refreshInterfacesButton.Text = "刷新网卡";
            _refreshInterfacesButton.Width = 100;
            layout.Controls.Add(_refreshInterfacesButton, 2, 0);

            layout.Controls.Add(new Label { Text = "监听端口：", TextAlign = System.Drawing.ContentAlignment.MiddleRight, Dock = DockStyle.Fill }, 0, 1);
            _portInput.Minimum = 1;
            _portInput.Maximum = 65535;
            _portInput.Value = 631;
            _portInput.Dock = DockStyle.Left;
            _portInput.Width = 120;
            layout.Controls.Add(_portInput, 1, 1);
            layout.Controls.Add(new Label { Text = "范围 1 - 65535", TextAlign = System.Drawing.ContentAlignment.MiddleLeft, Dock = DockStyle.Fill }, 2, 1);

            layout.Controls.Add(new Label { Text = "访问路径：", TextAlign = System.Drawing.ContentAlignment.MiddleRight, Dock = DockStyle.Fill }, 0, 2);
            _pathTextBox.Text = "/printers/";
            _pathTextBox.Dock = DockStyle.Fill;
            layout.SetColumnSpan(_pathTextBox, 2);
            layout.Controls.Add(_pathTextBox, 1, 2);

            layout.Controls.Add(new Label { Text = "示例地址：", TextAlign = System.Drawing.ContentAlignment.MiddleRight, Dock = DockStyle.Fill }, 0, 3);
            _effectiveUrlLabel.AutoSize = true;
            _effectiveUrlLabel.Text = "HTTP: http://0.0.0.0:631/printers/\r\nIPP:   ipp://0.0.0.0:631/printers/";
            _effectiveUrlLabel.Dock = DockStyle.Fill;
            _effectiveUrlLabel.ForeColor = System.Drawing.Color.DimGray;
            layout.SetColumnSpan(_effectiveUrlLabel, 2);
            layout.Controls.Add(_effectiveUrlLabel, 1, 3);

            group.Controls.Add(layout);
            return group;
        }

        private Control CreateSharingGroup()
        {
            var group = new GroupBox
            {
                Text = "共享打印机",
                Dock = DockStyle.Fill
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(10)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            layout.Controls.Add(CreateInstalledPrintersPanel(), 0, 0);
            layout.Controls.Add(CreateSharedPrintersPanel(), 1, 0);

            group.Controls.Add(layout);
            return group;
        }

        private Control CreateInstalledPrintersPanel()
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 3
            };
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

            var header = new TableLayoutPanel
            {
                ColumnCount = 2,
                Dock = DockStyle.Fill
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var installedLabel = new Label
            {
                Text = "已安装打印机",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft
            };
            header.Controls.Add(installedLabel, 0, 0);

            _refreshPrintersButton.Text = "刷新列表";
            _refreshPrintersButton.AutoSize = false;
            _refreshPrintersButton.Width = 90;
            _refreshPrintersButton.Height = 28;
            _refreshPrintersButton.Margin = new Padding(0, 2, 0, 0);
            _refreshPrintersButton.Anchor = AnchorStyles.Right;
            header.Controls.Add(_refreshPrintersButton, 1, 0);

            panel.Controls.Add(header, 0, 0);

            _installedPrintersListBox.Dock = DockStyle.Fill;
            _installedPrintersListBox.BorderStyle = BorderStyle.FixedSingle;
            panel.Controls.Add(_installedPrintersListBox, 0, 1);

            var queueRow = new TableLayoutPanel
            {
                ColumnCount = 3,
                Dock = DockStyle.Fill,
                Padding = new Padding(0, 5, 0, 0)
            };
            queueRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            queueRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            queueRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var queueLabel = new Label
            {
                Text = "队列名称：",
                AutoSize = true,
                Anchor = AnchorStyles.Left
            };
            queueRow.Controls.Add(queueLabel, 0, 0);

            _queueNameTextBox.Dock = DockStyle.Fill;
            queueRow.Controls.Add(_queueNameTextBox, 1, 0);

            _addMappingButton.Text = "添加共享";
            _addMappingButton.AutoSize = false;
            _addMappingButton.Width = 110;
            _addMappingButton.Height = 28;
            _addMappingButton.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            _addMappingButton.Margin = new Padding(10, 0, 0, 0);
            queueRow.Controls.Add(_addMappingButton, 2, 0);

            panel.Controls.Add(queueRow, 0, 2);

            return panel;
        }

        private Control CreateSharedPrintersPanel()
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2
            };
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var top = new TableLayoutPanel
            {
                ColumnCount = 2,
                Dock = DockStyle.Fill
            };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));

            var sharedLabel = new Label
            {
                Text = "已共享的打印机",
                AutoSize = true,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                Anchor = AnchorStyles.Left
            };
            top.Controls.Add(sharedLabel, 0, 0);

            _removeMappingButton.Text = "删除选中";
            _removeMappingButton.AutoSize = false;
            _removeMappingButton.Dock = DockStyle.Fill;
            _removeMappingButton.Height = 28;
            top.Controls.Add(_removeMappingButton, 1, 0);
            panel.Controls.Add(top, 0, 0);

            _mappingGrid.Dock = DockStyle.Fill;
            _mappingGrid.AutoGenerateColumns = false;
            _mappingGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _mappingGrid.MultiSelect = false;
            _mappingGrid.AllowUserToAddRows = false;
            _mappingGrid.EditMode = DataGridViewEditMode.EditOnEnter;
            _mappingGrid.ReadOnly = false;
            _mappingGrid.BorderStyle = BorderStyle.FixedSingle;
            if (_mappingGrid.Columns.Count == 0)
            {
                _mappingGrid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    HeaderText = "队列名称",
                    DataPropertyName = nameof(PrinterMapping.QueueName),
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
                });
                _printerComboColumn = new DataGridViewComboBoxColumn
                {
                    HeaderText = "目标打印机",
                    DataPropertyName = nameof(PrinterMapping.PrinterName),
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                    DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
                    FlatStyle = FlatStyle.Standard,
                    DataSource = _installedPrinters
                };
                _mappingGrid.Columns.Add(_printerComboColumn);
            }
            panel.Controls.Add(_mappingGrid, 0, 1);

            return panel;
        }

        private Control CreateActionsPanel()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(0, 8, 0, 0)
            };
            // 复选框约占 44%，按钮区占 56%：五个按钮（含较长的"重启打印后台"）才能排在一行
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));

            var optionsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };

            _autoStartCheckBox.Text = "启动后自动开启服务";
            _autoStartCheckBox.AutoSize = true;
            optionsPanel.Controls.Add(_autoStartCheckBox);

            _runOnBootCheckBox.Text = "开启自启动";
            _runOnBootCheckBox.AutoSize = true;
            optionsPanel.Controls.Add(_runOnBootCheckBox);

            _enableMdnsCheckBox.Text = "开启mDNS发现服务";
            _enableMdnsCheckBox.AutoSize = true;
            optionsPanel.Controls.Add(_enableMdnsCheckBox);

            var buttonsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = true
            };

            _startButton.Text = "启动服务";
            _stopButton.Text = "停止服务";
            _stopButton.Enabled = false;
            _saveButton.Text = "保存配置";
            _installServiceButton.Text = "设置管理员密码";

            _restartSpoolerButton.Text = "重启打印后台";

            // 只把新增按钮加宽到能完整显示 6 个汉字，其余按钮保持原尺寸避免换行
            _restartSpoolerButton.Width = 92;

            // 收紧按钮间距，给单行留出余量
            foreach (var bottomButton in new[] { _startButton, _stopButton, _saveButton, _installServiceButton, _restartSpoolerButton })
            {
                bottomButton.Margin = new Padding(2, 2, 2, 2);
            }

            buttonsPanel.Controls.Add(_installServiceButton);
            buttonsPanel.Controls.Add(_restartSpoolerButton);
            buttonsPanel.Controls.Add(_saveButton);
            buttonsPanel.Controls.Add(_stopButton);
            buttonsPanel.Controls.Add(_startButton);

            layout.Controls.Add(optionsPanel, 0, 0);
            layout.Controls.Add(buttonsPanel, 1, 0);

            return layout;
        }

        /// <summary>自动重启设置分组（独立一行，避免与底部按钮区争抢高度）</summary>
        private Control CreateAutoRestartGroup()
        {
            var group = new GroupBox
            {
                Text = "自动重启",
                Dock = DockStyle.Fill
            };

            var panel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Padding = new Padding(10, 6, 10, 6)
            };

            panel.Controls.Add(new Label
            {
                Text = "每隔",
                AutoSize = true,
                Margin = new Padding(0, 6, 4, 0)
            });

            _restartMinutesInput.Minimum = 0;
            _restartMinutesInput.Maximum = 1440;
            _restartMinutesInput.Width = 60;
            _restartMinutesInput.Margin = new Padding(0, 3, 4, 0);
            panel.Controls.Add(_restartMinutesInput);

            panel.Controls.Add(new Label
            {
                Text = "分钟重启服务（0=禁用）：运行超过该时长后，在空闲时重启打印服务以释放缓存、恢复监听（不退出程序）",
                AutoSize = true,
                Margin = new Padding(0, 6, 0, 0)
            });

            group.Controls.Add(panel);
            return group;
        }

        private Control CreateSharedStatusPanel()
        {
            var panel = new Panel
            {
                Dock = DockStyle.Fill,
                // 紧凑的上下内边距，让状态栏高度更贴合文字
                Padding = new Padding(12, 4, 12, 4),
                BackColor = Color.FromArgb(245, 245, 245)
            };

            // 使用水平布局：前缀 + IPP 状态 + TCP 状态，分别可以设置颜色
            var layout = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = false,
                Padding = new Padding(0, 0, 0, 0)
            };

            _sharedStatusLabel.AutoSize = true;
            _sharedStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            _sharedStatusLabel.Font = new Font(Font, FontStyle.Bold);
            _sharedStatusLabel.Text = "服务状态：";
            layout.Controls.Add(_sharedStatusLabel);

            _statusLabel.AutoSize = false;
            _statusLabel.AutoSize = true;
            _statusLabel.Margin = new Padding(8, 0, 0, 0);
            _statusLabel.Text = "IPP 服务：未就绪";
            _statusLabel.ForeColor = Color.Gray;
            layout.Controls.Add(_statusLabel);

            // 两个服务状态之间的竖线分隔符
            var separatorLabel = new Label
            {
                AutoSize = true,
                Text = "|",
                ForeColor = Color.Gray,
                Margin = new Padding(8, 0, 8, 0)
            };
            layout.Controls.Add(separatorLabel);

            _tcpStatusLabel.AutoSize = false;
            _tcpStatusLabel.AutoSize = true;
            _tcpStatusLabel.Margin = new Padding(0, 0, 0, 0);
            _tcpStatusLabel.Text = "TCP 9100 服务：离线";
            _tcpStatusLabel.ForeColor = Color.Gray;

            layout.Controls.Add(_tcpStatusLabel);

            panel.Controls.Add(layout);

            UpdateSharedStatusLabelText();

            return panel;
        }

        private void InitializeLogTab()
        {
            var logLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2,
                ColumnCount = 1,
                Padding = new Padding(5)
            };
            logLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            logLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

            _logTextBox.Dock = DockStyle.Fill;
            _logTextBox.ReadOnly = true;
            _logTextBox.BackColor = System.Drawing.Color.Black;
            _logTextBox.ForeColor = System.Drawing.Color.LightGreen;
            _logTextBox.Font = new System.Drawing.Font("Consolas", 9);
            _logTextBox.BorderStyle = BorderStyle.FixedSingle;

            logLayout.Controls.Add(_logTextBox, 0, 0);

            var footer = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                Dock = DockStyle.Fill
            };
            _clearLogButton.Text = "清空日志";
            footer.Controls.Add(_clearLogButton);
            logLayout.Controls.Add(footer, 0, 1);

            _logTab.Controls.Add(logLayout);
            _tabControl.TabPages.Add(_logTab);
        }

        private void InitializeAboutTab()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(20),
                BackColor = Color.White
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));

            var logoPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 1
            };
            var logoPicture = new PictureBox
            {
                Width = 120,
                Height = 120,
                SizeMode = PictureBoxSizeMode.Zoom, // 保持原图比例缩放
                Anchor = AnchorStyles.None,
                Margin = new Padding(0)
            };
            logoPicture.Image = LoadAboutLogoImage();
            logoPanel.Controls.Add(logoPicture, 0, 0);
            layout.Controls.Add(logoPanel, 0, 0);

            var titlePanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            titlePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
            titlePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 40));

            var titleLabel = new Label
            {
                Text = "IPP Server 管理控制台",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.BottomCenter,
                Font = new Font(Font.FontFamily, 14, FontStyle.Bold)
            };
            titlePanel.Controls.Add(titleLabel, 0, 0);

            var versionLabel = new Label
            {
                Text = $"版本：{GetVersionDisplayText()}",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.TopCenter,
                ForeColor = Color.DimGray
            };
            titlePanel.Controls.Add(versionLabel, 0, 1);
            layout.Controls.Add(titlePanel, 0, 1);

            var featureGroup = new GroupBox
            {
                Text = "核心功能",
                Dock = DockStyle.Fill
            };
            // 功能较多，用只读多行文本框承载，内容超出时可滚动查看
            var featureBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                WordWrap = false,
                ScrollBars = ScrollBars.Both,
                BorderStyle = BorderStyle.None,
                BackColor = SystemColors.Control,
                Font = Font,
                Text = BuildFeatureSummary()
            };
            featureGroup.Controls.Add(featureBox);
            layout.Controls.Add(featureGroup, 0, 2);

            var infoGroup = new GroupBox
            {
                Text = "关于我们",
                Dock = DockStyle.Fill
            };
            var infoLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 5,
                Padding = new Padding(10, 6, 10, 6)
            };
            infoLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
            infoLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            infoLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            infoLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            infoLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            infoLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            infoLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            void AddInfoRow(string label, string value, int row)
            {
                infoLayout.Controls.Add(new Label
                {
                    Text = label,
                    TextAlign = ContentAlignment.MiddleRight,
                    Dock = DockStyle.Fill,
                    ForeColor = Color.DimGray
                }, 0, row);
                infoLayout.Controls.Add(new Label
                {
                    Text = value,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Dock = DockStyle.Fill
                }, 1, row);
            }

            AddInfoRow("作   者：", "草原企鹅", 0);
            AddInfoRow("联系方式：", "tyq@qq.com", 1);
            AddInfoRow("微信：", "15242609", 2);
            AddInfoRow("项目主页：", "https://github.com/btwise/ipp-server", 3);

            infoGroup.Controls.Add(infoLayout);
            layout.Controls.Add(infoGroup, 0, 3);

            // 使用说明入口：README.md 与程序放在同一目录即可打开
            var guidePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(0, 8, 0, 0)
            };
            var openGuideButton = new Button
            {
                Text = "📖 打开使用说明",
                AutoSize = true,
                Padding = new Padding(8, 4, 8, 4)
            };
            openGuideButton.Click += (_, _) => OpenUserGuide();
            guidePanel.Controls.Add(openGuideButton);
            layout.Controls.Add(guidePanel, 0, 4);

            _aboutTab.Padding = new Padding(3);
            _aboutTab.Controls.Add(layout);
            _tabControl.TabPages.Add(_aboutTab);
        }

        /// <summary>
        /// 打开随程序发布的使用说明（README.md）。
        /// 打包时会把 README.md 放到 exe 同目录。
        /// </summary>
        private void OpenUserGuide()
        {
            try
            {
                var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
                var candidates = new[]
                {
                    Path.Combine(baseDirectory, "README.md"),
                    Path.Combine(baseDirectory, "使用说明.md"),
                    Path.Combine(baseDirectory, "docs", "README.md"),
                    Path.GetFullPath(Path.Combine(baseDirectory, "..", "README.md"))
                };

                foreach (var candidate in candidates)
                {
                    if (File.Exists(candidate))
                    {
                        // 内置窗口渲染显示（不弹记事本、不跳浏览器）
                        var markdown = File.ReadAllText(candidate);
                        using (var viewer = new MarkdownViewerForm("IPP Server 使用说明", markdown, candidate))
                        {
                            viewer.ShowDialog(this);
                        }

                        return;
                    }
                }

                MessageBox.Show(
                    "未找到使用说明文档（README.md）。\r\n\r\n请确认 README.md 与本程序放在同一目录，或前往项目主页查看在线文档。",
                    "使用说明",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("打开使用说明失败：" + ex.Message, "使用说明", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        private Image LoadAboutLogoImage()
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(name => name.EndsWith(".myself.png", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(resourceName))
                {
                    using var stream = assembly.GetManifestResourceStream(resourceName);
                    if (stream != null)
                    {
                        return Image.FromStream(stream);
                    }
                }
            }
            catch
            {
                // 忽略自定义 LOGO 加载异常
            }

            // 回退到应用图标
            return (_appIcon ?? Icon ?? SystemIcons.Application).ToBitmap();
        }

        private void InitializeTcpTab()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2,
                ColumnCount = 1,
                Padding = new Padding(8)
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));

            layout.Controls.Add(CreateTcpTaskPanel(), 0, 0);
            layout.Controls.Add(CreateTcpActionPanel(), 0, 1);

            _tcpTab.Padding = new Padding(3);
            _tcpTab.Controls.Add(layout);
            _tabControl.TabPages.Add(_tcpTab);
        }

        private Control CreateTcpTaskPanel()
        {
            var group = new GroupBox
            {
                Text = "TCP 打印任务",
                Dock = DockStyle.Fill
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2,
                ColumnCount = 1
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

            ConfigureTcpTaskGridColumns();
            _tcpTaskGrid.Dock = DockStyle.Fill;
            _tcpTaskGrid.AutoGenerateColumns = false;
            _tcpTaskGrid.DataSource = _tcpTasks;
            _tcpTaskGrid.AllowUserToAddRows = false;
            _tcpTaskGrid.AllowUserToDeleteRows = false;
            _tcpTaskGrid.RowHeadersVisible = false;
            _tcpTaskGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _tcpTaskGrid.RowPostPaint += (_, e) =>
            {
                if (e.RowIndex >= 0 && e.RowIndex < _tcpTaskGrid.Rows.Count)
                {
                    _tcpTaskGrid.Rows[e.RowIndex].Cells[0].Value = (e.RowIndex + 1).ToString();
                }
            };

            layout.Controls.Add(_tcpTaskGrid, 0, 0);

            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight
            };

            _tcpAddButton.Text = "添加";
            _tcpRemoveButton.Text = "删除";
            buttonPanel.Controls.Add(_tcpAddButton);
            buttonPanel.Controls.Add(_tcpRemoveButton);

            layout.Controls.Add(buttonPanel, 0, 1);

            group.Controls.Add(layout);
            return group;
        }

        private void ConfigureTcpTaskGridColumns()
        {
            if (_tcpTaskGrid.Columns.Count > 0)
            {
                return;
            }

            var indexColumn = new DataGridViewTextBoxColumn
            {
                HeaderText = "序号",
                Width = 60,
                ReadOnly = true,
                ValueType = typeof(string),
                SortMode = DataGridViewColumnSortMode.NotSortable
            };
            _tcpTaskGrid.Columns.Add(indexColumn);

            _tcpPrinterComboColumn = new DataGridViewComboBoxColumn
            {
                HeaderText = "打印机名称",
                DataPropertyName = nameof(TcpPrinterTask.PrinterName),
                DataSource = _tcpPrinterChoices,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
                FlatStyle = FlatStyle.Standard
            };
            _tcpTaskGrid.Columns.Add(_tcpPrinterComboColumn);

            var portColumn = new DataGridViewTextBoxColumn
            {
                HeaderText = "端口",
                DataPropertyName = nameof(TcpPrinterTask.Port),
                Width = 80
            };
            _tcpTaskGrid.Columns.Add(portColumn);

            _tcpModeComboColumn = new DataGridViewComboBoxColumn
            {
                HeaderText = "打印模式",
                DataPropertyName = nameof(TcpPrinterTask.PrintMode),
                DataSource = new[] { "自动", "RAW", "XPS" },
                Width = 120,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
                FlatStyle = FlatStyle.Standard
            };
            _tcpTaskGrid.Columns.Add(_tcpModeComboColumn);
        }

        private Control CreateTcpActionPanel()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));

            var optionPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown
            };

            _enableTcpServiceCheckBox.Text = "开启 TCP 9100 打印服务（随 IPP 服务启动）";
            _enableTcpServiceCheckBox.AutoSize = true;
            optionPanel.Controls.Add(_enableTcpServiceCheckBox);

            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft
            };

            _tcpStartButton.Text = "启动 TCP 服务";
            _tcpStopButton.Text = "停止 TCP 服务";
            _tcpStopButton.Enabled = false;
            buttonPanel.Controls.Add(_tcpStopButton);
            buttonPanel.Controls.Add(_tcpStartButton);

            layout.Controls.Add(optionPanel, 0, 0);
            layout.Controls.Add(buttonPanel, 1, 0);

            return layout;
        }

        private void BindData()
        {
            ApplyPrefixToInputs(_settings.BasePrefix);
            _installedPrintersListBox.DataSource = _installedPrinters;
            _mappingGrid.DataSource = _printerMappings;
            _tcpTaskGrid.DataSource = _tcpTasks;
        }

        private void PersistNetworkSettingsIfReady()
        {
            if (_isUpdatingNetworkInputs)
            {
                return;
            }
            PersistSettingsSilently();
        }

        private void ApplyPrefixToInputs(string prefix)
        {
            _isUpdatingNetworkInputs = true;
            try
            {
                var hostValue = "+";
                var port = 631;
                var path = "/printers/";

                if (!string.IsNullOrWhiteSpace(prefix))
                {
                    if (prefix.Contains("+:"))
                    {
                        hostValue = "+";
                        var sanitized = prefix.Replace("+", "127.0.0.1");
                        if (Uri.TryCreate(sanitized, UriKind.Absolute, out var uri))
                        {
                            port = uri.Port;
                            path = uri.AbsolutePath;
                        }
                    }
                    else if (Uri.TryCreate(prefix, UriKind.Absolute, out var uri))
                    {
                        hostValue = uri.Host;
                        port = uri.Port;
                        path = uri.AbsolutePath;
                    }
                }

                SelectInterface(hostValue);
                _portInput.Value = Math.Max(_portInput.Minimum, Math.Min(_portInput.Maximum, port));
                _pathTextBox.Text = NormalizePath(path);
            }
            finally
            {
                _isUpdatingNetworkInputs = false;
            }

            UpdateEffectiveUrlPreview();
        }

        private void SelectInterface(string hostValue)
        {
            if (string.IsNullOrWhiteSpace(hostValue))
            {
                hostValue = "+";
            }

            var option = _interfaceOptions.FirstOrDefault(o => string.Equals(o.Value, hostValue, StringComparison.OrdinalIgnoreCase));
            if (option == null)
            {
                option = new InterfaceOption(hostValue == "+" ? "所有网卡 (0.0.0.0)" : hostValue, hostValue);
                _interfaceOptions.Add(option);
            }

            _interfaceCombo.SelectedItem = option;
        }

        private void UpdateEffectiveUrlPreview()
        {
            if (_isUpdatingNetworkInputs)
            {
                return;
            }

            var hostValue = GetSelectedInterfaceValue();
            var port = (int)_portInput.Value;
            var path = NormalizePath(_pathTextBox.Text);
            var sampleHost = hostValue == "+" ? _interfaceOptions.FirstOrDefault(o => o.Value != "+" && o.Value != "127.0.0.1")?.Value ?? "示例IP" : hostValue;

            var httpPreview = hostValue == "+" ? $"http://0.0.0.0:{port}{path} (所有网卡)" : $"http://{hostValue}:{port}{path}";
            var ippPreview = $"ipp://{sampleHost}:{port}{path}";
            _effectiveUrlLabel.Text = $"HTTP: {httpPreview}{Environment.NewLine}IPP:   {ippPreview}";
        }

        private string BuildCurrentPrefix()
        {
            var hostValue = GetSelectedInterfaceValue();
            var port = (int)_portInput.Value;
            var path = NormalizePath(_pathTextBox.Text);
            var hostSegment = hostValue == "+" ? "+" : hostValue;
            return $"http://{hostSegment}:{port}{path}";
        }

        private string GetSelectedInterfaceValue()
        {
            return (_interfaceCombo.SelectedItem as InterfaceOption)?.Value ?? "+";
        }

        private bool ValidateListenerSettings()
        {
            var hostValue = GetSelectedInterfaceValue();
            var port = (int)_portInput.Value;

            if (!IsPortAvailable(hostValue, port))
            {
                MessageBox.Show($"端口 {port} 已被其他程序占用，请选择不同的端口。", "端口冲突", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            return true;
        }

        private void WireEvents()
        {
            _refreshPrintersButton.Click += (_, _) => LoadInstalledPrinters();
            _addMappingButton.Click += (_, _) => AddMapping(autoGenerateQueue: false, showNotification: false);
            _removeMappingButton.Click += (_, _) => RemoveMapping();
            _startButton.Click += (_, _) => StartIppServiceFromUi();
            _stopButton.Click += (_, _) => StopIppServiceFromUi();
            _saveButton.Click += (_, _) => SaveSettings();
            _installServiceButton.Click += (_, _) => SetAdminPassword();
            _restartSpoolerButton.Click += (_, _) => RestartPrintSpooler();
            _installedPrintersListBox.SelectedIndexChanged += (_, _) => SuggestQueueNameFromSelection(force: true);
            _installedPrintersListBox.MouseDoubleClick += (_, _) =>
            {
                var hasCustomName = !string.IsNullOrWhiteSpace(_queueNameTextBox.Text);
                AddMapping(autoGenerateQueue: !hasCustomName, showNotification: true);
            };
            _clearLogButton.Click += (_, _) => ClearLog();
            _queueNameTextBox.TextChanged += (_, _) =>
            {
                if (_suppressQueueSuggestion)
                {
                    return;
                }
                _queueNameDirty = !string.IsNullOrWhiteSpace(_queueNameTextBox.Text);
            };
            _interfaceCombo.SelectedIndexChanged += (_, _) =>
            {
                UpdateEffectiveUrlPreview();
                PersistNetworkSettingsIfReady();
            };
            _refreshInterfacesButton.Click += (_, _) => LoadNetworkInterfaceOptions();
            _portInput.ValueChanged += (_, _) =>
            {
                UpdateEffectiveUrlPreview();
                PersistNetworkSettingsIfReady();
            };
            _pathTextBox.TextChanged += (_, _) =>
            {
                UpdateEffectiveUrlPreview();
                PersistNetworkSettingsIfReady();
            };
            _autoStartCheckBox.CheckedChanged += (_, _) => HandleAutoStartCheckChanged();
            _runOnBootCheckBox.CheckedChanged += (_, _) => HandleRunOnBootCheckChanged();
            _enableMdnsCheckBox.CheckedChanged += (_, _) => HandleEnableMdnsCheckChanged();
            _restartMinutesInput.ValueChanged += (_, _) => HandleRestartMinutesChanged();
            _tcpAddButton.Click += (_, _) => AddTcpTask();
            _tcpRemoveButton.Click += (_, _) => RemoveTcpTask();
            _tcpStartButton.Click += (_, _) => StartTcpServiceFromUi();
            _tcpStopButton.Click += (_, _) => StopTcpServiceFromUi();
            _enableTcpServiceCheckBox.CheckedChanged += (_, _) => HandleTcpServiceToggleChanged();
            _tcpTaskGrid.DataError += (_, args) => args.ThrowException = false;
            _tcpTaskGrid.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (_tcpTaskGrid.IsCurrentCellDirty)
                {
                    _tcpTaskGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
                }
            };
            _tcpTaskGrid.CellValueChanged += (_, e) => HandleTcpTaskCellValueChanged(e);
            // 兜底：任何组合框/单元格取值异常都不弹默认错误对话框，只记录一条日志
            _tcpTaskGrid.DataError += (_, ev) =>
            {
                ev.ThrowException = false;
                AppendLog("[界面] 表格单元格值无效（已忽略）：" + (ev.Exception?.Message ?? "未知"));
            };
            _tcpTaskGrid.CellBeginEdit += (_, e) => HandleTcpTaskCellBeginEdit(e);
            _mappingGrid.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (_mappingGrid.IsCurrentCellDirty)
                {
                    _mappingGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
                }
            };
            _mappingGrid.CellValueChanged += (_, _) => PersistSettingsSilently();
            _mappingGrid.DataError += (_, ev) =>
            {
                ev.ThrowException = false;
                AppendLog("[界面] 映射表单元格值无效（已忽略）：" + (ev.Exception?.Message ?? "未知"));
            };
        }

        private void InitializeOptionStates()
        {
            _initializingOptions = true;
            _autoStartCheckBox.Checked = _settings.AutoStart;
            _runOnBootCheckBox.Checked = _settings.RunOnBoot;
            _enableMdnsCheckBox.Checked = _settings.EnableMdnsDiscovery;
            _restartMinutesInput.Value = Math.Max(0, Math.Min(1440, _settings.ServiceRestartMinutes));
            _enableTcpServiceCheckBox.Checked = _settings.EnableTcp9100Service;
            
            // 初始化IP/MAC限制配置
            if (_settings.IpMacRestriction == null)
            {
                _settings.IpMacRestriction = Configuration.IpMacRestriction.CreateDefault();
            }
            var restriction = _settings.IpMacRestriction;
            
            // 确保列表不为null
            if (restriction.IpRules == null)
            {
                restriction.IpRules = new List<string>();
            }
            if (restriction.MacRules == null)
            {
                restriction.MacRules = new List<string>();
            }
            
            // 先加载列表数据，再设置控件值（避免触发事件时列表为空）
            _ipRulesList.Clear();
            foreach (var rule in restriction.IpRules)
            {
                if (!string.IsNullOrWhiteSpace(rule))
                {
                    _ipRulesList.Add(rule);
                }
            }
            
            _macRulesList.Clear();
            foreach (var rule in restriction.MacRules)
            {
                if (!string.IsNullOrWhiteSpace(rule))
                {
                    _macRulesList.Add(rule);
                }
            }
            
            // 最后设置控件值，此时列表已加载完成
            _enableRestrictionCheckBox.Checked = restriction.Enabled;
            _whitelistRadioButton.Checked = restriction.WhitelistMode;
            _blacklistRadioButton.Checked = !restriction.WhitelistMode;
            
            UpdateRestrictionControlsState();
            
            _initializingOptions = false;
            UpdateAutoRunRegistration(_settings.RunOnBoot);
            UpdateTcpServiceStatus();
        }

        private void TryAutoStartServiceOnLaunch()
        {
            if (!EnsureHostStarted())
            {
                return;
            }

            if (_settings.AutoStart)
            {
                if (HasValidPrinterMappings(out var error))
                {
                    var result = _host.StartIppService();
                    AppendLog(result.Message);
                    var prefix = _host.DisplayBasePrefix ?? _settings.BasePrefix;
                    UpdateStatus(true, prefix);
                    StartTcpServiceIfEnabled();
                }
                else
                {
                    AppendLog($"自动启动已跳过：{error}");
                }
            }
        }

        private void LoadNetworkInterfaceOptions()
        {
            var selectedValue = GetSelectedInterfaceValue();
            _isUpdatingNetworkInputs = true;
            try
            {
                _interfaceOptions.Clear();
                _interfaceOptions.Add(new InterfaceOption("所有网卡 (0.0.0.0)", "+"));

                foreach (var ip in GetLocalIpAddresses().Distinct().OrderBy(ip => ip))
                {
                    if (_interfaceOptions.All(opt => !string.Equals(opt.Value, ip, StringComparison.OrdinalIgnoreCase)))
                    {
                        _interfaceOptions.Add(new InterfaceOption(ip, ip));
                    }
                }

                _interfaceCombo.DataSource = null;
                _interfaceCombo.DataSource = _interfaceOptions;
                _interfaceCombo.DisplayMember = nameof(InterfaceOption.Display);

                if (!string.IsNullOrWhiteSpace(selectedValue))
                {
                    SelectInterface(selectedValue);
                }
                else
                {
                    SelectInterface("+");
                }
            }
            finally
            {
                _isUpdatingNetworkInputs = false;
            }

            UpdateEffectiveUrlPreview();
        }

        private void RefreshPrinterColumnDataSource()
        {
            if (_printerComboColumn != null)
            {
                _printerComboColumn.DataSource = null;

                // 已映射但已卸载的打印机也要保留在选项里，否则组合框取值非法会抛异常
                _mappingPrinterChoices.Clear();
                foreach (var printer in _installedPrinters)
                {
                    _mappingPrinterChoices.Add(printer);
                }

                if (_printerMappings != null)
                {
                    foreach (var mapping in _printerMappings)
                    {
                        var name = mapping == null ? null : mapping.PrinterName;
                        if (!string.IsNullOrWhiteSpace(name) && !_mappingPrinterChoices.Contains(name))
                        {
                            _mappingPrinterChoices.Add(name);
                        }
                    }
                }

                _printerComboColumn.DataSource = _mappingPrinterChoices;
            }

            if (_tcpPrinterComboColumn != null)
            {
                _tcpPrinterComboColumn.DataSource = null;

                // TCP 任务允许"尚未选择打印机"的空行，所以选项表要包含空项，
                // 否则 DataGridViewComboBoxCell 会因值不在列表里抛异常（弹"值无效"对话框）。
                _tcpPrinterChoices.Clear();
                _tcpPrinterChoices.Add(string.Empty);
                foreach (var printer in _installedPrinters)
                {
                    _tcpPrinterChoices.Add(printer);
                }

                _tcpPrinterComboColumn.DataSource = _tcpPrinterChoices;
            }
        }

        private void LoadInstalledPrinters()
        {
            var printers = GetFilteredPrinterNames();
            _installedPrinters.Clear();
            foreach (var printer in printers)
            {
                _installedPrinters.Add(printer);
            }
            RefreshPrinterColumnDataSource();

            if (_installedPrinters.Count > 0)
            {
                _installedPrintersListBox.SelectedIndex = 0;
                SuggestQueueNameFromSelection(force: true);
            }
            else
            {
                SetQueueNameText(string.Empty, resetDirty: true);
            }
        }

        private bool AddMapping(bool autoGenerateQueue, bool showNotification)
        {
            var queueName = _queueNameTextBox.Text.Trim();
            var printerName = _installedPrintersListBox.SelectedItem as string;

            if (string.IsNullOrWhiteSpace(printerName))
            {
                MessageBox.Show("请选择一个本地打印机。");
                return false;
            }

            if (autoGenerateQueue || string.IsNullOrWhiteSpace(queueName))
            {
                queueName = GenerateQueueName(printerName);
                SetQueueNameText(queueName, resetDirty: true, selectAll: false);
            }

            if (_printerMappings.Any(m => string.Equals(m.QueueName, queueName, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show("该队列名称已存在。");
                return false;
            }

            _printerMappings.Add(new PrinterMapping { QueueName = queueName, PrinterName = printerName });
            if (showNotification)
            {
                MessageBox.Show($"已将打印机 \"{printerName}\" 共享为队列 \"{queueName}\"。", "共享成功",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            SetQueueNameText(string.Empty, resetDirty: true);
            return true;
        }

        private void RemoveMapping()
        {
            if (_mappingGrid.CurrentRow?.DataBoundItem is PrinterMapping mapping)
            {
                _printerMappings.Remove(mapping);
            }
        }

        /// <summary>
        /// 校验某台打印机能否用于 TCP 9100 直通。
        /// 主机型（GDI）打印机只认自家驱动产生的私有数据流，客户端无法正确生成，
        /// 因此无论从 GUI 还是 Web 添加都必须拒绝。
        /// </summary>
        private static (bool Allowed, string Message) ValidateTcpTaskPrinter(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return (false, "未选择打印机");
            }

            try
            {
                var kind = Diagnostics.PrinterKindDetector.DetectCached(printerName);
                if (kind.IsHostBased)
                {
                    return (false,
                        $"打印机 [{printerName}] 是主机型(GDI)打印机，不支持 TCP 9100 直通（原因：{kind.Reason}）。请改用 IPP 方式共享。");
                }
            }
            catch
            {
                // 检测失败时放行，避免误伤
            }

            return (true, null);
        }
        /// <summary>
        /// 清理无效的 TCP 9100 共享任务。
        /// 旧版本 Web 端没有校验，可能把主机型(GDI)打印机加进来，这类任务永远打不出来，启动时移除。
        /// </summary>
        private void PurgeInvalidTcpTasks()
        {
            try
            {
                if (_tcpTasks == null || _tcpTasks.Count == 0)
                {
                    return;
                }

                var removed = 0;
                for (var index = _tcpTasks.Count - 1; index >= 0; index--)
                {
                    var task = _tcpTasks[index];
                    if (task == null || string.IsNullOrWhiteSpace(task.PrinterName))
                    {
                        continue;
                    }

                    var validation = ValidateTcpTaskPrinter(task.PrinterName);
                    if (!validation.Allowed)
                    {
                        _tcpTasks.RemoveAt(index);
                        removed++;
                        AppendLog("[TCP 9100] 已移除无效共享：" + validation.Message);
                    }
                }

                if (removed > 0)
                {
                    PersistSettingsSilently();
                    UpdateTcpFirewallRules();
                }
            }
            catch (Exception ex)
            {
                AppendLog("[TCP 9100] 清理无效共享失败：" + ex.Message);
            }
        }
        private void AddTcpTask()
        {
            var port = 9100;
            var existingPorts = new HashSet<int>(_tcpTasks.Select(t => t.Port));
            while (existingPorts.Contains(port))
            {
                port++;
            }

            _tcpTasks.Add(new TcpPrinterTask
            {
                PrinterName = string.Empty,
                Port = port,
                PrintMode = "自动"
            });
            
            // 更新TCP防火墙规则
            UpdateTcpFirewallRules();
        }

        private void RemoveTcpTask()
        {
            if (_tcpTaskGrid.CurrentRow?.DataBoundItem is TcpPrinterTask task)
            {
                _tcpTasks.Remove(task);
                // 更新TCP防火墙规则
                UpdateTcpFirewallRules();
            }
        }

        private void HandleTcpServiceToggleChanged()
        {
            if (_initializingOptions || _settings == null)
            {
                return;
            }

            _settings.EnableTcp9100Service = _enableTcpServiceCheckBox.Checked;
            PersistSettingsSilently();

            if (!_enableTcpServiceCheckBox.Checked)
            {
                StopTcpServiceIfRunning();
            }
        }

        private void StartTcpServiceFromUi()
        {
            StartTcpService(interactive: true);
        }

        private void StopTcpServiceFromUi()
        {
            StopTcpService(interactive: true);
        }

        private void StartTcpService(bool interactive)
        {
            _tcpTaskGrid.EndEdit();

            if (_tcpServer == null)
            {
                _tcpServer = new Tcp9100PrintServer(AppendLog);
            }

            if (_tcpServer.IsRunning)
            {
                if (interactive)
                {
                    AppendLog("TCP 9100 服务已经在运行。");
                }
                UpdateTcpServiceStatus();
                return;
            }

            if (!HasValidTcpTasks(out var error))
            {
                AppendLog($"TCP 9100 服务无法启动：{error}");
                if (interactive)
                {
                    MessageBox.Show(error, "TCP 9100 服务", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            try
            {
                // 启动服务前，确保防火墙规则已更新
                UpdateTcpFirewallRules();
                
                _tcpServer.Start(_tcpTasks);
                PersistSettingsSilently();
                UpdateTcpServiceStatus();
            }
            catch (Exception ex)
            {
                AppendLog($"启动 TCP 9100 服务失败：{ex.Message}");
                if (interactive)
                {
                    MessageBox.Show($"启动 TCP 服务失败：{ex.Message}", "TCP 9100 服务", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void StopTcpService(bool interactive)
        {
            if (_tcpServer == null || !_tcpServer.IsRunning)
            {
                if (interactive)
                {
                    AppendLog("TCP 9100 服务未运行。");
                }
                UpdateTcpServiceStatus();
                return;
            }

            try
            {
                _tcpServer.StopAsync().GetAwaiter().GetResult();
                UpdateTcpServiceStatus();
            }
            catch (Exception ex)
            {
                AppendLog($"停止 TCP 9100 服务失败：{ex.Message}");
                if (interactive)
                {
                    MessageBox.Show($"停止 TCP 服务失败：{ex.Message}", "TCP 9100 服务", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void StartTcpServiceIfEnabled()
        {
            if (_enableTcpServiceCheckBox.Checked)
            {
                StartTcpService(interactive: false);
            }
        }

        private void StopTcpServiceIfRunning()
        {
            if (_tcpServer?.IsRunning == true)
            {
                StopTcpService(interactive: false);
            }
        }

        private bool HasValidTcpTasks(out string error)
        {
            if (_tcpTasks == null || _tcpTasks.Count == 0)
            {
                error = "请在 TCP 端口服务中至少添加一个打印任务。";
                return false;
            }

            foreach (var task in _tcpTasks)
            {
                if (task == null)
                {
                    error = "TCP 打印任务列表包含无效记录，请删除后重新添加。";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(task.PrinterName))
                {
                    error = "TCP 打印任务中存在未指定打印机的记录。";
                    return false;
                }
                if (task.Port < 1 || task.Port > 65535)
                {
                    error = $"端口 {task.Port} 超出范围（1-65535）。";
                    return false;
                }

                // 主机型(GDI)打印机不支持 RAW 9100（旧配置也要拦住）
                if (_hostPrinterDetector.ShouldWarn(task.PrinterName, out var hostWarning))
                {
                    error = hostWarning + "\r\n\r\n请改用 IPP 方式（631 端口），或从 TCP 任务中删除该打印机。";
                    return false;
                }
            }

            if (_tcpTasks.GroupBy(t => t.Port).Any(g => g.Count() > 1))
            {
                error = "TCP 打印任务中存在重复端口，请确保每个端口唯一。";
                return false;
            }

            error = null;
            return true;
        }

        private void UpdateTcpServiceStatus()
        {
            var running = _tcpServer?.IsRunning ?? false;
            // 企业级运维风格文案：在线 / 离线
            _tcpStatusLabel.Text = running ? "TCP 9100 服务：在线" : "TCP 9100 服务：离线";
            _tcpStatusLabel.ForeColor = running ? Color.ForestGreen : Color.DarkGray;
            _tcpStartButton.Enabled = !running;
            _tcpStopButton.Enabled = running;
            _tcpTaskGrid.Enabled = !running;
            _tcpAddButton.Enabled = !running;
            _tcpRemoveButton.Enabled = !running;
            UpdateSharedStatusLabelText();
        }

        private void UpdateSharedStatusLabelText()
        {
            // 目前仅作为前缀标签，颜色在单独的状态标签上体现
            _sharedStatusLabel.Text = "服务状态：";
        }

        private void HandleTcpTaskCellBeginEdit(DataGridViewCellCancelEventArgs e)
        {
            if (_tcpPrinterComboColumn == null || e.RowIndex < 0 || e.ColumnIndex != _tcpPrinterComboColumn.Index)
            {
                return;
            }

            var task = _tcpTaskGrid.Rows[e.RowIndex].DataBoundItem as TcpPrinterTask;
            _lastTcpPrinterSelection = task?.PrinterName ?? string.Empty;
        }

        private void HandleTcpTaskCellValueChanged(DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0)
            {
                return;
            }

            if (!(_tcpTaskGrid.Rows[e.RowIndex].DataBoundItem is TcpPrinterTask task))
            {
                return;
            }

            // 打印机名称列
            if (_tcpPrinterComboColumn != null && e.ColumnIndex == _tcpPrinterComboColumn.Index)
            {
                var newPrinter = task.PrinterName;
                if (string.IsNullOrWhiteSpace(newPrinter))
                {
                    return;
                }

                if (!ConfirmHostBasedPrinter(newPrinter))
                {
                    if (string.IsNullOrEmpty(_lastTcpPrinterSelection))
                    {
                        // 新建的行、之前没有有效选择：整行删掉，避免留下无法渲染的空行
                        _tcpTasks.Remove(task);
                    }
                    else
                    {
                        task.PrinterName = _lastTcpPrinterSelection;
                    }

                    _tcpTaskGrid.Refresh();
                }
                else
                {
                    _lastTcpPrinterSelection = newPrinter;
                    PersistSettingsSilently();
                    UpdateTcpFirewallRules();
                }

                return;
            }

            // 端口列
            if (e.ColumnIndex == 2)
            {
                PersistSettingsSilently();
                UpdateTcpFirewallRules();
                return;
            }

            // 打印模式列
            if (e.ColumnIndex == 3)
            {
                PersistSettingsSilently();
            }
        }

        private bool ConfirmHostBasedPrinter(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return true;
            }

            if (_hostPrinterDetector.ShouldWarn(printerName, out var warningMessage))
            {
                MessageBox.Show(
                    warningMessage + "\r\n\r\n" +
                    "RAW 9100 方式不支持主机型(GDI)打印机：客户端端口监视器在作业收尾时会异常关闭连接，" +
                    "导致客户端任务无法结束、反复重试甚至重复出纸。\r\n\r\n" +
                    "请改用 IPP 方式（631 端口）共享该打印机。",
                    "不能使用 TCP 9100 方式",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);

                AppendLog($"已阻止将主机型(GDI)打印机 [{printerName}] 加入 TCP 9100 共享");
                return false;
            }

            return true;
        }
        private void SaveSettings(bool showMessage = true)
        {
            // 管理防火墙规则：如果端口改变，删除旧规则，添加新规则
            var currentPort = (int)_portInput.Value;
            var oldPort = _settings.LastUsedPort;
            
            PersistSettingsSilently(force: true);
            
            // 切换防火墙规则（如果端口改变）
            EnsureFirewallRuleForPort(currentPort, oldPort);
            
            if (showMessage)
            {
                MessageBox.Show("配置已保存。");
                AppendLog("配置已保存。");
            }
        }

        private void SuggestQueueNameFromSelection(bool force = false)
        {
            var printerName = _installedPrintersListBox.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return;
            }

            if (!force && _queueNameDirty && !string.IsNullOrWhiteSpace(_queueNameTextBox.Text))
            {
                return;
            }

            var suggestion = GenerateQueueName(printerName);
            SetQueueNameText(suggestion, resetDirty: true, selectAll: true);
        }

        private void SetQueueNameText(string value, bool resetDirty = false, bool selectAll = false)
        {
            _suppressQueueSuggestion = true;
            _queueNameTextBox.Text = value;
            if (selectAll && !string.IsNullOrEmpty(value))
            {
                _queueNameTextBox.SelectionStart = 0;
                _queueNameTextBox.SelectionLength = value.Length;
            }
            _suppressQueueSuggestion = false;
            _queueNameDirty = !resetDirty && !string.IsNullOrWhiteSpace(value);
        }

        private string GenerateQueueName(string printerName)
        {
            if (string.IsNullOrWhiteSpace(printerName))
            {
                return "printer";
            }

            var builder = new StringBuilder();
            foreach (var ch in printerName.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch))
                {
                    builder.Append(ch);
                }
                else if (builder.Length > 0 && builder[builder.Length - 1] != '-')
                {
                    builder.Append('-');
                }
            }

            var baseName = builder.ToString().Trim('-');
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = "printer";
            }

            var candidate = baseName;
            var suffix = 1;
            while (_printerMappings.Any(m => string.Equals(m.QueueName, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                candidate = $"{baseName}-{suffix++}";
            }

            return candidate;
        }

        private void UpdateServiceStatusLabel(bool hostRunning, bool ippRunning, string prefix = null)
        {
            if (!hostRunning)
            {
                // Web 宿主未就绪时，认为 IPP 服务整体“未就绪”
                _statusLabel.Text = "IPP 服务：未就绪";
                _statusLabel.ForeColor = Color.Gray;
                UpdateSharedStatusLabelText();
                return;
            }

            var displayPrefix = prefix ?? _host?.DisplayBasePrefix ?? _settings.BasePrefix;
            if (ippRunning)
            {
                // 宿主就绪且 IPP 服务开启：在线
                _statusLabel.Text = $"IPP 服务：在线 ({displayPrefix})";
                _statusLabel.ForeColor = Color.ForestGreen;
            }
            else
            {
                // 宿主已就绪但 IPP 未启用/已停止：离线
                _statusLabel.Text = $"IPP 服务：离线 ({displayPrefix})";
                _statusLabel.ForeColor = Color.DarkGray;
            }

            UpdateSharedStatusLabelText();
        }

        private void StartIppServiceFromUi()
        {
            if (!EnsureHostStarted())
            {
                return;
            }

            if (!HasValidPrinterMappings(out var validationError))
            {
                MessageBox.Show(validationError);
                return;
            }

            var result = _host.StartIppService();
            AppendLog(result.Message);
            var prefix = _host?.DisplayBasePrefix ?? _settings.BasePrefix;
            UpdateStatus(true, prefix);
            StartTcpServiceIfEnabled();
        }

        private void StopIppServiceFromUi()
        {
            if (_host == null)
            {
                AppendLog("IPP 服务尚未启动。");
                return;
            }

            var result = _host.StopIppService();
            AppendLog(result.Message);
            var prefix = _host?.DisplayBasePrefix ?? _settings.BasePrefix;
            UpdateStatus(true, prefix);
            StopTcpServiceIfRunning();
        }

        private bool EnsureHostStarted()
        {
            if (_host != null)
            {
                return true;
            }

            try
            {
                SaveSettings(showMessage: false);
                var config = ServerConfig.FromUserInput(_settings.BasePrefix, _settings.PrinterMappings, _settings.ServiceRestartMinutes);
                _host = new IppServerHost(config, AppendLog, _settings.EnableMdnsDiscovery);
                _host.IppServiceStateChanged += OnIppServiceStateChanged;
                
                // 设置 TCP 服务回调
                _host.SetTcpServiceCallbacks(
                    () => _tcpServer?.IsRunning ?? false,
                    () => {
                        try
                        {
                            StartTcpService(interactive: false);
                            return (true, "TCP 服务已启动");
                        }
                        catch (Exception ex)
                        {
                            return (false, ex.Message);
                        }
                    },
                    () => {
                        try
                        {
                            StopTcpService(interactive: false);
                            return (true, "TCP 服务已停止");
                        }
                        catch (Exception ex)
                        {
                            return (false, ex.Message);
                        }
                    },
                    () => _tcpTasks?.ToList() ?? new List<TcpPrinterTask>(),
                    (task) => {
                        try
                        {
                            if (_tcpTasks == null) return (false, "TCP 任务列表未初始化");

                            // 主机型(GDI)打印机禁止通过 TCP 9100 共享（与 GUI 行为一致）
                            var addValidation = ValidateTcpTaskPrinter(task?.PrinterName);
                            if (!addValidation.Allowed)
                            {
                                return (false, addValidation.Message);
                            }

                            _tcpTasks.Add(task);
                            PersistSettingsSilently();
                            // 更新TCP防火墙规则
                            UpdateTcpFirewallRules();
                            return (true, "TCP 任务已添加");
                        }
                        catch (Exception ex)
                        {
                            return (false, ex.Message);
                        }
                    },
                    (index) => {
                        try
                        {
                            if (_tcpTasks == null || index < 0 || index >= _tcpTasks.Count)
                                return (false, "无效的任务索引");
                            _tcpTasks.RemoveAt(index);
                            PersistSettingsSilently();
                            // 更新TCP防火墙规则
                            UpdateTcpFirewallRules();
                            return (true, "TCP 任务已删除");
                        }
                        catch (Exception ex)
                        {
                            return (false, ex.Message);
                        }
                    },
                    (index, task) => {
                        try
                        {
                            if (_tcpTasks == null || index < 0 || index >= _tcpTasks.Count)
                                return (false, "无效的任务索引");

                            // 主机型(GDI)打印机禁止通过 TCP 9100 共享（与 GUI 行为一致）
                            var updateValidation = ValidateTcpTaskPrinter(task?.PrinterName);
                            if (!updateValidation.Allowed)
                            {
                                return (false, updateValidation.Message);
                            }

                            _tcpTasks[index] = task;
                            PersistSettingsSilently();
                            // 更新TCP防火墙规则
                            UpdateTcpFirewallRules();
                            return (true, "TCP 任务已更新");
                        }
                        catch (Exception ex)
                        {
                            return (false, ex.Message);
                        }
                    });
                
                // 重新设置IPP服务回调，包装启动逻辑以支持TCP服务自动启动
                _host.AdminWebUI?.ConfigureServiceControlCallbacks(
                    () => _host?.IsIppServiceEnabled ?? false,
                    () => {
                        var result = _host.StartIppService();
                        if (result.Success)
                        {
                            // 检查设置并启动TCP服务
                            StartTcpServiceIfEnabled();
                        }
                        return result;
                    },
                    () => {
                        var result = _host.StopIppService();
                        if (result.Success)
                        {
                            // 停止TCP服务
                            StopTcpServiceIfRunning();
                        }
                        return result;
                    },
                    () => {
                        var stopResult = _host.StopIppService();
                        if (stopResult.Success)
                        {
                            StopTcpServiceIfRunning();
                            var startResult = _host.StartIppService();
                            if (startResult.Success)
                            {
                                StartTcpServiceIfEnabled();
                            }
                            return startResult;
                        }
                        return stopResult;
                    });
                
                // 设置 TCP 服务的作业记录回调
                if (_tcpServer != null && _host != null)
                {
                    _tcpServer.SetJobCallbacks(
                        (port, printerName, clientIp, printMode, dataSize) => _host.RecordTcpJob(port, printerName, clientIp, printMode, dataSize),
                        (jobId, state, errorMessage) => _host.UpdateTcpJobState(jobId, state, errorMessage));
                }
                
                _host.Start();
                var displayPrefix = _host.DisplayBasePrefix ?? config.BasePrefix;
                UpdateStatus(true, displayPrefix);
                AppendLog("Web 管理服务已启动。");
                return true;
            }
            catch (Exception ex)
            {
                AppendLog($"启动 Web 服务失败：{ex.Message}");
                ShowStartupFailure(ex);
                return false;
            }
        }

        /// <summary>
        /// 启动失败时给出可操作的中文提示（最常见的是端口被占用），而不是只往日志里写一行。
        /// </summary>
        private void ShowStartupFailure(Exception ex)
        {
            var port = 631;
            try
            {
                var match = System.Text.RegularExpressions.Regex.Match(_settings?.BasePrefix ?? string.Empty, @":(\d+)/");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedPort))
                {
                    port = parsedPort;
                }
            }
            catch
            {
                // 解析失败就用默认端口
            }

            var listenerException = ex as System.Net.HttpListenerException;
            var errorCode = listenerException?.ErrorCode ?? 0;

            string message;
            if (errorCode == 183 || errorCode == 32)
            {
                message =
                    $"无法启动打印服务：端口 {port} 已被其他程序占用。\r\n\r\n"
                    + "可能原因：\r\n"
                    + "  1) 本程序已经运行了另一个实例（请检查任务栏和右下角托盘）\r\n"
                    + "  2) 其他软件占用了该端口（例如另一个 IPP 打印服务、IIS、某些下载工具）\r\n\r\n"
                    + "解决方法：\r\n"
                    + $"  · 在命令行执行 netstat -ano | findstr :{port} 查看占用的进程 PID\r\n"
                    + "  · 关闭占用端口的程序后重试\r\n"
                    + $"  · 或者在下方把「端口」改成其他值（如 {port + 9000}）后重新启动";
            }
            else if (errorCode == 5)
            {
                message =
                    $"无法启动打印服务：没有权限在端口 {port} 上监听。\r\n\r\n"
                    + "解决方法：\r\n"
                    + "  · 右键本程序 → 以管理员身份运行\r\n"
                    + "  · 若已以管理员运行仍失败，可能是系统 URL 保留项被占用，请联系管理员处理";
            }
            else
            {
                message =
                    $"无法启动打印服务：{ex.Message}\r\n\r\n"
                    + "请检查上方「监听地址」与「端口」设置是否正确，或查看「运行日志」了解详细原因。";
            }

            MessageBox.Show(message, "IPP Server - 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void StopServer()
        {
            if (_host != null)
            {
                _host.IppServiceStateChanged -= OnIppServiceStateChanged;
                _host.Dispose();
                _host = null;
            }
            StopTcpServiceIfRunning();
            UpdateStatus(false);
            AppendLog("服务已停止。");
        }

        private void UpdateStatus(bool hostRunning, string prefix = null)
        {
            var ippRunning = hostRunning && (_host?.IsIppServiceEnabled ?? false);
            var editingLocked = ippRunning;

            _startButton.Enabled = !ippRunning;
            _stopButton.Enabled = ippRunning;
            _interfaceCombo.Enabled = !editingLocked;
            _refreshInterfacesButton.Enabled = !editingLocked;
            _portInput.Enabled = !editingLocked;
            _pathTextBox.Enabled = !editingLocked;
            _installedPrintersListBox.Enabled = !editingLocked;
            _queueNameTextBox.Enabled = !editingLocked;
            _addMappingButton.Enabled = !editingLocked;
            _removeMappingButton.Enabled = !editingLocked;
            _mappingGrid.Enabled = !editingLocked;
            _refreshPrintersButton.Enabled = !editingLocked;

            UpdateServiceStatusLabel(hostRunning, ippRunning, prefix);
            UpdateTrayMenuState();
        }

        /// <summary>
        /// 重启打印后台处理程序（Spooler）。需要输入 WEB 管理员密码二次确认，
        /// 因为该操作会中断本机所有正在打印的任务。
        /// </summary>
        private void RestartPrintSpooler()
        {
            var password = PromptForPassword(
                "重启打印后台处理程序",
                "重启打印后台会中断本机所有正在进行的打印任务（包括其他程序的打印）。\r\n\r\n请输入 WEB 管理员密码以确认：");

            if (password == null)
            {
                return;   // 用户取消
            }

            string error;
            if (!Printing.SpoolerController.VerifyAdminPassword(password, out error))
            {
                MessageBox.Show(error, "重启打印后台", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var confirm = MessageBox.Show(
                "确定要重启打印后台处理程序（Print Spooler）吗？\r\n\r\n" +
                "· 所有正在打印的任务会被中断\r\n" +
                "· 卡住的打印任务会被清除\r\n" +
                "· 过程中约 3~10 秒无法打印\r\n\r\n" +
                "该操作通常用于解决打印机脱机、任务卡死、驱动异常等问题。",
                "确认重启打印后台",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.OK)
            {
                return;
            }

            Cursor = Cursors.WaitCursor;
            _restartSpoolerButton.Enabled = false;
            try
            {
                AppendLog("正在重启打印后台处理程序（用户手动触发）...");
                var result = Printing.SpoolerController.Restart();
                AppendLog(result.Success ? ("打印后台处理程序已重启：" + result.Message) : ("重启打印后台失败：" + result.Message));

                MessageBox.Show(
                    result.Message,
                    "重启打印后台",
                    MessageBoxButtons.OK,
                    result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            }
            finally
            {
                _restartSpoolerButton.Enabled = true;
                Cursor = Cursors.Default;
            }
        }

        /// <summary>弹出密码输入框；取消时返回 null</summary>
        private string PromptForPassword(string title, string prompt)
        {
            using (var form = new Form())
            {
                form.Text = title;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.StartPosition = FormStartPosition.CenterParent;
                form.MaximizeBox = false;
                form.MinimizeBox = false;
                form.ClientSize = new Size(430, 190);
                form.ShowInTaskbar = false;

                var promptLabel = new Label
                {
                    Text = prompt,
                    Left = 16,
                    Top = 14,
                    Width = 398,
                    Height = 62
                };

                var passwordBox = new TextBox
                {
                    Left = 16,
                    Top = 86,
                    Width = 398,
                    UseSystemPasswordChar = true
                };

                var okButton = new Button
                {
                    Text = "确定",
                    DialogResult = DialogResult.OK,
                    Left = 246,
                    Top = 128,
                    Width = 80
                };

                var cancelButton = new Button
                {
                    Text = "取消",
                    DialogResult = DialogResult.Cancel,
                    Left = 334,
                    Top = 128,
                    Width = 80
                };

                form.Controls.Add(promptLabel);
                form.Controls.Add(passwordBox);
                form.Controls.Add(okButton);
                form.Controls.Add(cancelButton);

                form.AcceptButton = okButton;
                form.CancelButton = cancelButton;
                form.ActiveControl = passwordBox;

                return form.ShowDialog(this) == DialogResult.OK ? passwordBox.Text : null;
            }
        }
        private void SetAdminPassword()
        {
            var settings = Configuration.AppSettingsStore.Load();
            var hasPassword = !string.IsNullOrEmpty(settings.AdminPasswordHash);
            
            using (var dialog = new Form
            {
                Text = hasPassword ? "修改WEB管理员密码" : "设置WEB管理员密码",
                Width = 450,
                Height = hasPassword ? 200 : 220,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterParent
            })
            {
                var layout = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    Padding = new System.Windows.Forms.Padding(20, 15, 20, 8),
                    ColumnCount = 1,
                    RowCount = hasPassword ? 5 : 6
                };
                
                // 设置行样式 - 紧凑布局
                if (!hasPassword)
                {
                    layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // 提示信息
                }
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20)); // 密码标签
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25)); // 密码输入框
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20)); // 确认密码标签
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25)); // 确认密码输入框
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); // 按钮行固定高度（紧凑）
                
                int currentRow = 0;
                
                if (!hasPassword)
                {
                    var infoLabel = new Label
                    {
                        Text = "首次设置管理员密码后，Web管理界面将需要密码登录。\r\n请妥善保管密码。",
                        AutoSize = true,
                        ForeColor = System.Drawing.Color.DarkBlue,
                        Margin = new System.Windows.Forms.Padding(0, 0, 0, 6)
                    };
                    layout.Controls.Add(infoLabel, 0, currentRow++);
                }
                
                var passwordLabel = new Label
                {
                    Text = hasPassword ? "新密码：" : "管理员密码：",
                    AutoSize = false,
                    Dock = DockStyle.Fill,
                    TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                    Margin = new System.Windows.Forms.Padding(0)
                };
                layout.Controls.Add(passwordLabel, 0, currentRow++);
                
                var passwordTextBox = new TextBox
                {
                    UseSystemPasswordChar = true,
                    Dock = DockStyle.Fill,
                    Margin = new System.Windows.Forms.Padding(0, 0, 0, 6)
                };
                layout.Controls.Add(passwordTextBox, 0, currentRow++);
                
                var confirmLabel = new Label
                {
                    Text = "确认密码：",
                    AutoSize = false,
                    Dock = DockStyle.Fill,
                    TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                    Margin = new System.Windows.Forms.Padding(0)
                };
                layout.Controls.Add(confirmLabel, 0, currentRow++);
                
                var confirmTextBox = new TextBox
                {
                    UseSystemPasswordChar = true,
                    Dock = DockStyle.Fill,
                    Margin = new System.Windows.Forms.Padding(0, 0, 0, 8)
                };
                layout.Controls.Add(confirmTextBox, 0, currentRow++);
                
                var buttonPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false,
                    Padding = new System.Windows.Forms.Padding(0, 3, 0, 0)
                };
                
                var okButton = new Button
                {
                    Text = "确定",
                    DialogResult = DialogResult.OK,
                    Width = 75,
                    Height = 23,
                    UseVisualStyleBackColor = true,
                    Margin = new System.Windows.Forms.Padding(0)
                };
                
                var cancelButton = new Button
                {
                    Text = "取消",
                    DialogResult = DialogResult.Cancel,
                    Width = 75,
                    Height = 23,
                    UseVisualStyleBackColor = true,
                    Margin = new System.Windows.Forms.Padding(8, 0, 0, 0)
                };
                
                buttonPanel.Controls.Add(okButton);
                buttonPanel.Controls.Add(cancelButton);
                layout.Controls.Add(buttonPanel, 0, currentRow);
                
                dialog.Controls.Add(layout);
                dialog.AcceptButton = okButton;
                dialog.CancelButton = cancelButton;
                
                if (dialog.ShowDialog() == DialogResult.OK)
                {
                    var password = passwordTextBox.Text;
                    var confirm = confirmTextBox.Text;
                    
                    if (string.IsNullOrEmpty(password))
                    {
                        MessageBox.Show("密码不能为空。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    
                    if (password.Length < 6)
                    {
                        MessageBox.Show("密码长度至少为6个字符。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    
                    if (password != confirm)
                    {
                        MessageBox.Show("两次输入的密码不一致。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    
                    // 设置密码
                    settings.AdminPasswordHash = WebUI.AuthManager.HashPassword(password);
                    settings.IsDefaultPassword = string.Equals(password, DefaultAdminPassword, StringComparison.Ordinal);
                    Configuration.AppSettingsStore.Save(settings);
                    
                    // 如果之前有初始化令牌，删除它（密码已设置）
                    Configuration.AdminPasswordInitializer.RemoveInitToken();
                    
                    MessageBox.Show(
                        hasPassword ? "管理员密码已修改。" : "管理员密码已设置。Web管理界面使用此密码登录。",
                        "成功",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    
                    AppendLog(hasPassword ? "WEB管理员密码已修改。" : "WEB管理员密码已设置。");
                }
            }
        }

        private void OnIppServiceStateChanged(bool isRunning)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool>(OnIppServiceStateChanged), isRunning);
                return;
            }

            var prefix = _host?.DisplayBasePrefix ?? _settings.BasePrefix;
            UpdateStatus(_host != null, prefix);
        }

        private bool _isLoggingToHost = false; // 防止循环调用的标志

        /// <summary>统一日志入口（可能来自任意线程）：先落文件一次，再切到 UI 线程显示。</summary>
        private void AppendLog(string message)
        {
            // 文件日志只在这里写一次（UI 线程的回灌不再写，避免三倍记录）
            Diagnostics.LogFile.Write(message);

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(AppendLogToUi), message); } catch { }
                return;
            }

            AppendLogToUi(message);
        }

        /// <summary>只在 UI 线程执行：追加到日志框，并同步给 WebUI（只存不回调）。</summary>
        private void AppendLogToUi(string message)
        {
            var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            _logTextBox.AppendText(line + Environment.NewLine);
            _logTextBox.SelectionStart = _logTextBox.TextLength;
            _logTextBox.ScrollToCaret();

            if (_host != null)
            {
                try { _host.AddLogOnly(message); } catch { }
            }
        }
        private static List<string> BuildAccessibleUrls(string basePrefix)
        {
            var urls = new List<string>();
            try
            {
                var ips = GetLocalIpAddresses();
                var port = ExtractPortFromPrefix(basePrefix);
                var path = ExtractPathFromPrefix(basePrefix);

                if (ips.Count == 0)
                {
                    urls.Add(basePrefix);
                }
                else
                {
                    foreach (var ip in ips)
                    {
                        urls.Add($"http://{ip}:{port}{path}");
                        urls.Add($"ipp://{ip}:{port}{path}");
                    }
                }
            }
            catch
            {
                urls.Add(basePrefix);
            }

            return urls;
        }

        private static int ExtractPortFromPrefix(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return 631;
            }

            try
            {
                // 优先使用正则表达式直接从字符串中提取端口号（更可靠，不受URI解析影响）
                // 支持格式：http://+:631/printers/ 或 http://192.168.1.1:631/printers/
                var match = System.Text.RegularExpressions.Regex.Match(prefix, @":(\d+)/");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedPort) && parsedPort > 0)
                {
                    return parsedPort;
                }
                
                // 如果正则表达式失败，尝试使用 Uri 解析
                var uri = new Uri(prefix);
                if (uri.Port > 0)
                {
                    return uri.Port;
                }
                
                // 尝试从原始字符串中再次提取
                match = System.Text.RegularExpressions.Regex.Match(prefix, @":(\d+)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out parsedPort) && parsedPort > 0)
                {
                    return parsedPort;
                }
                
                return 631; // 默认值
            }
            catch
            {
                // 如果所有解析都失败，使用正则表达式从字符串中提取
                try
                {
                    var match = System.Text.RegularExpressions.Regex.Match(prefix, @":(\d+)");
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var parsedPort) && parsedPort > 0)
                    {
                        return parsedPort;
                    }
                }
                catch
                {
                    // 忽略
                }
                
                return 631;
            }
        }

        private static string ExtractPathFromPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix))
            {
                return "/printers/";
            }
            
            try
            {
                // 先尝试使用 Uri 解析（适用于标准 URI）
                var uri = new Uri(prefix);
                var path = uri.AbsolutePath;
                // 确保路径以 / 开头和结尾
                if (!path.EndsWith("/", StringComparison.Ordinal))
                {
                    path += "/";
                }
                return path;
            }
            catch
            {
                // 如果 Uri 解析失败（例如包含 + 或 *），使用正则表达式或字符串操作提取路径
                // 格式：http://host:port/path/ 或 http://+:port/path/
                var match = System.Text.RegularExpressions.Regex.Match(prefix, @"https?://[^/]+(/.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var path = match.Groups[1].Value;
                    // 确保路径以 / 开头和结尾
                    if (!path.StartsWith("/", StringComparison.Ordinal))
                    {
                        path = "/" + path;
                    }
                    if (!path.EndsWith("/", StringComparison.Ordinal))
                    {
                        path += "/";
                    }
                    return path;
                }
                
                // 如果都失败了，返回默认值
                return "/printers/";
            }
        }

        /// <summary>
        /// 规范化BasePrefix用于显示（将通配符替换为实际IP）
        /// </summary>
        private static string NormalizeBasePrefixForDisplay(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return prefix;
            }

            var containsWildcardPlus = prefix.Contains("://+");
            var containsWildcardStar = prefix.Contains("://*");
            var containsWildcardAny = prefix.Contains("://0.0.0.0");
            
            if (!containsWildcardPlus && !containsWildcardStar && !containsWildcardAny)
            {
                // 没有通配符，直接返回
                return prefix;
            }

            // 提取端口和路径
            var port = ExtractPortFromPrefix(prefix);
            var path = ExtractPathFromPrefix(prefix);
            
            // 获取本地IP地址
            var localIps = GetLocalIpAddresses();
            var preferred = localIps.FirstOrDefault(ip => !ip.StartsWith("169.254.", StringComparison.Ordinal));
            var host = preferred ?? localIps.FirstOrDefault() ?? "127.0.0.1";
            
            // 构建新的URI
            return $"http://{host}:{port}{path}";
        }

        private void SetPrinterMappingsList(BindingList<PrinterMapping> list)
        {
            if (_printerMappings != null)
            {
                _printerMappings.ListChanged -= PrinterMappings_ListChanged;
            }

            _printerMappings = list ?? new BindingList<PrinterMapping>();
            _printerMappings.ListChanged += PrinterMappings_ListChanged;
        }

        private void SetTcpTaskList(BindingList<TcpPrinterTask> list)
        {
            if (_tcpTasks != null)
            {
                _tcpTasks.ListChanged -= TcpTasks_ListChanged;
            }

            _tcpTasks = list ?? new BindingList<TcpPrinterTask>();
            _tcpTasks.ListChanged += TcpTasks_ListChanged;

            // 规范化打印模式：只允许 自动/RAW/XPS。
            // 旧配置里可能有空值或自定义值，直接绑到模式组合框会抛"值无效"异常。
            foreach (var task in _tcpTasks)
            {
                if (task == null)
                {
                    continue;
                }

                var mode = (task.PrintMode ?? string.Empty).Trim();
                if (string.Equals(mode, "RAW", StringComparison.OrdinalIgnoreCase))
                {
                    task.PrintMode = "RAW";
                }
                else if (string.Equals(mode, "XPS", StringComparison.OrdinalIgnoreCase))
                {
                    task.PrintMode = "XPS";
                }
                else
                {
                    // 空值 / "auto" / 任何未知值一律回落到自动
                    task.PrintMode = "\u81ea\u52a8";
                }
            }
        }

        private void ExecuteWithAutoSaveSuspended(Action action)
        {
            var previous = _suppressAutoSave;
            _suppressAutoSave = true;
            try
            {
                action();
            }
            finally
            {
                _suppressAutoSave = previous;
            }
        }

        private static List<string> GetLocalIpAddresses()
        {
            var ips = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    {
                        continue;
                    }

                    foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                    {
                        var address = unicast.Address;
                        if (address.AddressFamily != AddressFamily.InterNetwork)
                        {
                            continue;
                        }

                        if (IPAddress.IsLoopback(address))
                        {
                            continue;
                        }

                        var text = address.ToString();
                        if (text.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        ips.Add(text);
                    }
                }
            }
            catch
            {
                // ignored
            }

            if (ips.Count == 0)
            {
                try
                {
                    var hostEntry = Dns.GetHostEntry(Dns.GetHostName());
                    foreach (var ip in hostEntry.AddressList)
                    {
                        if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        {
                            ips.Add(ip.ToString());
                        }
                    }
                }
                catch
                {
                    // ignored
                }
            }

            if (ips.Count == 0)
            {
                ips.Add("127.0.0.1");
            }

            return ips.Distinct().ToList();
        }

        private List<string> GetFilteredPrinterNames()
        {
            try
            {
                return Printing.PrinterFilter.GetPhysicalPrinters();
            }
            catch (Exception ex)
            {
                AppendLog($"读取打印机信息失败，已显示全部打印机：{ex.Message}");
                // 回退到显示所有打印机
                var allPrinters = new List<string>();
                    foreach (string printer in PrinterSettings.InstalledPrinters)
                    {
                    allPrinters.Add(printer);
                }
                return allPrinters.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        }

        private static bool IsPortAvailable(string hostValue, int port)
        {
            try
            {
                var properties = IPGlobalProperties.GetIPGlobalProperties();
                var listeners = properties.GetActiveTcpListeners();
                foreach (var endpoint in listeners)
                {
                    if (endpoint.Port != port)
                    {
                        continue;
                    }

                    if (hostValue == "+" || IPAddress.Any.Equals(endpoint.Address) || endpoint.Address.Equals(IPAddress.IPv6Any))
                    {
                        return false;
                    }

                    if (string.Equals(endpoint.Address.ToString(), hostValue, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
            catch
            {
                return true;
            }

            return true;
        }

        private static string NormalizePath(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return "/printers/";
            }

            var path = input.Trim();
            if (!path.StartsWith("/"))
            {
                path = "/" + path;
            }
            if (!path.EndsWith("/"))
            {
                path += "/";
            }
            return path;
        }

        private sealed class InterfaceOption
        {
            public InterfaceOption(string display, string value)
            {
                Display = display;
                Value = value;
            }

            public string Display { get; }
            public string Value { get; }

            public override string ToString() => Display;
        }

        private sealed class HostBasedPrinterDetector
        {
            private static readonly string[] ModelKeywords =
            {
                "LASERJET 1000",
                "LASERJET 1005",
                "LASERJET 1006",
                "LASERJET 1007",
                "LASERJET 1008",
                "LASERJET 1010",
                "LASERJET 1012",
                "LASERJET 1015",
                "LASERJET 1018",
                "LASERJET 1020",
                "LASERJET 1022",
                "LASERJET P1005",
                "LASERJET P1006",
                "LASERJET P1007",
                "LASERJET P1008",
                "LASERJET P1505",
                "HP 1010",
                "HP 1012",
                "HP 1015",
                "HP 1018",
                "HP1018",
                "HP 1020",
                "HP1020"
            };

            private static readonly string[] DriverKeywords =
            {
                "HOST-BASED",
                "HOSTBASED",
                "GDI",
                "SIHP",
                "DOT4"
            };

            private readonly HashSet<string> _acknowledgedPrinters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly object _lock = new object();

            public bool ShouldWarn(string printerName, out string warningMessage)
            {
                warningMessage = string.Empty;
                if (string.IsNullOrWhiteSpace(printerName))
                {
                    return false;
                }

                lock (_lock)
                {
                    if (_acknowledgedPrinters.Contains(printerName))
                    {
                        return false;
                    }
                }

                var driverName = GetDriverName(printerName);
            // 与 PrinterKindDetector 保持一致：驱动/型号表明支持 PCL/PS，或为 v4 驱动时，不算主机型
            if (Diagnostics.PrinterKindDetector.HasStandardPdlMarker(printerName, driverName))
            {
                return false;
            }

            try
            {
                if (Printing.PrintDriverInfo.IsV4Driver(printerName))
                {
                    return false;
                }
            }
            catch
            {
                // 查询失败时继续按原有信号判断
            }


                // 强信号 1：打印处理器不是 winprint —— 厂商私有处理器（如 HP1020PrintProc）几乎等于主机型
                var printProcessor = GetPrinterField(printerName, "PrintProcessor");
                if (!string.IsNullOrEmpty(printProcessor)
                    && !string.Equals(printProcessor.Trim(), "winprint", StringComparison.OrdinalIgnoreCase))
                {
                    warningMessage = $"打印机 \"{printerName}\" 是主机型(GDI)打印机。\r\n判定依据：打印处理器为 {printProcessor}（非 winprint，厂商私有）。";
                    return true;
                }

                // 强信号 2：支持的数据类型里没有 RAW
                var datatype = GetPrinterField(printerName, "Datatype");
                if (!string.IsNullOrEmpty(datatype)
                    && datatype.IndexOf("RAW", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    warningMessage = $"打印机 \"{printerName}\" 是主机型(GDI)打印机。\r\n判定依据：支持的数据类型不含 RAW（{datatype}）。";
                    return true;
                }
                var evidence = FindKeywordEvidence(printerName, driverName);
                if (string.IsNullOrEmpty(evidence))
                {
                    evidence = InspectDriverFiles(printerName);
                }

                if (!string.IsNullOrEmpty(evidence))
                {
                    warningMessage = $"打印机 \"{printerName}\" 可能为 GDI/Host-Based 打印机。\r\n线索：{evidence}";
                    return true;
                }

                return false;
            }

            public void MarkAcknowledged(string printerName)
            {
                if (string.IsNullOrWhiteSpace(printerName))
                {
                    return;
                }

                lock (_lock)
                {
                    _acknowledgedPrinters.Add(printerName);
                }
            }

            /// <summary>读取 Win32_Printer 的指定字段（PrintProcessor / Datatype / PortName 等）</summary>
            private string GetPrinterField(string printerName, string field)
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT Name, " + field + " FROM Win32_Printer");
                    using var collection = searcher.Get();
                    foreach (ManagementObject printer in collection)
                    {
                        var name = printer["Name"]?.ToString();
                        if (string.Equals(name, printerName, StringComparison.OrdinalIgnoreCase))
                        {
                            return printer[field]?.ToString() ?? string.Empty;
                        }
                    }
                }
                catch
                {
                    // 读取失败按未知处理
                }

                return string.Empty;
            }

            private string GetDriverName(string printerName)
            {
                try
                {
                    using var searcher = new ManagementObjectSearcher("SELECT Name, DriverName FROM Win32_Printer");
                    using var collection = searcher.Get();
                    foreach (ManagementObject printer in collection)
                    {
                        var name = printer["Name"]?.ToString();
                        if (string.Equals(name, printerName, StringComparison.OrdinalIgnoreCase))
                        {
                            return printer["DriverName"]?.ToString() ?? string.Empty;
                        }
                    }
                }
                catch
                {
                    // ignored
                }

                return string.Empty;
            }

            private static string FindKeywordEvidence(string printerName, string driverName)
            {
                var normalizedPrinter = (printerName ?? string.Empty).ToUpperInvariant();
                var normalizedDriver = (driverName ?? string.Empty).ToUpperInvariant();

                var modelMatch = ModelKeywords.FirstOrDefault(keyword => normalizedPrinter.Contains(keyword));
                if (!string.IsNullOrEmpty(modelMatch))
                {
                    return $"打印机名称包含 \"{modelMatch}\"";
                }

                var driverMatch = DriverKeywords.FirstOrDefault(keyword => normalizedDriver.Contains(keyword));
                if (!string.IsNullOrEmpty(driverMatch))
                {
                    return $"驱动名称包含 \"{driverMatch}\"";
                }

                return string.Empty;
            }

            private string InspectDriverFiles(string printerName)
            {
                IntPtr hPrinter = IntPtr.Zero;
                IntPtr buffer = IntPtr.Zero;

                try
                {
                    if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
                    {
                        return string.Empty;
                    }

                    int needed = 0;
                    if (!GetPrinterDriver(hPrinter, null, 2, IntPtr.Zero, 0, ref needed))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error != ErrorInsufficientBuffer || needed <= 0)
                        {
                            return string.Empty;
                        }
                    }

                    buffer = Marshal.AllocHGlobal(needed);
                    if (!GetPrinterDriver(hPrinter, null, 2, buffer, needed, ref needed))
                    {
                        return string.Empty;
                    }

                    var info = Marshal.PtrToStructure<DRIVER_INFO_2>(buffer);
                    var candidates = new[]
                    {
                        PtrToString(info.pName),
                        PtrToString(info.pDriverPath),
                        PtrToString(info.pDataFile),
                        PtrToString(info.pConfigFile)
                    };

                    foreach (var entry in candidates)
                    {
                        if (string.IsNullOrEmpty(entry))
                        {
                            continue;
                        }

                        var upper = entry.ToUpperInvariant();
                        var keyword = DriverKeywords.FirstOrDefault(k => upper.Contains(k));
                        if (!string.IsNullOrEmpty(keyword))
                        {
                            return $"驱动文件包含 \"{keyword}\": {entry}";
                        }

                        if (upper.Contains("SIHP") || upper.EndsWith(".FLB", StringComparison.OrdinalIgnoreCase) || upper.EndsWith(".FLS", StringComparison.OrdinalIgnoreCase))
                        {
                            return $"驱动文件疑似固件：{entry}";
                        }
                    }
                }
                catch
                {
                    return string.Empty;
                }
                finally
                {
                    if (buffer != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                    if (hPrinter != IntPtr.Zero)
                    {
                        ClosePrinter(hPrinter);
                    }
                }

                return string.Empty;
            }

            private static string PtrToString(IntPtr ptr)
            {
                return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(ptr);
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct DRIVER_INFO_2
            {
                public int cVersion;
                public IntPtr pName;
                public IntPtr pEnvironment;
                public IntPtr pDriverPath;
                public IntPtr pDataFile;
                public IntPtr pConfigFile;
            }

            private const int ErrorInsufficientBuffer = 122;

            [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool GetPrinterDriver(IntPtr hPrinter, string pEnvironment, int level, IntPtr pDriverInfo, int cbBuf, ref int pcbNeeded);

            [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

            [DllImport("winspool.drv", SetLastError = true)]
            private static extern bool ClosePrinter(IntPtr hPrinter);
        }

        private void ClearLog()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ClearLog));
                return;
            }

            _logTextBox.Clear();
        }

        private void PrinterMappings_ListChanged(object sender, ListChangedEventArgs e)
        {
            if (_suppressAutoSave || _settings == null)
            {
                return;
            }
            PersistSettingsSilently();
        }

        private void TcpTasks_ListChanged(object sender, ListChangedEventArgs e)
        {
            if (_suppressAutoSave || _settings == null)
            {
                return;
            }
            PersistSettingsSilently();
            // TCP任务列表变化时，更新防火墙规则
            UpdateTcpFirewallRules();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // 如果IPP服务仍在运行，则不允许直接退出
            if (_host != null && (_host.IsIppServiceEnabled))
            {
                var result = MessageBox.Show(
                    "IPP 服务当前仍在运行。\r\n为了避免中断客户端打印，请先在界面中停止服务，然后再退出程序。",
                    "无法退出",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                e.Cancel = true;
                return;
            }

            StopServer();
            _trayIcon?.Dispose();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _configWatcher?.Dispose();
                _trayIcon?.Dispose();
                _appIcon?.Dispose();
                _tcpServer?.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized)
            {
                HideToTray();
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_launchedFromAutorun || _settings.AutoStart)
            {
                HideToTray(silent: true);
            }
        }

        private void HandleAutoStartCheckChanged()
        {
            if (_initializingOptions || _settings == null)
            {
                return;
            }
            _settings.AutoStart = _autoStartCheckBox.Checked;
            PersistSettingsSilently();
        }

        private void HandleRunOnBootCheckChanged()
        {
            if (_initializingOptions || _settings == null)
            {
                return;
            }
            _settings.RunOnBoot = _runOnBootCheckBox.Checked;
            PersistSettingsSilently();
            UpdateAutoRunRegistration(_settings.RunOnBoot);
        }

        private void HandleRestartMinutesChanged()
        {
            _settings.ServiceRestartMinutes = (int)_restartMinutesInput.Value;

            try
            {
                Configuration.AppSettingsStore.Save(_settings);
                AppendLog($"自动重启间隔已设为 {_settings.ServiceRestartMinutes} 分钟（0 表示禁用）");
            }
            catch (Exception ex)
            {
                AppendLog("保存自动重启间隔失败：" + ex.Message);
            }
        }

        private void HandleEnableMdnsCheckChanged()
        {
            if (_initializingOptions || _settings == null)
            {
                return;
            }
            _settings.EnableMdnsDiscovery = _enableMdnsCheckBox.Checked;
            PersistSettingsSilently();
        }

        private void PersistSettingsSilently(bool force = false)
        {
            if ((!force && (_suppressAutoSave || _settings == null)) || _settings == null)
            {
                return;
            }

            _settings.BasePrefix = BuildCurrentPrefix();
            _settings.PrinterMappings = _printerMappings.ToList();
            _settings.EnableTcp9100Service = _enableTcpServiceCheckBox.Checked;
            _settings.TcpPrinterTasks = _tcpTasks.ToList();
            _settings.LastUsedPort = (int)_portInput.Value;
            
            // 保存IP/MAC限制配置
            if (_settings.IpMacRestriction == null)
            {
                _settings.IpMacRestriction = Configuration.IpMacRestriction.CreateDefault();
            }
            _settings.IpMacRestriction.Enabled = _enableRestrictionCheckBox.Checked;
            _settings.IpMacRestriction.WhitelistMode = _whitelistRadioButton.Checked;
            _settings.IpMacRestriction.IpRules = _ipRulesList.ToList();
            _settings.IpMacRestriction.MacRules = _macRulesList.ToList();
            
            AppSettingsStore.Save(_settings);

            // 如果宿主已创建，则在配置变更后通知宿主进行热更新，
            // 这样 Web 管理界面看到的共享队列与 GUI 始终保持一致。
            // ReloadConfig 只读取配置并更新 ServerConfig，不会再次写文件，避免循环。
            if (_host != null)
            {
                try
                {
                    _host.ReloadConfig();
                }
                catch (Exception ex)
                {
                    AppendLog($"通知服务重载配置失败：{ex.Message}");
                }
            }
        }

        private bool HasValidPrinterMappings(out string error)
        {
            if (_printerMappings.Count == 0)
            {
                error = "请至少添加一个共享打印机。";
                return false;
            }

            foreach (var mapping in _printerMappings)
            {
                if (string.IsNullOrWhiteSpace(mapping.QueueName) || string.IsNullOrWhiteSpace(mapping.PrinterName))
                {
                    error = "存在无效的共享打印机映射，队列名称和目标打印机不能为空。";
                    return false;
                }
            }

            error = null;
            return true;
        }

        private void InitializeTrayIcon()
        {
            _trayMenu = new ContextMenuStrip();
            var showItem = new ToolStripMenuItem("显示主界面", null, (_, _) => ShowMainWindow());
            _trayStartMenuItem = new ToolStripMenuItem("启动服务", null, (_, _) => StartIppServiceFromUi());
            _trayStopMenuItem = new ToolStripMenuItem("停止服务", null, (_, _) => StopIppServiceFromUi());
            var exitItem = new ToolStripMenuItem("退出", null, (_, _) => ExitApplication());

            _trayMenu.Items.Add(showItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_trayStartMenuItem);
            _trayMenu.Items.Add(_trayStopMenuItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = _appIcon ?? SystemIcons.Application,
                Visible = true,
                Text = "IPP Server",
                ContextMenuStrip = _trayMenu
            };
            _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
            UpdateTrayMenuState();
        }

        private void UpdateTrayMenuState()
        {
            if (_trayStartMenuItem == null || _trayStopMenuItem == null)
            {
                return;
            }
            var hostRunning = _host != null;
            var ippRunning = hostRunning && (_host?.IsIppServiceEnabled ?? false);
            _trayStartMenuItem.Enabled = !hostRunning || !ippRunning;
            _trayStopMenuItem.Enabled = hostRunning && ippRunning;
        }

        private void ShowMainWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void HideToTray(bool silent = false)
        {
            if (_trayIcon == null)
            {
                return;
            }

            Hide();
            _trayIcon.Visible = true;

            if (!silent && !_trayBalloonShown)
            {
                _trayIcon.ShowBalloonTip(1500, "IPP Server", "程序已最小化到托盘，双击图标可重新打开。", ToolTipIcon.Info);
                _trayBalloonShown = true;
            }
        }

        private void ExitApplication()
        {
            _trayIcon.Visible = false;
            Close();
        }

        /// <summary>
        /// 更新开机自启动。
        ///
        /// 为什么用计划任务而不是注册表 Run 键：
        ///   本程序清单要求 requireAdministrator，而 Run 键是"普通权限启动"，
        ///   登录时会弹 UAC；无人值守的服务器上没人点确认，程序就根本不会启动。
        ///   计划任务用「登录时触发 + 最高权限」，登录后直接以管理员权限运行、不弹 UAC，
        ///   且运行在当前用户会话中，托盘图标和界面都正常显示。
        /// </summary>
        private void UpdateAutoRunRegistration(bool enabled)
        {
            try
            {
                // 先清理旧版本写入的 Run 键，避免与新机制重复启动
                try
                {
                    using var runKey = Registry.CurrentUser.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
                    if (runKey != null)
                    {
                        runKey.DeleteValue(AutoRunRegistryValue, false);
                    }
                }
                catch
                {
                    // 旧键清理失败不影响新机制
                }

                if (enabled)
                {
                    var command = $"/create /tn \"{AutoRunTaskName}\" /tr \"\\\"{Application.ExecutablePath}\\\" --autorun\" /sc onlogon /rl highest /f";
                    AppendLog(RunSchtasks(command)
                        ? "已设置开机自启动（计划任务，最高权限，登录后自动运行，不弹 UAC）"
                        : "设置开机自启动失败：请确认程序以管理员身份运行");
                }
                else
                {
                    AppendLog(RunSchtasks($"/delete /tn \"{AutoRunTaskName}\" /f")
                        ? "已取消开机自启动"
                        : "取消开机自启动失败（任务可能本就不存在）");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"更新自启动设置失败：{ex.Message}");
            }
        }

        private static bool RunSchtasks(string arguments)
        {
            try
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo("schtasks.exe", arguments)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var process = System.Diagnostics.Process.Start(startInfo);
                if (process == null)
                {
                    return false;
                }

                process.WaitForExit(15000);
                return process.HasExited && process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private void LoadApplicationIcon()
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(name => name.EndsWith(".server.ico", StringComparison.OrdinalIgnoreCase));

                if (!string.IsNullOrEmpty(resourceName))
                {
                    using var stream = assembly.GetManifestResourceStream(resourceName);
                    if (stream != null)
                    {
                        _appIcon = new Icon(stream);
                        Icon = (Icon)_appIcon.Clone();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"加载图标失败：{ex}");
            }

            Icon ??= SystemIcons.Application;
        }

        /// <summary>
        /// 更新TCP打印机防火墙规则（使用单条规则管理所有TCP端口）
        /// </summary>
        private volatile int[] _pendingFirewallPorts;
        private int _firewallWorkerRunning;

        /// <summary>
        /// 更新 TCP 防火墙规则。
        ///
        /// 注意：netsh 每次调用都要几百毫秒，**绝不能放在 UI 线程同步执行**。
        /// 原实现是同步调用，而它在表格改端口/改打印机/增删行等 9 处被触发，
        /// 所以用户会感觉界面明显卡顿。
        /// 现在改为：先在调用线程快照端口，再交给后台合并执行（300ms 合并窗口）。
        /// </summary>
        private void UpdateTcpFirewallRules()
        {
            int[] ports;
            try
            {
                ports = _tcpTasks == null
                    ? new int[0]
                    : _tcpTasks.Where(t => t != null && !string.IsNullOrWhiteSpace(t.PrinterName) && t.Port > 0)
                               .Select(t => t.Port).Distinct().ToArray();
            }
            catch
            {
                return;
            }

            _pendingFirewallPorts = ports;

            if (Interlocked.Exchange(ref _firewallWorkerRunning, 1) == 1)
            {
                return;   // 已有后台任务在跑，它结束前会再取最新值
            }

            Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var latest = _pendingFirewallPorts;
                        _pendingFirewallPorts = null;

                        if (latest == null)
                        {
                            break;
                        }

                        ApplyTcpFirewallRules(latest);
                        await Task.Delay(300).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _firewallWorkerRunning, 0);
                }
            });
        }

        private void ApplyTcpFirewallRules(int[] ports)
        {
            try
            {
                if (ports == null || ports.Length == 0)
                {
                    FirewallManager.RemoveTcpFirewallRule(AppendLog);
                    return;
                }

                FirewallManager.UpdateTcpFirewallRule(ports, AppendLog);
            }
            catch (Exception ex)
            {
                AppendLog($"更新TCP防火墙规则时发生错误：{ex.Message}");
            }
        }
        /// <param name="oldPort">旧端口号（如果为null或与当前端口相同则忽略）</param>
        private void EnsureFirewallRuleForPort(int currentPort, int? oldPort = null)
        {
            if (currentPort < 1 || currentPort > 65535)
            {
                return;
            }

            // 检查是否以管理员权限运行
            if (!FirewallManager.IsRunningAsAdministrator())
            {
                // 如果不是管理员权限，提示用户
                var oldPortInfo = oldPort.HasValue && oldPort.Value > 0 && oldPort.Value != currentPort
                    ? $"\n旧端口：{oldPort.Value}\n"
                    : "";
                
                AppendLog("提示：未以管理员权限运行，无法自动管理防火墙规则。");
                AppendLog($"当前端口：{currentPort}{oldPortInfo}");
                
                if (oldPort.HasValue && oldPort.Value > 0 && oldPort.Value != currentPort)
                {
                    AppendLog($"请手动删除旧端口 {oldPort.Value} 的防火墙规则，并添加端口 {currentPort} 的入站规则。");
                }
                else
                {
                    AppendLog($"请手动在Windows防火墙中开放端口 {currentPort} 的入站规则。");
                }
                return;
            }

            // 如果端口改变，切换防火墙规则；否则只确保当前端口规则存在
            try
            {
                if (oldPort.HasValue && oldPort.Value > 0 && oldPort.Value != currentPort)
                {
                    // 端口改变：删除旧规则，添加新规则
                    FirewallManager.SwitchFirewallRule(currentPort, oldPort, AppendLog);
                }
                else
                {
                    // 端口未改变：只确保当前端口规则存在
                    FirewallManager.EnsureFirewallRule(currentPort, AppendLog);

            // 清理历史遗留的失效端口规则（端口改过之后旧规则会残留）
            FirewallManager.CleanupStalePortRules(new[] { currentPort }, AppendLog);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"管理防火墙规则时发生错误：{ex.Message}");
            }
        }

        private void InitializeRestrictionTab()
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 3,
                ColumnCount = 1,
                Padding = new Padding(8)
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

            // 顶部：总开关和模式选择
            layout.Controls.Add(CreateRestrictionHeaderPanel(), 0, 0);
            
            // 中间：IP规则管理
            layout.Controls.Add(CreateIpRulesPanel(), 0, 1);
            
            // 底部：MAC规则管理
            layout.Controls.Add(CreateMacRulesPanel(), 0, 2);

            _restrictionTab.Padding = new Padding(3);
            _restrictionTab.Controls.Add(layout);
            _tabControl.TabPages.Add(_restrictionTab);
        }

        /// <summary>核心功能说明（关于页展示）</summary>
        private static string BuildFeatureSummary()
        {
            return
                "【打印服务】" + Environment.NewLine +
                "  · 同时提供 IPP（Internet Printing Protocol）与 TCP 9100（RAW）网络打印服务" + Environment.NewLine +
                "  · 支持 IPP/1.1 与 IPP/2.0，兼容 Windows、macOS、Linux（麒麟/UOS）客户端" + Environment.NewLine +
                "  · 客户端零驱动打印：PDF 服务端渲染、PWG Raster 与 Apple URF 光栅解码" + Environment.NewLine +
                "  · 支持多队列映射，单个服务可共享多台打印机" + Environment.NewLine +
                "  · 自动识别主机型（GDI）打印机，避免无效的 RAW 直通" + Environment.NewLine +
                Environment.NewLine +
                "【作业与队列】" + Environment.NewLine +
                "  · 打印机级串行调度，同一打印机上的作业严格按序执行" + Environment.NewLine +
                "  · 作业状态完整上报（pending / processing / completed / canceled / aborted）" + Environment.NewLine +
                "  · 队列深度与等待超时保护，过载时返回 server-error-busy 供客户端重试" + Environment.NewLine +
                "  · 支持作业查看、取消与重新打印" + Environment.NewLine +
                "  · 空闲时自动重启，避免长时间运行后服务失联" + Environment.NewLine +
                Environment.NewLine +
                "【状态与诊断】" + Environment.NewLine +
                "  · 上报打印机真实状态（缺纸、卡纸、脱机、门开、需人工干预等）" + Environment.NewLine +
                "  · 按打印机实际能力声明属性（彩色支持、分辨率、纸张）" + Environment.NewLine +
                "  · 日志记录客户端 IP、MAC、主机名与操作系统，便于快速定位问题" + Environment.NewLine +
                "  · 日志小体积循环覆盖（1 MB × 2 份 × 2 天，最坏约 4 MB）" + Environment.NewLine +
                Environment.NewLine +
                "【管理与安全】" + Environment.NewLine +
                "  · 图形界面与 Web 管理平台配置双向同步" + Environment.NewLine +
                "  · Web 管理支持密码认证" + Environment.NewLine +
                "  · IP / MAC 访问控制（白名单 / 黑名单模式）" + Environment.NewLine +
                "  · 运行日志查看、清空与导出" + Environment.NewLine +
                "  · 支持开机自启、最小化到系统托盘" + Environment.NewLine +
                Environment.NewLine +
                "【兼容性】" + Environment.NewLine +
                "  · Windows XP / 7 / 8 / 10 / 11 客户端" + Environment.NewLine +
                "  · 银河麒麟 V10、统信 UOS 等国产 Linux 系统（IPP Everywhere）" + Environment.NewLine +
                "  · macOS（IPP Everywhere / AirPrint）与 iOS / iPadOS（AirPrint）";
        }
        private string GetVersionDisplayText()
        {
            try
            {
                var version = Assembly.GetExecutingAssembly()?.GetName()?.Version;
                if (version == null)
                {
                    return "未知";
                }

                // 显示为 2.0.0（三段），第四段（修订号）不展示
                return version.Revision > 0
                    ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                    : $"{version.Major}.{version.Minor}.{version.Build}";
            }
            catch
            {
                return "未知";
            }
        }

        private Control CreateRestrictionHeaderPanel()
        {
            var panel = new GroupBox
            {
                Text = "IP/MAC地址限制设置",
                Dock = DockStyle.Fill
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 3,
                ColumnCount = 2,
                Padding = new Padding(10)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // 启用限制开关
            _enableRestrictionCheckBox.Text = "启用IP/MAC地址限制";
            _enableRestrictionCheckBox.AutoSize = true;
            _enableRestrictionCheckBox.CheckedChanged += (_, _) =>
            {
                if (_initializingOptions || _settings == null)
                {
                    return;
                }
                UpdateRestrictionControlsState();
                PersistSettingsSilently();
            };
            layout.Controls.Add(_enableRestrictionCheckBox, 0, 0);
            layout.SetColumnSpan(_enableRestrictionCheckBox, 2);

            // 模式选择
            var modeLabel = new Label
            {
                Text = "限制模式：",
                AutoSize = true,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft
            };
            layout.Controls.Add(modeLabel, 0, 1);

            var modePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true
            };
            _blacklistRadioButton.Text = "黑名单（禁止列表中的地址）";
            _blacklistRadioButton.AutoSize = true;
            _blacklistRadioButton.Checked = true;
            _blacklistRadioButton.CheckedChanged += (_, _) =>
            {
                if (_initializingOptions || _settings == null)
                {
                    return;
                }
                PersistSettingsSilently();
            };
            modePanel.Controls.Add(_blacklistRadioButton);

            _whitelistRadioButton.Text = "白名单（仅允许列表中的地址）";
            _whitelistRadioButton.AutoSize = true;
            _whitelistRadioButton.CheckedChanged += (_, _) =>
            {
                if (_initializingOptions || _settings == null)
                {
                    return;
                }
                PersistSettingsSilently();
            };
            modePanel.Controls.Add(_whitelistRadioButton);
            layout.Controls.Add(modePanel, 1, 1);

            panel.Controls.Add(layout);
            return panel;
        }

        private Control CreateIpRulesPanel()
        {
            var panel = new GroupBox
            {
                Text = "IP地址规则",
                Dock = DockStyle.Fill
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2,
                ColumnCount = 1
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

            // IP规则列表
            _ipRulesGrid.Dock = DockStyle.Fill;
            _ipRulesGrid.AutoGenerateColumns = false;
            _ipRulesGrid.AllowUserToAddRows = false;
            _ipRulesGrid.AllowUserToDeleteRows = false;
            _ipRulesGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _ipRulesGrid.ReadOnly = true;
            _ipRulesGrid.BorderStyle = BorderStyle.FixedSingle;
            _ipRulesGrid.BackgroundColor = System.Drawing.Color.White;
            _ipRulesGrid.GridColor = System.Drawing.Color.LightGray;
            
            // 设置默认单元格样式
            _ipRulesGrid.DefaultCellStyle.BackColor = System.Drawing.Color.White;
            _ipRulesGrid.DefaultCellStyle.ForeColor = System.Drawing.Color.Black;
            _ipRulesGrid.DefaultCellStyle.SelectionBackColor = System.Drawing.Color.FromArgb(0, 120, 215);
            _ipRulesGrid.DefaultCellStyle.SelectionForeColor = System.Drawing.Color.White;
            _ipRulesGrid.DefaultCellStyle.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
            
            // 设置表头样式
            _ipRulesGrid.ColumnHeadersDefaultCellStyle.BackColor = System.Drawing.Color.FromArgb(240, 240, 240);
            _ipRulesGrid.ColumnHeadersDefaultCellStyle.ForeColor = System.Drawing.Color.Black;
            _ipRulesGrid.ColumnHeadersDefaultCellStyle.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F, System.Drawing.FontStyle.Bold);
            _ipRulesGrid.EnableHeadersVisualStyles = false;
            
            _ipRulesGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "序号",
                Width = 60,
                ReadOnly = true,
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = System.Drawing.Color.White,
                    ForeColor = System.Drawing.Color.Black,
                    Alignment = DataGridViewContentAlignment.MiddleCenter
                }
            });
            _ipRulesGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "IP规则",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                ReadOnly = true,
                DataPropertyName = "", // 空字符串表示绑定到列表项本身
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = System.Drawing.Color.White,
                    ForeColor = System.Drawing.Color.Black,
                    Alignment = DataGridViewContentAlignment.MiddleLeft,
                    Padding = new Padding(5, 0, 5, 0)
                }
            });
            _ipRulesGrid.DataSource = _ipRulesList;
            _ipRulesGrid.CellFormatting += (sender, e) =>
            {
                if (e.ColumnIndex == 0 && e.RowIndex >= 0)
                {
                    // 序号列
                    e.Value = (e.RowIndex + 1).ToString();
                    e.FormattingApplied = true;
                }
                else if (e.ColumnIndex == 1 && e.RowIndex >= 0 && e.RowIndex < _ipRulesList.Count)
                {
                    // IP规则列 - 直接显示列表项的值
                    e.Value = _ipRulesList[e.RowIndex];
                    e.FormattingApplied = true;
                }
            };
            layout.Controls.Add(_ipRulesGrid, 0, 0);

            // 按钮面板
            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight
            };
            _addIpRuleButton.Text = "添加IP规则";
            _addIpRuleButton.AutoSize = false;
            _addIpRuleButton.Width = 120;
            _addIpRuleButton.Height = 30;
            _addIpRuleButton.Click += (_, _) => AddIpRule();
            buttonPanel.Controls.Add(_addIpRuleButton);

            _removeIpRuleButton.Text = "删除选中";
            _removeIpRuleButton.AutoSize = false;
            _removeIpRuleButton.Width = 120;
            _removeIpRuleButton.Height = 30;
            _removeIpRuleButton.Click += (_, _) => RemoveIpRule();
            buttonPanel.Controls.Add(_removeIpRuleButton);
            layout.Controls.Add(buttonPanel, 0, 1);

            panel.Controls.Add(layout);
            return panel;
        }

        private Control CreateMacRulesPanel()
        {
            var panel = new GroupBox
            {
                Text = "MAC地址规则",
                Dock = DockStyle.Fill
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 2,
                ColumnCount = 1
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));

            // MAC规则列表
            _macRulesGrid.Dock = DockStyle.Fill;
            _macRulesGrid.AutoGenerateColumns = false;
            _macRulesGrid.AllowUserToAddRows = false;
            _macRulesGrid.AllowUserToDeleteRows = false;
            _macRulesGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _macRulesGrid.ReadOnly = true;
            _macRulesGrid.BorderStyle = BorderStyle.FixedSingle;
            _macRulesGrid.BackgroundColor = System.Drawing.Color.White;
            _macRulesGrid.GridColor = System.Drawing.Color.LightGray;
            
            // 设置默认单元格样式
            _macRulesGrid.DefaultCellStyle.BackColor = System.Drawing.Color.White;
            _macRulesGrid.DefaultCellStyle.ForeColor = System.Drawing.Color.Black;
            _macRulesGrid.DefaultCellStyle.SelectionBackColor = System.Drawing.Color.FromArgb(0, 120, 215);
            _macRulesGrid.DefaultCellStyle.SelectionForeColor = System.Drawing.Color.White;
            _macRulesGrid.DefaultCellStyle.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
            
            // 设置表头样式
            _macRulesGrid.ColumnHeadersDefaultCellStyle.BackColor = System.Drawing.Color.FromArgb(240, 240, 240);
            _macRulesGrid.ColumnHeadersDefaultCellStyle.ForeColor = System.Drawing.Color.Black;
            _macRulesGrid.ColumnHeadersDefaultCellStyle.Font = new System.Drawing.Font("Microsoft YaHei UI", 9F, System.Drawing.FontStyle.Bold);
            _macRulesGrid.EnableHeadersVisualStyles = false;
            
            _macRulesGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "序号",
                Width = 60,
                ReadOnly = true,
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = System.Drawing.Color.White,
                    ForeColor = System.Drawing.Color.Black,
                    Alignment = DataGridViewContentAlignment.MiddleCenter
                }
            });
            _macRulesGrid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "MAC规则",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                ReadOnly = true,
                DataPropertyName = "", // 空字符串表示绑定到列表项本身
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = System.Drawing.Color.White,
                    ForeColor = System.Drawing.Color.Black,
                    Alignment = DataGridViewContentAlignment.MiddleLeft,
                    Padding = new Padding(5, 0, 5, 0)
                }
            });
            _macRulesGrid.DataSource = _macRulesList;
            _macRulesGrid.CellFormatting += (sender, e) =>
            {
                if (e.ColumnIndex == 0 && e.RowIndex >= 0)
                {
                    // 序号列
                    e.Value = (e.RowIndex + 1).ToString();
                    e.FormattingApplied = true;
                }
                else if (e.ColumnIndex == 1 && e.RowIndex >= 0 && e.RowIndex < _macRulesList.Count)
                {
                    // MAC规则列 - 直接显示列表项的值
                    e.Value = _macRulesList[e.RowIndex];
                    e.FormattingApplied = true;
                }
            };
            layout.Controls.Add(_macRulesGrid, 0, 0);

            // 按钮面板
            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight
            };
            _addMacRuleButton.Text = "添加MAC规则";
            _addMacRuleButton.AutoSize = false;
            _addMacRuleButton.Width = 120;
            _addMacRuleButton.Height = 30;
            _addMacRuleButton.Click += (_, _) => AddMacRule();
            buttonPanel.Controls.Add(_addMacRuleButton);

            _removeMacRuleButton.Text = "删除选中";
            _removeMacRuleButton.AutoSize = false;
            _removeMacRuleButton.Width = 120;
            _removeMacRuleButton.Height = 30;
            _removeMacRuleButton.Click += (_, _) => RemoveMacRule();
            buttonPanel.Controls.Add(_removeMacRuleButton);
            layout.Controls.Add(buttonPanel, 0, 1);

            panel.Controls.Add(layout);
            return panel;
        }

        private void UpdateRestrictionControlsState()
        {
            var enabled = _enableRestrictionCheckBox.Checked;
            _whitelistRadioButton.Enabled = enabled;
            _blacklistRadioButton.Enabled = enabled;
            _ipRulesGrid.Enabled = enabled;
            _macRulesGrid.Enabled = enabled;
            _addIpRuleButton.Enabled = enabled;
            _removeIpRuleButton.Enabled = enabled;
            _addMacRuleButton.Enabled = enabled;
            _removeMacRuleButton.Enabled = enabled;
        }

        private void AddIpRule()
        {
            using (var dialog = new Form
            {
                Text = "添加IP规则",
                Width = 500,
                Height = 200,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterParent
            })
            {
                var layout = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    RowCount = 3,
                    ColumnCount = 1,
                    Padding = new Padding(10)
                };
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                var label = new Label
                {
                    Text = "请输入IP规则（支持单个IP、CIDR网段如192.168.1.0/24、IP范围如192.168.1.1-192.168.1.100）：",
                    AutoSize = true,
                    Dock = DockStyle.Fill
                };
                layout.Controls.Add(label, 0, 0);

                var textBox = new TextBox
                {
                    Dock = DockStyle.Fill,
                    Font = new System.Drawing.Font("Consolas", 9)
                };
                layout.Controls.Add(textBox, 0, 1);

                var buttonPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.RightToLeft
                };
                var okButton = new Button { Text = "确定", DialogResult = DialogResult.OK, Width = 80 };
                var cancelButton = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Width = 80 };
                buttonPanel.Controls.Add(okButton);
                buttonPanel.Controls.Add(cancelButton);
                layout.Controls.Add(buttonPanel, 0, 2);

                dialog.Controls.Add(layout);
                dialog.AcceptButton = okButton;
                dialog.CancelButton = cancelButton;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    var rule = textBox.Text.Trim();
                    if (string.IsNullOrWhiteSpace(rule))
                    {
                        MessageBox.Show("IP规则不能为空。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    if (!Configuration.IpMacValidator.ValidateIpRule(rule, out var errorMessage))
                    {
                        MessageBox.Show($"IP规则格式无效：{errorMessage}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    if (_ipRulesList.Contains(rule))
                    {
                        MessageBox.Show("该IP规则已存在。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    _ipRulesList.Add(rule);
                    PersistSettingsSilently();
                    AppendLog($"已添加IP规则：{rule}");
                }
            }
        }

        private void RemoveIpRule()
        {
            if (_ipRulesGrid.SelectedRows.Count == 0)
            {
                MessageBox.Show("请先选择要删除的IP规则。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var selectedIndex = _ipRulesGrid.SelectedRows[0].Index;
            if (selectedIndex >= 0 && selectedIndex < _ipRulesList.Count)
            {
                var rule = _ipRulesList[selectedIndex];
                if (MessageBox.Show($"确定要删除IP规则：{rule}？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _ipRulesList.RemoveAt(selectedIndex);
                    PersistSettingsSilently();
                    AppendLog($"已删除IP规则：{rule}");
                }
            }
        }

        private void AddMacRule()
        {
            using (var dialog = new Form
            {
                Text = "添加MAC规则",
                Width = 500,
                Height = 200,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterParent
            })
            {
                var layout = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    RowCount = 3,
                    ColumnCount = 1,
                    Padding = new Padding(10)
                };
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                var label = new Label
                {
                    Text = "请输入MAC规则（支持完整MAC地址如00:11:22:33:44:55或通配符如00:11:22:*:*:*）：",
                    AutoSize = true,
                    Dock = DockStyle.Fill
                };
                layout.Controls.Add(label, 0, 0);

                var textBox = new TextBox
                {
                    Dock = DockStyle.Fill,
                    Font = new System.Drawing.Font("Consolas", 9),
                    Text = "00:11:22:33:44:55"
                };
                layout.Controls.Add(textBox, 0, 1);

                var buttonPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.RightToLeft
                };
                var okButton = new Button { Text = "确定", DialogResult = DialogResult.OK, Width = 80 };
                var cancelButton = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Width = 80 };
                buttonPanel.Controls.Add(okButton);
                buttonPanel.Controls.Add(cancelButton);
                layout.Controls.Add(buttonPanel, 0, 2);

                dialog.Controls.Add(layout);
                dialog.AcceptButton = okButton;
                dialog.CancelButton = cancelButton;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    var rule = textBox.Text.Trim();
                    if (string.IsNullOrWhiteSpace(rule))
                    {
                        MessageBox.Show("MAC规则不能为空。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    if (!Configuration.IpMacValidator.ValidateMacRule(rule, out var errorMessage))
                    {
                        MessageBox.Show($"MAC规则格式无效：{errorMessage}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    // 标准化MAC地址格式（支持多种输入格式）
                    rule = Configuration.IpMacValidator.NormalizeMacAddress(rule);
                    if (rule == null)
                    {
                        MessageBox.Show("MAC规则格式无效，无法标准化。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    if (_macRulesList.Contains(rule))
                    {
                        MessageBox.Show("该MAC规则已存在。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }

                    _macRulesList.Add(rule);
                    PersistSettingsSilently();
                    AppendLog($"已添加MAC规则：{rule}");
                }
            }
        }

        private void RemoveMacRule()
        {
            if (_macRulesGrid.SelectedRows.Count == 0)
            {
                MessageBox.Show("请先选择要删除的MAC规则。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var selectedIndex = _macRulesGrid.SelectedRows[0].Index;
            if (selectedIndex >= 0 && selectedIndex < _macRulesList.Count)
            {
                var rule = _macRulesList[selectedIndex];
                if (MessageBox.Show($"确定要删除MAC规则：{rule}？", "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    _macRulesList.RemoveAt(selectedIndex);
                    PersistSettingsSilently();
                    AppendLog($"已删除MAC规则：{rule}");
                }
            }
        }
    }
}

