# WiFi Hotspot Manager

Windows 11 WiFi 热点管理工具，支持通过热点共享企业 VPN 连接，实现客户端设备**零配置**访问企业内网。

## 功能特性

- **VPN 共享** — 通过 HTTP/SOCKS5 代理将云舒等零信任 VPN 共享给热点客户端
- **WPAD 自动发现** — DNS-based WPAD + DHCP option 252，客户端开启「自动代理」即可免配置
- **自建 DHCP 服务器** — 替代 ICS 的 DHCP 分配器，支持 WPAD option 252 / 域名 option 15
- **DNS 代理** — SO_REUSEADDR 共享 port 53，拦截 WPAD DNS 查询，转发企业 DNS 到 VPN
- **HTTP/HTTPS/SOCKS5 代理** — 代理连接从用户进程发出，pigeon.sys 识别后导入 VPN 隧道
- **设置向导** — 内置配置页面（port 80），引导客户端设置代理
- **WinRT 热点管理** — 使用 Windows 原生 API 管理 WiFi 热点
- **WPF 暗色主题 UI** — 现代界面，实时显示连接设备和日志

## 工作原理

### 问题：pigeon.sys 按进程拦截

云舒 VPN 的 WFP 驱动 `pigeon.sys` 按进程身份拦截流量——用户进程的出站连接走 VPN 隧道，System 进程的流量被忽略。WinNAT 转发的热点流量归属 System 进程，因此无法到达企业内网。

### 解决：用户进程代理 + WPAD 零配置

```
Mac/iPhone 连接热点
  │
  ├─ DHCP: DNS=192.168.137.1, option 252 (WPAD URL), option 15 (domain=local)
  │
  ├─ 设备开启「自动代理」→ DNS 查询 wpad.local
  │   └─ DnsProxy (port 53, SO_REUSEADDR) → 返回 192.168.137.1
  │
  ├─ 设备请求 http://192.168.137.1:80/wpad.dat
  │   └─ ProxyServer (port 80) → 返回 PAC 文件
  │       └─ PAC: 企业 IP 段 → PROXY 192.168.137.1:8080
  │
  └─ 浏览器自动使用代理访问企业内网
      └─ ProxyServer → WiFiHotspot.exe 进程 → pigeon.sys → VPN 隧道 → ✅
```

## 客户端配置

### Mac
系统设置 → 网络 → Wi-Fi → 详细信息 → 代理 → 勾选「自动代理发现」

### iPhone
设置 → Wi-Fi → 点击当前网络 ⓘ → 配置代理 → 自动

## 架构

```
企业LAN ← 以太网卡 ← [PC: IP转发 + NAT + DHCP + DNS代理 + HTTP代理] ← WiFi热点 ← 客户端
```

### 核心组件

| 组件 | 说明 |
|------|------|
| `WinRtHotspotManager` | 封装 WinRT NetworkOperatorTetheringManager API |
| `DhcpServer` | 自建 DHCP 服务器，支持 WPAD option 252 / domain option 15 |
| `DnsProxy` | DNS 代理，SO_REUSEADDR 共享 port 53，拦截 WPAD 查询 |
| `ProxyServer` | HTTP/HTTPS 代理 + PAC 文件服务 + 设置向导（port 80 + 8080） |
| `Socks5Proxy` | SOCKS5 代理（port 1080） |
| `WinNatManager` | 通过 PowerShell 配置 WinNAT |
| `RoutingManager` | 注册表 + netsh 启用 IP 转发 |
| `HotspotOrchestrator` | 编排器，协调启动顺序，清理栈回滚 |

## 技术栈

- .NET 9, WPF, CommunityToolkit.Mvvm
- WinRT NetworkOperatorTetheringManager (Windows.Networking.NetworkOperators)
- Windows SDK 10.0.22621.0

## 构建

```bash
dotnet build WiFiHotspot.sln
```

## 运行

需要管理员权限（DHCP port 67、DNS port 53、注册表写入、WinNAT、防火墙规则）。

```bash
cd src\WiFiHotspot\bin\Debug\net9.0-windows10.0.22621.0
.\WiFiHotspot.exe
```

## 项目结构

```
src\
├── WiFiHotspot\              # WPF 应用
│   ├── Views\                # XAML 视图
│   ├── ViewModels\           # MVVM ViewModel
│   ├── Styles\               # 暗色主题资源
│   └── Services\             # DI 注册
│
└── WiFiHotspot.Core\         # 核心库
    ├── Hotspot\              # WinRT 热点管理
    ├── Dhcp\                 # DHCP 服务器实现
    ├── Proxy\                # 代理（DNS, HTTP, SOCKS5, 透明代理）
    ├── Nat\                  # NAT/路由/防火墙
    ├── Network\              # 网络适配器枚举
    ├── Orchestration\        # 启动编排器
    ├── Diagnostics\          # 日志/诊断
    └── Infrastructure\       # 进程执行工具

docs\                         # 技术文档
└── vpn-sharing-approaches.md # VPN 共享方案探索记录
```

## 技术限制

- 需要 Windows 11 (build 22621+)
- 客户端需开启「自动代理」（iOS 不在热点网络上自动触发 WPAD）
- WinDivert 透明代理不可用（Mobile Hotspot 虚拟适配器绕过 NDIS）
- DNS port 53 通过 SO_REUSEADDR 与 svchost 共享，适配器就绪需 ~3 秒

## 文档

- [VPN 共享方案探索记录](docs/vpn-sharing-approaches.md) — 所有尝试过的方案、技术细节和经验教训
