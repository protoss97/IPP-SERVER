using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Printing;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text;
using System.Windows.Forms;
using IppServer.Host.Configuration;
using Microsoft.Win32;
using System.Reflection;

namespace IppServer.Host.Ui
{
    internal sealed class MainForm : Form
    {
        private readonly BindingList<string> _installedPrinters = new BindingList<string>();
        private BindingList<PrinterMapping> _printerMappings;

        private readonly TabControl _tabControl = new TabControl();
        private readonly TabPage _configTab = new TabPage("配置");
        private readonly TabPage _logTab = new TabPage("运行日志");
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
        private readonly Button _startButton = new Button();
        private readonly Button _stopButton = new Button();
        private readonly Button _saveButton = new Button();
        private readonly Button _installServiceButton = new Button();
        private readonly CheckBox _autoStartCheckBox = new CheckBox();
        private readonly CheckBox _runOnBootCheckBox = new CheckBox();
        private readonly CheckBox _enableMdnsCheckBox = new CheckBox();
        private readonly Label _statusLabel = new Label();
        private readonly RichTextBox _logTextBox = new RichTextBox();
        private readonly Button _clearLogButton = new Button();
        private readonly BindingList<InterfaceOption> _interfaceOptions = new BindingList<InterfaceOption>();
        private bool _isUpdatingNetworkInputs;
        private DataGridViewComboBoxColumn _printerComboColumn;
        private bool _queueNameDirty;
        private bool _suppressQueueSuggestion;
        private bool _initializingOptions;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayStartMenuItem;
        private ToolStripMenuItem _trayStopMenuItem;
        private readonly bool _launchedFromAutorun;
        private bool _trayBalloonShown;
        private Icon _appIcon;
        private const string AutoRunRegistryValue = "IPPServerHost";

        private AppSettings _settings;
        private IppServerHost _host;
        private System.IO.FileSystemWatcher _configWatcher;
        private bool _isReloadingConfig;

