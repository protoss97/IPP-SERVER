# IPP Server (Windows)

基于 .NET Framework 4.6.2 的 IPP 打印服务器，运行在 Windows 7/10/11，将本地 USB/本地打印机通过标准 IPP 暴露给局域网客户端，并复用 WinSpool 打印路径，确保“主机能打印=客户机能打印”。

## 功能概览

- 单端口多打印机路径：`http://<host>:8631/printers/<queue-name>`
- GUI 控制台可扫描本机打印机、选择并生成共享队列
- IPP `Print-Job` 请求 -> 解析 -> WinSpool RAW 输出，自动投递至所选本地打印机
- 基于 `HttpListener`，兼容 Win7 及以上系统；后续可扩展为 Windows 服务

## 启动

构建后运行 `IppServer.Host.exe`，将看到 Windows GUI 控制台，可在界面中：

- 输入端口或完整监听 URL（默认为 `http://+:8631/printers/`）
- 查看本机所有已安装打印机，按需添加到共享列表（每个队列对应一个具体打印机）
- 启动/停止 IPP 服务，查看当前运行状态
- “运行日志”标签实时显示请求/错误，可一键清空，方便排障
- 浏览器访问 `http://<host>:8631/printers/` 可看到共享队列、已安装打印机、客户端接入指引
- 状态页支持“一键测试打印”，会调用系统原生测试页命令验证打印链路
- 保存配置（保存在 `appsettings.json`，供日后 Web 管理复用）
- 预留 “安装/更新服务” 按钮，后续扩展为 Windows 服务部署

## 下一步

1. 丰富 IPP 操作覆盖面（如 `Validate-Job`、作业状态查询等）。
2. 增补打印作业日志、错误反馈与重试策略。
3. 扩展 GUI/Web 双端联动、实现 Windows 服务安装/托管能力。

