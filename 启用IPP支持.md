# 在神州网信 WIN10 企业版中启用 IPP 支持

## 方法 1：通过控制面板启用功能

1. 打开"控制面板" > "程序" > "启用或关闭 Windows 功能"
2. 找到并勾选：
   - **Internet 打印客户端** (Internet Printing Client)
   - **Internet 打印服务** (Internet Printing Service) - 如果存在
3. 点击"确定"，等待安装完成
4. 重启计算机（如果需要）

## 方法 2：通过 PowerShell 启用

以管理员身份运行 PowerShell，执行：

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName "Printing-InternetPrinting-Client"
```

## 方法 3：通过命令行添加 IPP 打印机（无需启用功能）

如果上述方法不可用，可以直接通过命令行添加：

### 使用 rundll32 命令：

```cmd
rundll32 printui.dll,PrintUIEntry /il /n "IPP打印机" /t "打印机名称" /u "http://192.168.1.4:8631/printers/hp1018"
```

### 使用 PowerShell：

```powershell
Add-Printer -ConnectionName "http://192.168.1.4:8631/printers/hp1018"
```

### 使用 printui.exe：

1. 按 Win+R，输入 `printui.exe`，回车
2. 选择"添加打印机"
3. 选择"添加本地打印机"
4. 选择"创建新端口"
5. 选择"Standard TCP/IP Port"
6. 输入服务器 IP：`192.168.1.4`
7. 端口名：`8631`
8. 在端口属性中，选择"IPP"协议（如果可用）

## 方法 4：修改注册表强制启用 IPP（高级用户）

**警告：修改注册表有风险，请先备份！**

1. 按 Win+R，输入 `regedit`，回车
2. 导航到：`HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows NT\Printers`
3. 创建或修改 DWORD 值：
   - `DisableWebPnPDownload` = 0
   - `DisableHTTPPrinting` = 0
4. 重启打印后台处理程序服务：
   ```cmd
   net stop spooler
   net start spooler
   ```

## 验证 IPP 是否可用

添加打印机后，检查端口属性：
- 应该显示为 "Internet Printing Protocol (IPP)" 或 "IPP"
- 不应该显示为 "LPR" 或 "Raw"

如果仍然显示为 LPR，说明系统未正确识别为 IPP 打印机。

