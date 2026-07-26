# VPN 共享技术方案记录

## 背景

目标：通过 Windows 11 WiFi 热点共享云舒（YunShu）零信任 VPN 连接，让连接热点的设备（iPhone、Mac）能访问企业内网资源，实现**零配置**（连上就能用）。

## 核心挑战：pigeon.sys 按进程拦截

云舒 VPN 的 WFP 驱动 `pigeon.sys`（v1.7.0.2）按**进程身份**拦截流量：

- ✅ 用户进程（如 WiFiHotspot.exe、Edge）的出站连接 → 被拦截 → 走 VPN 隧道
- ❌ System 进程的出站连接 → 不拦截 → 直连（企业 IP 不可达）

这意味着传统的 WinNAT 转发无法工作——NAT 转发的流量归属于 System 进程，pigeon.sys 不会将其导入 VPN 隧道。

### 验证过程

| 测试 | 结果 |
|------|------|
| PowerShell 直接访问 172.16.x | ✅ 可达（powershell.exe 用户进程） |
| 通过 WinNAT 转发访问 172.16.x | ❌ 超时（System 进程被 pigeon.sys 忽略/丢弃） |
| SOCKS5 代理访问 172.16.x | ✅ 可达（WiFiHotspot.exe 用户进程） |
| HTTP 代理访问 172.16.x | ✅ 可达（WiFiHotspot.exe 用户进程） |

**结论**：必须让转发流量归属 WiFiHotspot.exe 进程，才能被 pigeon.sys 导入 VPN 隧道。

---

## 方案探索

### 方案 1：手动代理配置

**原理**：客户端手动设置 HTTP 代理为 192.168.137.1:8080，浏览器通过代理访问企业内网。

```
浏览器 → HTTP Proxy (192.168.137.1:8080) → WiFiHotspot.exe → pigeon.sys → VPN → 企业内网
```

**结果**：✅ **可行**。Mac 和 iPhone 手动配置代理后均可正常访问。

**问题**：需要用户在每台设备上手动配置，不是零配置。

---

### 方案 2：DNS 代理（port 53）

**原理**：DHCP 分配 DNS 服务器为网关 IP（192.168.137.1），客户端 DNS 查询发送到我们的 DNS 代理进程，pigeon.sys 拦截 DNS 流量导入 VPN 隧道，实现企业 DNS 解析。

**遇到的问题**：

- Windows 11 的 `Dnscache` 服务（svchost.exe）绑定了 UDP 0.0.0.0:53
- 无法停止 Dnscache 服务（Windows 11 核心服务，拒绝停止）
- 我们的 DNS 代理无法绑定 port 53 → 客户端 DNS 查询不经过我们

**初步结论**：❌ 失败。port 53 被 svchost 占据。

**后续突破**（见方案 5）：发现 `SO_REUSEADDR` 可以与 svchost 共享 port 53。

---

### 方案 3：WPAD 自动代理发现

**原理**：通过 DHCP option 252 或 DNS-based WPAD 让客户端自动发现 PAC 配置文件，自动设置代理。

#### 3a. DHCP Option 252

```
DHCP ACK → option 252: http://192.168.137.1:8080/wpad.dat
```

**结果**：
- ✅ DHCP option 252 正确发送（日志确认）
- ✅ Mac 在常规 WiFi 网络上可接收 WPAD
- ❌ Mac 在 Personal Hotspot 网络上**不触发** WPAD
- ❌ iOS 不支持在热点网络上使用 WPAD

#### 3b. DNS-based WPAD

客户端查询 `wpad.local` DNS → 应返回网关 IP → 获取 PAC 文件。

**遇到的问题**：依赖 DNS 代理工作（方案 2），而 DNS 代理当时失败。

**初步结论**：❌ 依赖 DNS 代理，无法独立工作。

**后续突破**（见方案 5）：DNS 代理解决后，WPAD 也能工作。

---

### 方案 4：WinDivert 透明代理

**原理**：使用 WinDivert（用户态包拦截库）在内核层拦截热点客户端发往企业 IP 的 TCP 连接，修改目标地址为本机代理（双向 NAT），让代理进程建立到企业服务器的连接。

```
客户端 SYN → 172.16.0.105:9002
  → WinDivert 拦截，改 dst → 192.168.137.1:8080
  → ProxyServer 收到连接，查 NatTable 获取原始目标
  → WiFiHotspot.exe 连接 172.16.0.105:9002 → pigeon.sys → VPN
  → 响应包反向 NAT（改 src 为 172.16.0.105:9002）→ 客户端
```

**实现**：
- 添加了 `WindivertDotnet` v1.1.2 和 `Native.WinDivert` v2.2.2 NuGet 包
- 创建了 `TransparentProxy.cs`（双向 NAT + WinDivert 包拦截）
- 创建了 `NatTable.cs`（NAT 连接跟踪表）
- 修改了 `ProxyServer.cs`（透明代理模式）

**遇到的问题**：

