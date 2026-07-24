# WiFi Hotspot Manager

Windows 11 WiFi 热点管理工具，解决企业内网环境下 Windows 自带热点 DHCP 不工作的问题。

## 功能特性

- **自建 DHCP 服务器** — 替代 ICS 的 DHCP 分配器，确保连接设备能获得 IP
- **WinNAT 配置** — 自动配置 NAT 转发，替代不可靠的 ICS 服务
- **WinRT 热点管理** — 使用 Windows 原生 API 管理 WiFi 热点
- **WPF 暗色主题 UI** — 现代界面，实时显示连接设备和日志

## 架构

```
企业LAN <-- 以太网卡 --> [PC: IP转发 + NAT + 自建DHCP] <-- WiFi热点 --> 客户端设备
```

### 核心组件

| 组件 | 说明 |
|------|------|
| `WinRtHotspotManager` | 封装 WinRT NetworkOperatorTetheringManager API |
| `DhcpServer` | 自建 DHCP 服务器，实现 DISCOVER→OFFER→REQUEST→ACK |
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

需要管理员权限（用于 DHCP UDP 67 端口、注册表写入、WinNAT 配置、防火墙规则）。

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
    ├── Nat\                  # NAT/路由/防火墙
    ├── Network\              # 网络适配器枚举
    ├── Orchestration\        # 启动编排器
    ├── Diagnostics\          # 日志/诊断
    └── Infrastructure\       # 进程执行工具
```

## 限制

- 需要 Windows 11 (build 22621+)
- 需要 WiFi 网卡支持承载网络
- 企业网络策略可能阻止共享（本工具解决 DHCP 问题，但 MAC 绑定等限制需 IT 侧配合）
