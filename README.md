# IPP Server (Windows)

[![.NET Framework](https://img.shields.io/badge/.NET%20Framework-4.6.2-blue.svg)](https://www.microsoft.com/net/download/dotnet-framework)
[![Platform](https://img.shields.io/badge/Platform-Windows%207%2F10%2F11-lightgrey.svg)](https://www.microsoft.com/windows)
[![License](https://img.shields.io/badge/License-Proprietary-red.svg)](LICENSE)

基于 .NET Framework 4.6.2 开发的企业级 IPP（Internet Printing Protocol）打印服务器，运行于 Windows 7/10/11 系统。将本地 USB/网络打印机通过标准 IPP 协议暴露给局域网客户端，实现跨平台网络打印共享功能。采用 WinSpool API 进行打印输出，确保"主机能打印=客户机能打印"的可靠性。

---

## 📋 目录

- [核心特性](#核心特性)
- [系统要求](#系统要求)
- [快速开始](#快速开始)
- [功能详解](#功能详解)
- [配置说明](#配置说明)
- [使用指南](#使用指南)
- [技术架构](#技术架构)
- [常见问题](#常见问题)

---

## ✨ 核心特性

### 🖨️ IPP 打印服务
- **标准 IPP 协议支持**：完整实现 IPP/1.1 协议规范
- **单端口多队列**：`http://<host>:8631/printers/<queue-name>` 路径模式
- **自动格式转换**：IPP `Print-Job` 请求自动解析并转换为 WinSpool RAW 输出
- **作业管理**：支持作业状态查询、重打、删除等操作
- **兼容性保证**：复用 Windows 原生打印路径，确保打印质量与本地打印一致

### 🎛️ 双界面管理
- **GUI 控制台**：Windows Forms 图形界面，提供直观的配置和管理功能
- **Web 管理界面**：基于 Web 的专业管理平台，支持远程访问和监控
- **实时同步**：GUI 和 WebUI 配置双向实时同步，无需重启服务

### 🔍 服务发现
- **mDNS/Bonjour 支持**：自动发现服务，客户端可自动发现局域网内的打印机
- **原生 mDNS 协议**：Windows 10/11 内置支持，无需额外安装
- **Bonjour 兼容**：Windows 7 用户可安装 Apple Bonjour 服务获得更好兼容性

### 🔌 TCP 9100 打印服务
- **RAW 端口打印**：支持传统 TCP 9100/9101/9102 等端口打印
- **多端口管理**：可同时配置多个 TCP 打印任务
- **自动启动**：支持随 IPP 服务自动启动
- **打印模式**：支持自动、RAW、XPS 三种打印模式

### 🔒 安全与网络
- **防火墙自动管理**：自动添加/删除 Windows 防火墙规则
- **管理员权限检测**：智能检测并提示管理员权限要求
- **多网卡支持**：支持指定监听网卡或监听所有网卡（0.0.0.0）

### 📊 监控与日志
- **实时日志**：GUI 和 WebUI 实时显示运行日志
- **作业历史**：记录所有打印作业，支持查看、重打、删除
- **状态监控**：实时显示服务状态、打印机状态、作业队列状态

---

## 💻 系统要求

- **操作系统**：Windows 7 SP1 / Windows 8.1 / Windows 10 / Windows 11
- **.NET Framework**：4.6.2 或更高版本
- **权限要求**：防火墙管理需要管理员权限
- **网络环境**：局域网环境，支持 TCP/IP 通信

---

## 🚀 快速开始

### 1. 编译项目

```powershell
# 克隆或下载项目
cd ipp-server

# 编译 Release 版本
dotnet build -c Release
```

### 2. 运行程序

```powershell
# 以管理员身份运行（推荐，用于自动管理防火墙）
.\IppServer.Host\bin\Release\net462\IppServer.Host.exe
```

### 3. 配置打印机

1. 启动程序后，在 GUI 界面中：
   - 选择要共享的打印机
   - 输入队列名称
   - 点击"添加"添加到共享列表
2. 点击"启动服务"按钮启动 IPP 服务

### 4. 访问管理界面

- **状态页面**：`http://<服务器IP>:8631/printers/`
- **Web 管理界面**：`http://<服务器IP>:8631/<路径>/admin`

---

## 📖 功能详解

### GUI 控制台功能

#### IPP 打印服务
- **打印机扫描**：自动扫描本机已安装的物理打印机（自动过滤虚拟打印机）
- **共享队列管理**：添加、删除、修改共享队列
- **服务控制**：启动/停止 IPP 服务，查看运行状态
- **网络配置**：配置监听网卡、端口、访问路径
- **运行日志**：实时查看服务运行日志，支持清空日志

#### TCP 9100 打印服务
- **任务管理**：添加、删除、修改 TCP 打印任务
- **端口配置**：支持配置多个端口（9100, 9101, 9102 等）
- **打印模式**：选择自动、RAW 或 XPS 打印模式
- **服务控制**：独立启动/停止 TCP 服务
- **自动启动**：勾选"随 IPP 服务启动"可自动启动 TCP 服务

#### 系统设置
- **自动启动**：程序启动后自动开启服务
- **开机自启**：系统启动时自动运行程序
- **mDNS 发现**：启用/禁用 mDNS 服务发现功能

### Web 管理界面功能

#### 📊 概览页面
- 服务状态总览
- 物理打印机数量统计
- 共享队列数量统计
- 快速访问各功能模块

#### 🖨️ 打印机管理
- 查看所有已安装打印机
- 添加/删除共享队列
- 查看打印机详细信息
- 测试打印功能

#### 📄 打印队列
- 查看所有打印作业（IPP 和 TCP）
- 作业状态监控（等待、处理中、完成、错误）
- 作业重打功能（IPP 作业）
- 作业删除功能
- 作业详情查看

#### 🔌 TCP 打印服务
- TCP 任务列表管理
- 添加/编辑/删除 TCP 任务
- TCP 服务启动/停止控制
- TCP 作业查看

#### ⚙️ 系统管理
- **服务状态**：
  - IPP 服务启动/停止/重启
  - TCP 服务启动/停止
  - 服务状态实时显示
  - TCP 服务自动启动配置
- **系统参数**：
  - 监听网卡配置
  - 端口配置
  - 访问路径配置
  - 自动启动设置
  - 开机自启设置
  - mDNS 发现设置
- **运行日志**：
  - 实时日志查看
  - 日志导出功能
  - 日志清空功能

---

## ⚙️ 配置说明

### 配置文件位置

配置文件位于：`C:\ProgramData\IppServer\appsettings.json`

### 配置项说明

```json
{
  "BasePrefix": "http://+:8631/printers/",     // 监听地址和路径
  "AutoStart": false,                          // 程序启动后自动开启服务
  "RunOnBoot": false,                          // 开机自启
  "EnableMdnsDiscovery": true,                 // 启用 mDNS 发现服务
  "EnableTcp9100Service": false,               // TCP 服务随 IPP 服务启动
  "PrinterMappings": [                         // 共享队列配置
    {
      "QueueName": "队列名称",
      "PrinterName": "打印机名称"
    }
  ],
  "TcpPrinterTasks": [                         // TCP 打印任务配置
    {
      "PrinterName": "打印机名称",
      "Port": 9100,
      "PrintMode": "自动"
    }
  ]
}
```

### 路径说明

- **BasePrefix**：监听地址格式
  - `http://+:8631/printers/` - 监听所有网卡
  - `http://192.168.1.100:8631/printers/` - 监听指定网卡
- **访问路径**：`/<路径>/admin` 为 Web 管理界面路径

---

## 📚 使用指南

### 添加 IPP 打印机（Windows 客户端）

#### 方法 1：通过控制面板添加

1. 打开"控制面板" → "设备和打印机"
2. 点击"添加打印机"
3. 选择"我需要的打印机不在列表中"
4. 选择"使用 TCP/IP 地址或主机名添加打印机"
5. 输入服务器 IP 地址和端口（如：`192.168.1.100:8631`）
6. 选择"Internet Printing Protocol (IPP)"
7. 输入队列路径（如：`/printers/队列名称`）

#### 方法 2：通过命令行添加

```powershell
# 使用 PowerShell
Add-Printer -ConnectionName "http://192.168.1.100:8631/printers/队列名称"
```

```cmd
# 使用 rundll32
rundll32 printui.dll,PrintUIEntry /il /n "打印机名称" /t "打印机名称" /u "http://192.168.1.100:8631/printers/队列名称"
```

### 添加 TCP 9100 打印机

1. 打开"控制面板" → "设备和打印机"
2. 点击"添加打印机"
3. 选择"添加本地打印机"
4. 选择"创建新端口" → "Standard TCP/IP Port"
5. 输入服务器 IP 地址
6. 输入端口号（如：9100）
7. 选择打印机驱动并完成添加

### mDNS 自动发现

如果启用了 mDNS 发现服务：

1. 在客户端打开"设置" → "设备" → "打印机和扫描仪"
2. 点击"添加打印机或扫描仪"
3. 系统会自动发现局域网内的 IPP 打印机
4. 点击发现的打印机即可添加

---

## 🏗️ 技术架构

### 核心组件

- **IppServerHost**：IPP 服务主控制器，管理 HTTP 监听、请求处理、作业调度
- **IppRequestParser**：IPP 请求解析器，解析客户端发送的 IPP 协议数据
- **IppResponseWriter**：IPP 响应生成器，生成符合 IPP 规范的响应数据
- **WindowsPrinterDispatcher**：Windows 打印调度器，将打印数据发送到本地打印机
- **Tcp9100PrintServer**：TCP 9100 打印服务器，处理 RAW 端口打印请求
- **MdnsServiceDiscovery**：mDNS 服务发现管理器，实现打印机自动发现
- **AdminWebUI**：Web 管理界面，提供完整的 Web 管理功能
- **FirewallManager**：防火墙管理器，自动管理 Windows 防火墙规则

### 技术栈

- **.NET Framework 4.6.2**：确保 Windows 7 兼容性
- **HttpListener**：HTTP 服务器实现
- **WinSpool API**：Windows 打印 API
- **mDNS/Bonjour**：服务发现协议
- **Windows Forms**：GUI 界面
- **HTML/CSS/JavaScript**：Web 管理界面

### 数据流

```
客户端 IPP 请求
    ↓
HttpListener 接收
    ↓
IppRequestParser 解析
    ↓
WindowsPrinterDispatcher 转换
    ↓
WinSpool API 打印
    ↓
本地打印机输出
```

---

## 🔧 常见问题

### Q: 防火墙规则未自动添加？

**A:** 需要以管理员权限运行程序。如果未以管理员权限运行，程序会提示手动添加防火墙规则。

### Q: 客户端无法发现打印机？

**A:** 
1. 检查 mDNS 发现服务是否已启用
2. Windows 7 用户需要安装 Apple Bonjour 服务
3. 检查防火墙是否允许 UDP 5353 端口
4. 确认客户端和服务器在同一局域网

### Q: 打印作业失败？

**A:**
1. 检查目标打印机是否在线
2. 检查打印机驱动是否正常
3. 查看运行日志中的错误信息
4. 尝试在服务器本地打印测试页

### Q: Web 管理界面无法访问？

**A:**
1. 检查 IPP 服务是否已启动
2. 检查访问路径是否正确（包含路径前缀）
3. 检查防火墙是否允许访问
4. 查看运行日志中的错误信息

### Q: TCP 9100 服务无法启动？

**A:**
1. 检查端口是否被占用
2. 检查是否配置了有效的 TCP 任务
3. 检查打印机名称是否正确
4. 查看运行日志中的错误信息

---

## 📝 更新日志

### 最新版本功能

- ✅ 完整的 IPP 协议支持
- ✅ GUI 和 WebUI 双界面管理
- ✅ mDNS/Bonjour 服务发现
- ✅ TCP 9100 打印服务支持
- ✅ 防火墙自动管理
- ✅ 作业管理和重打功能
- ✅ 实时日志和监控
- ✅ 配置双向同步

---

## 📄 许可证

本项目为专有软件，版权所有。

---

## 🤝 贡献

欢迎提交 Issue 和 Pull Request。

---

## 📧 联系方式

如有问题或建议，请通过 Issue 反馈。

---

**注意**：使用本软件需要管理员权限以管理防火墙规则。建议以管理员身份运行程序以获得最佳体验。
