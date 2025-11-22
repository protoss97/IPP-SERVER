# Windows客户端IPP打印机自动发现配置指南

## 问题说明

虽然服务器端已经正确注册了IPP mDNS服务，但Windows客户端的"添加设备"或"添加打印机"功能可能默认不会自动发现IPP打印机。需要确保相关Windows服务已启用。

## 客户端配置步骤

### 1. 启用Windows发现服务

以**管理员权限**打开PowerShell，执行以下命令：

```powershell
# 启用功能发现服务
Set-Service -Name "FDResPub" -StartupType Automatic -Status Running
Start-Service -Name "FDResPub"

# 启用SSDP发现服务（用于设备发现）
Set-Service -Name "SSDPSRV" -StartupType Automatic -Status Running
Start-Service -Name "SSDPSRV"

# 启用UPnP设备主机服务
Set-Service -Name "upnphost" -StartupType Automatic -Status Running
Start-Service -Name "upnphost"
```

### 2. 确保IPP客户端功能已启用

```powershell
# 检查IPP客户端功能是否已安装
Get-WindowsOptionalFeature -Online -FeatureName "Printing-InternetPrinting-Client" | Select-Object FeatureName,State

# 如果未启用，执行以下命令启用
Enable-WindowsOptionalFeature -Online -FeatureName "Printing-InternetPrinting-Client" -All -NoRestart
```

### 3. 通过命令行添加IPP打印机（推荐方法）

如果自动发现仍然不可用，可以通过命令行直接添加IPP打印机：

```powershell
# 方法1：使用Add-Printer命令
Add-Printer -ConnectionName "http://192.168.31.103:631/printers/mDNS_M6200_PRINT"

# 方法2：使用rundll32命令
rundll32 printui.dll,PrintUIEntry /in /n "IPP打印机名称" /u "http://192.168.31.103:631/printers/mDNS_M6200_PRINT"
```

### 4. 验证mDNS服务发现

在客户端电脑上，以管理员权限运行PowerShell，执行：

```powershell
# 安装Bonjour服务（如果未安装）
# 可以从Apple官网下载：https://support.apple.com/kb/DL999

# 使用dns-sd工具浏览IPP服务
dns-sd -B _ipp._tcp local
```

等待几秒钟，应该能看到服务器端注册的IPP打印机服务。

### 5. 检查防火墙设置

确保客户端防火墙允许：
- UDP端口5353（mDNS）
- TCP端口631（IPP）

## 验证服务器端mDNS注册

在服务器端运行以下命令验证mDNS注册是否正确：

```powershell
# 查看已注册的服务
nmap -sU -p 5353 --script dns-service-discovery 192.168.31.103

# 或使用dns-sd工具
dns-sd -L "Pantum-F507FC-M6200W-series" _ipp._tcp local
```

## 常见问题

### Q: 为什么看不到IPP打印机？
A: Windows 10/11的"添加设备"功能主要使用WSD协议，而不是IPP mDNS。建议：
1. 使用"添加打印机"而不是"添加设备"
2. 或使用命令行直接添加IPP打印机

### Q: dns-sd可以找到服务，但Windows界面找不到？
A: Windows可能不支持纯粹的IPP mDNS自动发现，需要通过命令行或手动输入URI添加。

### Q: 防火墙已配置，但仍无法发现？
A: 检查网络是否在同一子网，某些路由器可能阻止组播流量。

## 注意事项

- Windows 7需要单独安装Bonjour服务才能支持mDNS
- Windows 10/11通常已内置mDNS支持，但IPP发现可能需要额外配置
- 建议优先使用命令行方式添加IPP打印机，这是最可靠的方法