        public MainForm(bool launchedFromAutorun = false)
        {
            _launchedFromAutorun = launchedFromAutorun;
            Text = "IPP Server 管理控制台";
            Width = 900;
            Height = 640;
            Font = new System.Drawing.Font("Segoe UI", 9F);
            BackColor = System.Drawing.Color.WhiteSmoke;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;

            _settings = AppSettingsStore.Load();
            _printerMappings = new BindingList<PrinterMapping>(_settings.PrinterMappings ?? new List<PrinterMapping>());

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
                var configPath = System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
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
                
                // 检查是否有变化
                if (!AreSettingsEqual(_settings, newSettings))
                {
                    _settings = newSettings;
                    _printerMappings = new BindingList<PrinterMapping>(_settings.PrinterMappings ?? new List<PrinterMapping>());
                    
                    // 更新UI
                    BindData();
                    LoadNetworkInterfaceOptions();
                    InitializeOptionStates();
                    
                    // 如果服务正在运行，更新状态栏显示
                    if (_host != null)
                    {
                        // 使用_settings.BasePrefix（从配置文件读取的最新值）并规范化显示
                        // 这样可以确保状态栏显示的是最新的配置，即使_host.DisplayBasePrefix还没有更新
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
            
            return true;
        }

        private void InitializeLayout()
        {
            _tabControl.Dock = DockStyle.Fill;
            Controls.Add(_tabControl);

            var mainLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                RowCount = 4,
                Padding = new Padding(12),
                BackColor = System.Drawing.Color.White
            };
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 190));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));

            mainLayout.Controls.Add(CreateListenerGroup(), 0, 0);
            mainLayout.Controls.Add(CreateSharingGroup(), 0, 1);
            mainLayout.Controls.Add(CreateActionsPanel(), 0, 2);
            mainLayout.Controls.Add(CreateStatusPanel(), 0, 3);

            _configTab.Padding = new Padding(3);
            _configTab.Controls.Add(mainLayout);
            _tabControl.TabPages.Add(_configTab);

            InitializeLogTab();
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
            _portInput.Value = 8631;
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
            _effectiveUrlLabel.Text = "HTTP: http://0.0.0.0:8631/printers/\r\nIPP:   ipp://0.0.0.0:8631/printers/";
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
                Padding = new Padding(0, 8, 0, 0)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            var optionsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                AutoSize = true,
                WrapContents = true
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
            _installServiceButton.Text = "安装/更新服务";

            buttonsPanel.Controls.Add(_installServiceButton);
            buttonsPanel.Controls.Add(_saveButton);
            buttonsPanel.Controls.Add(_stopButton);
            buttonsPanel.Controls.Add(_startButton);

            layout.Controls.Add(optionsPanel, 0, 0);
            layout.Controls.Add(buttonsPanel, 1, 0);

            return layout;
        }

        private Control CreateStatusPanel()
        {
            var container = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };

            var separator = new Panel
            {
                Dock = DockStyle.Top,
                Height = 1,
                Margin = new Padding(0),
                BackColor = Color.FromArgb(210, 210, 210)
            };

            var statusPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0),
                Padding = new Padding(10, 0, 10, 0),
                BackColor = Color.FromArgb(245, 245, 245),
                BorderStyle = BorderStyle.None
            };

            _statusLabel.AutoSize = false;
            _statusLabel.Dock = DockStyle.Fill;
            _statusLabel.Text = "状态：未启动";
            _statusLabel.Font = new Font(Font, FontStyle.Bold);
            _statusLabel.Margin = new Padding(0);
            _statusLabel.TextAlign = ContentAlignment.MiddleLeft;

            statusPanel.Controls.Add(_statusLabel);
            container.Controls.Add(statusPanel);
            container.Controls.Add(separator);

            return container;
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

        private void BindData()
        {
            ApplyPrefixToInputs(_settings.BasePrefix);
            _installedPrintersListBox.DataSource = _installedPrinters;
            _mappingGrid.DataSource = _printerMappings;
        }

        private void ApplyPrefixToInputs(string prefix)
        {
            _isUpdatingNetworkInputs = true;
            try
            {
                var hostValue = "+";
                var port = 8631;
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
            _installServiceButton.Click += (_, _) => InstallService();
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
            _interfaceCombo.SelectedIndexChanged += (_, _) => UpdateEffectiveUrlPreview();
            _refreshInterfacesButton.Click += (_, _) => LoadNetworkInterfaceOptions();
            _portInput.ValueChanged += (_, _) => UpdateEffectiveUrlPreview();
            _pathTextBox.TextChanged += (_, _) => UpdateEffectiveUrlPreview();
            _autoStartCheckBox.CheckedChanged += (_, _) => HandleAutoStartCheckChanged();
            _runOnBootCheckBox.CheckedChanged += (_, _) => HandleRunOnBootCheckChanged();
            _enableMdnsCheckBox.CheckedChanged += (_, _) => HandleEnableMdnsCheckChanged();
        }

        private void InitializeOptionStates()
        {
            _initializingOptions = true;
            _autoStartCheckBox.Checked = _settings.AutoStart;
            _runOnBootCheckBox.Checked = _settings.RunOnBoot;
            _enableMdnsCheckBox.Checked = _settings.EnableMdnsDiscovery;
            _initializingOptions = false;
            UpdateAutoRunRegistration(_settings.RunOnBoot);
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

            _interfaceOptions.Clear();
            _interfaceOptions.Add(new InterfaceOption("所有网卡 (0.0.0.0)", "+"));
            _interfaceOptions.Add(new InterfaceOption("本机回环 (127.0.0.1)", "127.0.0.1"));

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

            UpdateEffectiveUrlPreview();
        }

        private void RefreshPrinterColumnDataSource()
        {
            if (_printerComboColumn == null)
            {
                return;
            }

            _printerComboColumn.DataSource = null;
            _printerComboColumn.DataSource = _installedPrinters;
        }

        private void LoadInstalledPrinters()
        {
            _installedPrinters.Clear();
            foreach (string printer in PrinterSettings.InstalledPrinters)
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

        private void SaveSettings(bool showMessage = true)
        {
            _settings.BasePrefix = BuildCurrentPrefix();
            _settings.PrinterMappings = _printerMappings.ToList();
            
            // 管理防火墙规则：如果端口改变，删除旧规则，添加新规则
            var currentPort = (int)_portInput.Value;
            var oldPort = _settings.LastUsedPort;
            
            // 保存新端口号
            _settings.LastUsedPort = currentPort;
            
            AppSettingsStore.Save(_settings);
            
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
                _statusLabel.Text = "状态：未启动";
                return;
            }

            var displayPrefix = prefix ?? _host?.DisplayBasePrefix ?? _settings.BasePrefix;
            _statusLabel.Text = ippRunning
                ? $"状态：运行中 ({displayPrefix})"
                : $"状态：IPP 服务已暂停 ({displayPrefix})";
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
                var config = ServerConfig.FromUserInput(_settings.BasePrefix, _settings.PrinterMappings);
                _host = new IppServerHost(config, AppendLog, _settings.EnableMdnsDiscovery);
                _host.IppServiceStateChanged += OnIppServiceStateChanged;
                _host.Start();
                var displayPrefix = _host.DisplayBasePrefix ?? config.BasePrefix;
                UpdateStatus(true, displayPrefix);
                AppendLog("Web 管理服务已启动。");
                return true;
            }
            catch (Exception ex)
            {
                AppendLog($"启动 Web 服务失败：{ex}");
                return false;
            }
        }

        private void StopServer()
        {
            if (_host != null)
            {
                _host.IppServiceStateChanged -= OnIppServiceStateChanged;
                _host.Dispose();
                _host = null;
            }
            UpdateStatus(false);
            AppendLog("服务已停止。");
        }

        private void UpdateStatus(bool hostRunning, string prefix = null)
        {
            var ippRunning = hostRunning && (_host?.IsIppServiceEnabled ?? false);

            _startButton.Enabled = !hostRunning || !ippRunning;
            _stopButton.Enabled = hostRunning && ippRunning;
            _interfaceCombo.Enabled = !hostRunning;
            _refreshInterfacesButton.Enabled = !hostRunning;
            _portInput.Enabled = !hostRunning;
            _pathTextBox.Enabled = !hostRunning;
            _installedPrintersListBox.Enabled = !hostRunning;
            _queueNameTextBox.Enabled = !hostRunning;
            _addMappingButton.Enabled = !hostRunning;
            _removeMappingButton.Enabled = !hostRunning;
            _mappingGrid.Enabled = !hostRunning;
            _refreshPrintersButton.Enabled = !hostRunning;

            UpdateServiceStatusLabel(hostRunning, ippRunning, prefix);
            UpdateTrayMenuState();
        }

        private static void InstallService()
        {
            MessageBox.Show("服务安装功能将在后续版本提供。");
        }

        private void OnIppServiceStateChanged(bool isRunning)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool>(OnIppServiceStateChanged), isRunning);
                return;
            }

            var prefix = _host?.DisplayBasePrefix ?? _settings.BasePrefix;
            _startButton.Enabled = !isRunning;
            _stopButton.Enabled = isRunning;
            UpdateServiceStatusLabel(_host != null, isRunning, prefix);
            UpdateTrayMenuState();
        }

        private void AppendLog(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(AppendLog), message);
                return;
            }

            var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            _logTextBox.AppendText(line + Environment.NewLine);
            _logTextBox.SelectionStart = _logTextBox.TextLength;
            _logTextBox.ScrollToCaret();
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
                return 8631;
            }

            try
            {
                // 优先使用正则表达式直接从字符串中提取端口号（更可靠，不受URI解析影响）
                // 支持格式：http://+:8631/printers/ 或 http://192.168.1.1:8631/printers/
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
                
                return 8631; // 默认值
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
                
                return 8631;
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

        private void ClearLog()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ClearLog));
                return;
            }

            _logTextBox.Clear();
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

        private void HandleEnableMdnsCheckChanged()
        {
            if (_initializingOptions || _settings == null)
            {
                return;
            }
            _settings.EnableMdnsDiscovery = _enableMdnsCheckBox.Checked;
            PersistSettingsSilently();
        }

        private void PersistSettingsSilently()
        {
            _settings.BasePrefix = BuildCurrentPrefix();
            _settings.PrinterMappings = _printerMappings.ToList();
            AppSettingsStore.Save(_settings);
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

        private void UpdateAutoRunRegistration(bool enabled)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true)
                                ?? Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
                if (key == null)
                {
                    return;
                }

                if (enabled)
                {
                    var exePath = $"\"{Application.ExecutablePath}\" --autorun";
                    key.SetValue(AutoRunRegistryValue, exePath);
                }
                else
                {
                    key.DeleteValue(AutoRunRegistryValue, false);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"更新自启动设置失败：{ex.Message}");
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
        /// 确保指定端口的防火墙规则已添加，如果端口改变则删除旧规则
        /// </summary>
        /// <param name="currentPort">当前端口号</param>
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
                }
            }
            catch (Exception ex)
            {
                AppendLog($"管理防火墙规则时发生错误：{ex.Message}");
            }
        }
    }
}

