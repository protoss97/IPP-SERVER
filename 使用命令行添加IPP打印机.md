# 使用命令行添加 IPP 打印机

如果图形界面无法添加 IPP 端口，可以使用命令行方式。

## 方法一：使用 PowerShell（推荐）

1. **打开 PowerShell（管理员权限）**
   - 按 `Win + X`
   - 选择 "Windows PowerShell (管理员)" 或 "终端 (管理员)"

2. **删除现有打印机（如果存在）**
   ```powershell
   Remove-Printer -Name "HP1018" -ErrorAction SilentlyContinue
   ```

3. **添加 IPP 打印机**
   ```powershell
   # 方法 1：使用 Add-Printer 命令
   Add-Printer -ConnectionName "http://192.168.1.3:8631/printers/hp1018"
   
   # 或者使用完整 URI
   Add-Printer -ConnectionName "ipp://192.168.1.3:8631/printers/hp1018"
   ```

4. **验证打印机已添加**
   ```powershell
   Get-Printer -Name "HP1018" | Format-List Name, PortName, DriverName
   ```

## 方法二：使用 rundll32 命令

1. **打开命令提示符（管理员权限）**

2. **添加 IPP 打印机**
   ```cmd
   rundll32 printui.dll,PrintUIEntry /in /n "HP1018" /u "http://192.168.1.3:8631/printers/hp1018"
   ```

## 方法三：使用 PrintUI 图形界面

1. **打开 PrintUI**
   - 按 `Win + R`
   - 输入 `printui.exe` 并按回车

2. **添加打印机**
   - 在 PrintUI 窗口中，选择 "添加打印机"
   - 选择 "网络打印机"
   - 输入 IPP URI：`http://192.168.1.3:8631/printers/hp1018`
   - 完成向导

## 验证

添加完成后，检查端口配置：

```powershell
# 查看打印机端口
$printer = Get-Printer -Name "HP1018"
$port = Get-PrinterPort -Name $printer.PortName
Write-Host "端口名称: $($port.Name)"
Write-Host "端口类型: $($port.Description)"
Write-Host "端口地址: $($port.PrinterHostAddress)"
```

正确的配置应该是：
- 端口类型：`Internet Printing Protocol (IPP)`
- 端口地址：`192.168.1.3:8631/printers/hp1018`

## 测试打印

配置正确后，尝试打印测试页：
```powershell
# 打印测试页
rundll32 printui.dll,PrintUIEntry /k /n "HP1018"
```

然后查看服务器日志，应该能看到 `Print-Job` 请求。

