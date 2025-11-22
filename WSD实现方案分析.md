# WSD（Web Services for Devices）实现方案分析

## 一、WSD协议概述

WSD是Microsoft开发的协议，用于Windows客户端自动发现网络设备（如打印机）。它主要由以下几个核心组件组成：

### 1. WS-Discovery（设备发现协议）
- **传输协议**：SOAP over UDP 多播
- **多播地址**：239.255.255.250:3702（IPv4）
- **功能**：设备在网络上广播自己的存在，响应客户端的发现请求

### 2. WS-MetadataExchange（元数据交换）
- **传输协议**：SOAP over HTTP
- **功能**：客户端请求设备描述文档（XML格式），获取设备的详细信息和端点

### 3. WS-Print（打印服务）- 可选
- **传输协议**：SOAP over HTTP
- **功能**：定义打印服务接口，或者可以指向IPP端点

## 二、实现可行性分析

### ✅ 优势（我们已经具备的基础）

1. **UDP多播经验**
   - 已有`NativeMdnsPublisher`实现，熟悉UDP多播编程
   - 可以复用类似的多播监听和发送机制

2. **HTTP服务器**
   - 已有`HttpListener`处理HTTP请求
   - 可以添加新的HTTP端点来处理WS-MetadataExchange请求

3. **XML处理能力**
   - .NET Framework 4.6.2内置`System.Xml`命名空间
   - 可以生成和解析SOAP消息

4. **设备信息**
   - 已有打印机信息（名称、队列等）
   - 已有IP地址和端口信息

### ⚠️ 挑战和复杂度

1. **SOAP协议实现**
   - 需要构建符合WS-Discovery规范的SOAP消息
   - 需要处理SOAP envelope、header、body结构
   - 需要处理命名空间、XML格式等

2. **WS-Discovery消息类型**
   - Hello消息（设备上线公告）
   - Probe消息（客户端查询）
   - ProbeMatch响应
   - Resolve消息（客户端解析）
   - ResolveMatch响应
   - Bye消息（设备下线）

3. **设备描述文档（Metadata）**
   - 需要生成符合WSD规范的XML文档
   - 包含设备类型、端点信息、能力描述等
   - 可以指向现有的IPP端点

4. **协议兼容性**
   - 需要符合WS-Discovery 1.0或1.1规范
   - Windows客户端对格式要求严格
   - 消息格式错误可能导致客户端忽略设备

## 三、实现方案（简化版）

### 方案A：最小化实现（推荐）

**只实现WS-Discovery + MetadataExchange，打印指向IPP**

#### 1. WS-Discovery服务（UDP 3702端口）

```csharp
// 伪代码示例
class WsdDiscoveryService
{
    private UdpClient _udpClient;
    private const int WsdPort = 3702;
    private static readonly IPAddress WsdMulticastAddress = IPAddress.Parse("239.255.255.250");
    
    // 监听Probe请求
    void ListenForProbe()
    {
        // 接收UDP多播消息
        // 解析SOAP消息
        // 如果是Probe请求，发送ProbeMatch响应
    }
    
    // 发送ProbeMatch响应
    void SendProbeMatch(string clientEndpoint, string probeMessageId)
    {
        // 构建SOAP ProbeMatch消息
        // 包含设备地址、类型等信息
        // 发送到客户端
    }
}
```

#### 2. MetadataExchange端点（HTTP）

```csharp
// 在现有的HttpListener中添加新的路由
// GET /wsd/device/metadata
// 返回设备描述XML文档，指向IPP端点
```

#### 3. 设备描述XML结构（简化）

```xml
<wsdp:Device>
  <wsdp:FriendlyName>Pantum M6200W series</wsdp:FriendlyName>
  <wsdp:Manufacturer>Pantum</wsdp:Manufacturer>
  <wsdp:ModelName>M6200W series</wsdp:ModelName>
  <wsdp:PrintService>
    <wsdp:EndpointReference>
      <wsa:Address>http://192.168.31.103:631/printers/queue</wsa:Address>
    </wsdp:EndpointReference>
    <wsdp:DeviceType>Printer</wsdp:DeviceType>
    <!-- 指向IPP端点 -->
    <wsdp:EndpointReference>
      <wsa:Address>http://192.168.31.103:631/printers/queue</wsa:Address>
      <wsa:MetadataVersion>1</wsa:MetadataVersion>
    </wsdp:EndpointReference>
  </wsdp:PrintService>
</wsdp:Device>
```

### 方案B：完整实现（复杂）

**实现完整的WS-Print服务**
- 需要实现SOAP打印服务接口
- 处理打印作业请求
- 与IPP服务集成
- **复杂度高，工作量大**

## 四、技术实现细节

### 1. SOAP消息结构

WS-Discovery消息示例（ProbeMatch响应）：

```xml
<soap:Envelope>
  <soap:Header>
    <wsa:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:To>
    <wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/ProbeMatches</wsa:Action>
    <wsa:MessageID>uuid:...</wsa:MessageID>
    <wsa:RelatesTo>Probe消息的MessageID</wsa:RelatesTo>
  </soap:Header>
  <soap:Body>
    <wsd:ProbeMatches>
      <wsd:ProbeMatch>
        <wsa:EndpointReference>
          <wsa:Address>uuid:设备UUID</wsa:Address>
        </wsa:EndpointReference>
        <wsd:Types>prn:PrintDeviceType</wsd:Types>
        <wsd:Scopes>...</wsd:Scopes>
        <wsd:XAddrs>http://192.168.31.103:631</wsd:XAddrs>
        <wsd:MetadataVersion>1</wsd:MetadataVersion>
      </wsd:ProbeMatch>
    </wsd:ProbeMatches>
  </soap:Body>
</soap:Envelope>
```