| 测试 | 结果 |
|------|------|
| WinDivert 捕获物理网卡流量 | ✅ 正常 |
| WinDivert 捕获热点虚拟适配器流量 | ❌ **完全看不到** |
| WinDivert Forward 层 | ❌ 无包 |
| WinDivert Network 层（inbound） | ❌ 无包 |
| WinDivert Network 层（outbound 到 172.16.x） | ❌ 无包 |

**根因**：Windows Mobile Hotspot 的虚拟适配器**绕过 NDIS**，WinDivert（基于 NDIS 过滤驱动）无法看到其流量。

**验证**：
- `Hosted network supported: No`（Intel AX211 不支持 hosted network）
- 即使 hosted network 可用，也是 deprecated API

**结论**：❌ **根本性限制**。Windows Mobile Hotspot 虚拟适配器绕过 NDIS，WinDivert 无法拦截。

---

### 方案 5：DNS 代理 + SO_REUSEADDR（最终方案）

**突破性发现**：

```
Test 1: UDP 0.0.0.0:53 无 SO_REUSEADDR → ❌ 失败
Test 2: UDP 0.0.0.0:53 带 SO_REUSEADDR → ✅ 成功！
Test 3: UDP 192.168.137.1:53 带 SO_REUSEADDR → ✅ 成功！
Test 4: TCP 0.0.0.0:53 → ✅ 成功！（svchost 不用 TCP 53）
```

**原理**：
1. `SO_REUSEADDR` 允许与 svchost 共享 UDP port 53
2. svchost 绑定 `0.0.0.0:53`（所有接口），我们绑定 `192.168.137.1:53`（特定 IP）
3. Windows 网络栈按**最具体匹配**分发数据包
4. 目标为 192.168.137.1 的 DNS 查询 → 优先送到我们的 socket

**时序问题**：热点适配器 IP 在 tethering 启动后需要几秒才完全就绪，需要重试逻辑。

**最终架构**：

```
Mac/iPhone 连接热点
  ↓ DHCP（DNS=192.168.137.1, option 252 WPAD, option 15 domain=local）
  ↓
设备开启「自动代理」→ DNS 查询 wpad.local
  ↓
我们的 DNS 代理 (192.168.137.1:53, SO_REUSEADDR) 拦截
  → 返回 A 记录: wpad.local → 192.168.137.1
  ↓
设备请求 http://192.168.137.1:80/wpad.dat
  ↓
ProxyServer (port 80) 返回 PAC 文件
  → PAC: 企业 IP 段走 PROXY 192.168.137.1:8080
  ↓
浏览器自动配置代理
  ↓
访问 http://172.16.6.114:3000/
  → ProxyServer (port 8080) → CONNECT/GET → WiFiHotspot.exe → pigeon.sys → VPN → ✅
```

**结果**：✅ **零配置成功！** Mac 和 iPhone 开启「自动代理」后均可直接访问企业内网。

---

## 额外修复

### 双重 Host 头问题

代理转发 HTTP 请求时，同时发送了：
1. 自己构造的 `Host: 172.16.6.114:3000`
2. 浏览器原始请求中的 `Host: 172.16.6.114:3000`

服务器收到两个 Host 头 → 返回 400 Bad Request。

**修复**：跳过浏览器原始请求中的 Host 头（类似已跳过的 Proxy-Connection）。

### HTTP 版本升级

从 HTTP/1.0 升级为 HTTP/1.1，并在 Host 头中包含非标准端口号（如 `:3000`），提高与目标服务器的兼容性。

---

## 客户端配置

### Mac
系统设置 → 网络 → Wi-Fi → 详细信息 → 代理 → 勾选「自动代理发现」

### iPhone
设置 → Wi-Fi → 点击当前网络 ⓘ → 配置代理 → 自动

---

## 技术限制

| 限制 | 原因 |
|------|------|
| WinDivert 无法拦截热点流量 | Mobile Hotspot 虚拟适配器绕过 NDIS |
| Hosted Network 不可用 | Intel AX211 不支持，且 API 已 deprecated |
| DNS port 53 需 SO_REUSEADDR | Dnscache 服务无法停止（Windows 11 核心服务） |
| iOS 需手动开启「自动代理」 | iOS 不在热点网络上自动触发 WPAD |
| 适配器 IP 就绪需等待 | 热点虚拟适配器启动后需 ~3 秒 IP 才可用于绑定 |

---

## 关键文件

| 文件 | 功能 |
|------|------|
| `Proxy/DnsProxy.cs` | DNS 代理（SO_REUSEADDR, WPAD 拦截, UDP+TCP） |
| `Proxy/ProxyServer.cs` | HTTP 代理 + PAC 文件 + 设置向导 |
| `Proxy/Socks5Proxy.cs` | SOCKS5 代理 |
| `Proxy/TransparentProxy.cs` | WinDivert 透明代理（当前无效，保留备用） |
| `Proxy/NatTable.cs` | NAT 连接跟踪表 |
| `Dhcp/DhcpServer.cs` | DHCP 服务器（option 252 WPAD, option 15 域名） |
| `Orchestration/HotspotOrchestrator.cs` | 启动编排（顺序启动所有组件） |
