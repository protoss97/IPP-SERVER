# WSD测试服务程序

## 简介

这是一个独立的WSD（Web Services for Devices）测试程序，用于验证Windows"添加设备"功能能否自动发现WSD打印机服务。

**目的：**
- 先验证WSD协议能否被Windows发现
- 独立测试，不影响主项目
- 如果测试成功，再集成到主项目

## 功能

1. **WS-Discovery服务**（UDP 3702端口）
   - 监听Windows客户端发送的Probe请求
   - 响应ProbeMatch消息
   - 发送Hello消息（设备上线公告）
   - 支持Resolve请求响应

2. **WS-MetadataExchange服务**（HTTP端点）
   - 提供设备描述XML文档
   - 返回打印机信息
   - 指向IPP端点（模拟）

## 使用方法

### 1. 编译程序

```powershell
dotnet build .\WsdTestService\WsdTestService.csproj -c Release
```

### 2. 运行程序（需要管理员权限）

```powershell
# 以管理员身份运行PowerShell
.\WsdTestService\bin\Release\net462\WsdTestService.exe
```

**注意：**
- UDP 3702端口需要管理员权限绑定
- 如果防火墙阻止，需要添加防火墙规则

### 3. 添加防火墙规则

```powershell
# 添加UDP 3702端口规则（WSD发现）
netsh advfirewall firewall add rule name="WSD Test Service - Discovery" dir=in action=allow protocol=UDP localport=3702

# 添加HTTP端口规则（Metadata端点，默认8080）
netsh advfirewall firewall add rule name="WSD Test Service - Metadata" dir=in action=allow protocol=TCP localport=8080
```

### 4. 在Windows客户端测试

1. 在另一台Windows电脑上打开"设置" → "设备" → "打印机和扫描仪"
2. 点击"添加打印机或扫描仪"
3. 查看是否能发现"测试IPP打印机"

或者：

1. 打开"控制面板" → "设备和打印机"
2. 点击"添加设备"
3. 查看是否能发现测试打印机

### 5. 查看日志

程序运行时会显示详细的日志信息：
- WSD消息接收和发送
- HTTP请求处理
- 错误信息

## 程序输出示例

```
==========================================
WSD 测试服务程序
用于验证Windows能否发现WSD打印机
==========================================

本机IP地址: 192.168.31.103
HTTP端口: 8080

设备UUID: 550e8400-e29b-41d4-a716-446655440000
打印机名称: 测试IPP打印机
打印机URI: http://192.168.31.103:8080/ipp/printers/test-printer

正在启动WSD发现服务（UDP 3702）...
✓ WSD发现服务已启动

正在启动HTTP Metadata服务...
✓ HTTP Metadata服务已启动（端口 8080）

✓ HTTP请求监听已启动

==========================================
服务运行中...
请在Windows客户端打开'添加设备'，查看是否能发现：'测试IPP打印机'
按 Ctrl+C 停止服务
==========================================

正在发送WSD Hello消息（设备上线公告）...
✓ Hello消息已发送
```

## 测试验证

### 成功的标志：

1. **Windows客户端能够发现设备**
   - 在"添加设备"对话框中看到"测试IPP打印机"
   - 设备管理器中出现WSD设备

2. **程序日志显示活动**
   ```
   [WSD] 收到来自 192.168.31.xxx 的消息（xxx 字节）
   [WSD] 检测到Probe请求，正在响应...
   [WSD] ProbeMatch响应已发送到 192.168.31.xxx
   [HTTP] GET /wsd/device/metadata
   [HTTP] Metadata响应已发送（xxx 字节）
   ```

### 如果无法发现：

1. **检查防火墙**
   - 确保UDP 3702和TCP 8080端口已开放
   - 检查Windows防火墙是否阻止

2. **检查网络**
   - 确保客户端和服务端在同一局域网
   - 确保多播流量未被阻止

3. **检查权限**
   - 确保程序以管理员权限运行

4. **查看日志**
   - 检查是否有错误信息
   - 检查是否收到Probe请求

## 已知限制

1. **模拟打印机**
   - 只提供WSD发现和Metadata
   - 不包含实际的IPP打印服务
   - 打印机URI是模拟的

2. **简化实现**
   - 只实现基本的WS-Discovery功能
   - 部分高级特性未实现

## 下一步

如果测试成功（Windows能够发现设备）：

1. ✅ 确认WSD协议可以工作
2. ✅ 集成到主项目（IppServer.Host）
3. ✅ 连接到实际的IPP服务
4. ✅ 完善错误处理和日志

如果测试失败：

1. 检查SOAP消息格式
2. 检查XML命名空间
3. 使用Wireshark抓包分析
4. 对比物理打印机的WSD消息格式

## 技术细节

### 协议版本
- WS-Discovery 1.0
- WS-MetadataExchange 1.0
- WS-Addressing 2004/08

### 端口
- UDP 3702：WS-Discovery（多播）
- TCP 8080：HTTP Metadata端点（可配置）

### 设备类型
- `p:PrintDeviceType`（Microsoft打印机设备类型）

## 故障排除

### 错误："访问被拒绝"或"权限不足"
- 以管理员权限运行程序

### 错误："端口已被占用"
- 检查是否有其他程序占用UDP 3702端口
- 检查是否有其他WSD服务正在运行

### Windows无法发现设备
- 检查防火墙规则
- 确保网络支持多播
- 使用Wireshark抓包查看WSD消息
- 对比物理打印机的WSD响应格式

