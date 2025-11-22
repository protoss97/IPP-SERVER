# WSD 抓包分析指南

## 抓包目的
分析为什么Windows客户端收到ProbeMatch/ResolveMatch响应后，没有访问Metadata端点（HTTP 8080）。

## 使用 Wireshark 抓包步骤

### 1. 安装 Wireshark
如果还没有安装，请从 https://www.wireshark.org/ 下载并安装。

### 2. 开始抓包

#### 方法A：抓所有网络流量（推荐）
1. 打开 Wireshark
2. 选择正确的网络接口（通常是本地连接或Wi-Fi）
3. 点击 "开始捕获"（蓝色鲨鱼鳍图标）
4. 在过滤器中输入：
   ```
   udp.port == 3702 || tcp.port == 8080 || ip.addr == 192.168.31.162
   ```
   注意：Wireshark使用 `||` 表示OR，不是 `or`
5. 点击应用过滤器

#### 方法B：只抓关键流量
使用以下过滤器：
```
port 3702 || port 8080
```
或者更精确的：
```
(port 3702 || port 8080) && (ip.addr == 192.168.31.103 || ip.addr == 192.168.31.162)
```

### 3. 操作流程
1. **开始抓包**（在Wireshark中）
2. **启动服务器**（运行 `WsdTestService.exe`）
3. **等待服务器启动完成**
4. **在客户端打开"添加设备"**（或"设备和打印机" -> "添加打印机"）
5. **等待30-60秒**
6. **停止抓包**

### 4. 保存抓包文件
1. 文件 -> 导出分组解析结果 -> 纯文本
2. 保存为 `wsd_capture.txt`
3. 或者直接保存pcap文件：文件 -> 另存为 -> `wsd_capture.pcapng`

## 关键信息检查点

### 1. WSD 发现消息（UDP 3702）
查找：
- **Probe 请求**：从客户端（192.168.31.162）发送到 239.255.255.250:3702
- **ProbeMatch 响应**：从服务器（192.168.31.103:3702）发送到客户端
- **Resolve 请求**：从客户端发送
- **ResolveMatch 响应**：从服务器发送

### 2. HTTP Metadata 请求（TCP 8080）
查找：
- **HTTP GET** 或 **HTTP POST** 请求到 `192.168.31.103:8080`
- 路径应该是 `/wsd/device/metadata` 或 `/metadatabroker`
- 如果没有这些请求 → **问题就在这里！**

### 3. 检查 ProbeMatch/ResolveMatch 响应内容
在抓包中展开 ProbeMatch 响应，检查：
- `<d:XAddrs>` 标签中的URL
- 应该是：`http://192.168.31.103:8080/wsd/device/metadata`
- 格式是否正确（单个URL，没有多余空格）

## 使用 PowerShell 快速检查

在服务器上运行：
```powershell
# 检查是否收到HTTP请求
netstat -an | findstr ":8080"

# 检查WSD UDP流量
netstat -an | findstr ":3702"
```

在客户端上运行（如果有权限）：
```powershell
# 检查Windows是否发送了HTTP请求
netstat -an | findstr "192.168.31.103:8080"
```

## 如果没有 Wireshark

### 使用 netstat 监控
在服务器上运行：
```powershell
while ($true) {
    Clear-Host
    Write-Host "监控TCP 8080端口连接..." -ForegroundColor Cyan
    netstat -an | findstr ":8080" | findstr "ESTABLISHED"
    Start-Sleep -Seconds 2
}
```

### 使用 tcpdump（如果有）
```bash
tcpdump -i any -n "port 3702 or port 8080" -w wsd_capture.pcap
```

## 提供给我的信息

抓包完成后，请提供：
1. **完整的pcap文件**（如果可以）
2. **或者导出文本文件**，包含：
   - 所有UDP 3702的消息（Probe/ProbeMatch/Resolve/ResolveMatch）
   - 任何TCP 8080的连接尝试（如果有）
3. **特别关注**：
   - ProbeMatch响应中的XAddrs值
   - 是否有任何TCP连接尝试到8080端口
   - Windows是否发送了HTTP请求但被防火墙阻止

## 可能的问题分析

### 问题1：Windows没有发送HTTP请求
- **原因**：响应格式不正确，Windows无法解析
- **检查**：ProbeMatch/ResolveMatch中的XML格式

### 问题2：防火墙阻止了HTTP请求
- **检查**：服务器防火墙日志
- **测试**：从客户端浏览器直接访问 `http://192.168.31.103:8080/wsd/device/metadata`

### 问题3：Windows发送了请求但路径不对
- **检查**：抓包中HTTP请求的实际路径
- **可能**：Windows期望不同的路径格式