### 2. 需要的XML命名空间

```csharp
const string NamespaceSoap = "http://www.w3.org/2003/05/soap-envelope";
const string NamespaceWsa = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
const string NamespaceWsd = "http://schemas.xmlsoap.org/ws/2005/04/discovery";
const string NamespaceWsdp = "http://schemas.xmlsoap.org/ws/2006/02/devprof";
const string NamespacePrint = "http://schemas.microsoft.com/windows/2006/08/wdp/print";
```

### 3. UDP多播实现（类似mDNS）

```csharp
// 绑定到3702端口
_udpClient = new UdpClient(3702);
_udpClient.JoinMulticastGroup(IPAddress.Parse("239.255.255.250"));

// 监听Probe请求
while (!cancelled)
{
    var result = await _udpClient.ReceiveAsync();
    var soapMessage = Encoding.UTF8.GetString(result.Buffer);
    
    // 解析SOAP，判断消息类型
    if (IsProbeMessage(soapMessage))
    {
        // 构建ProbeMatch响应
        var probeMatch = BuildProbeMatchResponse(soapMessage);
        // 发送到客户端地址
        await _udpClient.SendAsync(probeMatchBytes, probeMatchBytes.Length, result.RemoteEndPoint);
    }
}
```

### 4. HTTP Metadata端点

在现有的`HttpListener`中添加路由处理：

```csharp
// 在HandleRequestAsync中添加
if (request.Url.AbsolutePath.StartsWith("/wsd/"))
{
    await HandleWsdMetadataExchange(request, response);
    return;
}
```

## 五、实现工作量估算

### 方案A（最小化实现）

1. **WS-Discovery服务**（UDP多播）
   - 监听Probe请求：~200行代码
   - 解析SOAP消息：~150行代码
   - 生成ProbeMatch响应：~200行代码
   - 发送Hello/Bye消息：~100行代码
   - **小计：~650行代码**

2. **MetadataExchange端点**（HTTP）
   - XML生成：~200行代码
   - HTTP路由处理：~50行代码
   - **小计：~250行代码**

3. **测试和调试**
   - SOAP消息格式调试：~2-3天
   - Windows客户端测试：~1-2天

**总工作量：约900行代码 + 3-5天测试调试**

### 方案B（完整实现）

工作量是方案A的3-5倍，不推荐。

## 六、实现建议

### 推荐方案：方案A（最小化实现）

**理由：**
1. 工作量相对可控
2. 可以复用现有的IPP服务
3. 不需要重新实现打印逻辑
4. Windows客户端会自动发现设备并指向IPP端点

### 实现步骤建议

1. **第一阶段：WS-Discovery基础**
   - 实现UDP多播监听
   - 实现SOAP消息解析（只处理Probe）
   - 实现ProbeMatch响应生成
   - 测试能否被Windows发现

2. **第二阶段：MetadataExchange**
   - 实现HTTP端点
   - 生成设备描述XML
   - 指向IPP端点
   - 测试Windows能否获取设备信息

3. **第三阶段：完善和优化**
   - 添加Hello/Bye消息
   - 处理Resolve消息
   - 错误处理和日志
   - 性能优化

### 关键技术难点

1. **SOAP消息格式**
   - 命名空间必须正确
   - XML格式必须严格符合规范
   - Windows客户端对格式要求非常严格

2. **UUID生成**
   - 设备需要稳定的UUID
   - 可以基于打印机名称生成（类似mDNS）

3. **防火墙规则**
   - 需要添加UDP 3702端口规则
   - 类似现有的mDNS防火墙管理

4. **Windows兼容性**
   - 不同Windows版本的WSD实现可能略有差异
   - 需要测试Windows 7/10/11的兼容性

## 七、替代方案

### 方案C：使用第三方库

可以考虑使用开源的WSD实现库（如果有），但需要评估：
- 库的稳定性和维护状态
- .NET Framework 4.6.2兼容性
- 许可证兼容性

### 方案D：混合方案

同时保留mDNS和WSD：
- mDNS：支持macOS/iOS/Linux客户端
- WSD：支持Windows客户端自动发现

## 八、风险评估

### 低风险项
- UDP多播实现（已有mDNS经验）
- HTTP端点添加（已有HttpListener）

### 中风险项
- SOAP消息格式正确性（需要仔细测试）
- Windows客户端兼容性（可能需要调试）

### 高风险项
- 完整的WS-Print实现（工作量大，不推荐）

## 九、结论和建议

### 结论

**WSD实现是可行的**，但有一定复杂度。推荐采用**方案A（最小化实现）**，只实现WS-Discovery + MetadataExchange，打印功能继续使用IPP。

### 建议

1. **先验证需求**：确认Windows客户端的"添加设备"功能对用户的重要性
2. **分阶段实现**：按照上述三个阶段逐步实现和测试
3. **充分测试**：在不同Windows版本上测试兼容性
4. **保留mDNS**：WSD和mDNS可以共存，支持不同平台的客户端

### 下一步行动

如果决定实现，建议：
1. 创建`IppServer.Host/Discovery/WsdDiscoveryService.cs`
2. 创建`IppServer.Host/Discovery/WsdMetadataExchange.cs`
3. 在`IppServerHost.cs`中集成WSD服务
4. 添加防火墙规则管理（UDP 3702端口）

