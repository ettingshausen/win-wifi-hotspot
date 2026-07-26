# 云枢（YunShu）Linux 客户端技术架构

> 基于 `YunShu_2.3.10.27_winning.deb` (arm64) 逆向分析

## 概述

云枢是鹰眼云（EagleCloud）开发的零信任 SASE 平台，Linux 客户端提供 VPN 隧道、DNS 分流、DLP 数据防泄漏、NAC 网络准入控制等功能。

| 属性 | 值 |
|------|------|
| 包名 | yunshu |
| 版本 | 2.3.10.27 |
| 架构 | arm64 / amd64 |
| 安装大小 | ~560 MB |
| SaaS 后端 | sp.eagleyun.cn |

## 进程架构

```
┌─────────────────────────────────────────────────────────────┐
│                    yunshu-cross (151 MB)                     │
│              Electron/Chromium GUI 主界面                    │
└──────────────────────────┬──────────────────────────────────┘
                           │ IPC
┌──────────────────────────▼──────────────────────────────────┐
│                   yunshu-daemon (8.3 MB)                     │
│                    Rust 核心守护进程                          │
│  ┌──────────┐  ┌──────────┐  ┌──────────┐  ┌────────────┐  │
│  │ VPN 管理  │  │ DNS 管理  │  │ 策略执行  │  │ DLP 编排   │  │
│  └──────────┘  └──────────┘  └──────────┘  └────────────┘  │
└──────────────────────────┬──────────────────────────────────┘
                           │ CGo FFI
┌──────────────────────────▼──────────────────────────────────┐
│                  libtunnel.so (13.3 MB)                      │
│                  Go (CGo) 隧道引擎                           │
│  ┌──────────┐  ┌──────────┐  ┌──────────┐  ┌──────────┐    │
│  │ TUN 设备  │  │ tun2socks│  │  lwIP    │  │ 代理协议  │    │
│  │ /dev/net │  │ 包→代理  │  │ 用户态栈 │  │ S5/HTTP/ │    │
│  │  /tun    │  │  转换    │  │ TCP/UDP  │  │ WS/SSH   │    │
│  └──────────┘  └──────────┘  └──────────┘  └──────────┘    │
└─────────────────────────────────────────────────────────────┘

辅助进程：
  yunshu_nac (5.1 MB, Rust)     — NAC 802.1X 网络准入
  yunshu-updater (8.0 MB, Rust) — 自动更新
  TBEngine (69 MB, Java)        — 内容扫描引擎
  screenshot_server (3 MB)      — 截屏监控
  executor (2.8 MB)             — 策略执行器
```

## 核心：流量拦截架构

### 与 Windows 的关键差异

| | Linux 云枢 | Windows 云枢 |
|---|---|---|
| **流量拦截** | TUN 设备（通用、IP 层） | pigeon.sys WFP 驱动（按进程身份） |
| **内核模块** | **无**（纯用户态） | pigeon.sys（内核驱动） |
| **DNS** | 替换 /etc/resolv.conf | HOSTS + 系统 DNS |
| **路由** | 系统路由 + fwmark | WFP 层决策 |
| **透明代理** | tun2socks（IP 层透明） | 无（按进程拦截） |

### 流量拦截流程

```
┌─────────────────────────────────────────┐
│              用户应用程序                  │
│    (浏览器, 终端, 任何网络应用)            │
└──────────────────┬──────────────────────┘
                   │
    ┌──────────────▼──────────────────────┐
    │      /etc/resolv.conf 被修改         │
    │   DNS 查询 → 10.251.1.1（本地）      │
    │   → dnsFakeResolver 处理             │
    └──────────────┬──────────────────────┘
                   │
    ┌──────────────▼──────────────────────┐
    │         TUN 设备 (tun-X)             │
    │   通过 /dev/net/tun 创建             │
    │   系统路由 + fwmark 引导流量到 TUN    │
    └──────────────┬──────────────────────┘
                   │ IP 包
    ┌──────────────▼──────────────────────┐
    │    libtunnel.so (Go/tun2socks+lwIP)  │
    │                                      │
    │  1. 从 TUN 读取 IP 包                │
    │  2. lwIP 处理 TCP/UDP/ICMP           │
    │  3. 路由决策：                        │
    │     ├─ bypass 域名 → 直连            │
    │     ├─ IA 域名 → Identity Access     │
    │     ├─ PA 域名 → Policy Access       │
    │     └─ Fake IP → 反查域名 → 代理     │
    │  4. 建立隧道连接：                    │
    │     ├─ WebSocket (wss://tunnel)      │
    │     ├─ SOCKS5 代理                   │
    │     ├─ SSH 隧道                      │
    │     └─ HTTP CONNECT                  │
    └──────────────┬──────────────────────┘
                   │
    ┌──────────────▼──────────────────────┐
    │      EagleCloud SaaS 后端            │
    │        sp.eagleyun.cn                │
    └─────────────────────────────────────┘
```

## DNS 架构

DNS 系统采用 **Fake IP** 机制实现透明域名路由：

```
应用请求 vpn.internal.company.com
  ↓
dnsFakeResolver 拦截
  ↓
返回 Fake IP: 10.251.x.x（在 IaFakeIPRange 范围内）
  ↓
应用连接 10.251.x.x → 流量进入 TUN
  ↓
tun2socks 收到包 → 反查 Fake IP → 还原为 vpn.internal.company.com
  ↓
根据域名策略选择路由 → 通过 VPN 隧道连接
```

关键配置项（从二进制提取）：
- `DnsListenAddr` — 本地 DNS 监听地址
- `IaFakeIPRange` / `PaFakeIPRange` — Fake IP CIDR 范围
- `SetLocalProxyFakeCidr` — 透明代理 Fake IP 配置
- `SetLocalProxyDnsDomains` — 走代理的域名
- `SetLocalProxyDnsBypassDomains` — 绕过代理的域名
- `BypassDns` — DNS 旁路机制

## TLS 检查（MITM）

安装自定义根证书 **BrizooRoot / TunTrust Root CA** 到：
- 系统 CA 存储 (`/usr/local/share/ca-certificates/`)
- Firefox NSS 数据库 (`cert9.db`)
- Chrome/Chromium 策略管理证书
- Thunderbird

目的：对 HTTPS 流量进行 DLP 扫描和策略执行。

## DLP 数据防泄漏

### LD_PRELOAD 文件监控

通过 `libeagleaudithook.so` 注入到目标进程：
- 文件管理器：nautilus, peony
- 文本编辑器：gedit, pluma
- 打印服务：cupsd
- Wine 应用：libwinehook

### 浏览器扩展（Chrome MV3）

- 监控所有网页 `*://*/*`
- 拦截：文件拖放、上传（`<input type="file">`）、粘贴（含 base64 图片）
- 通过 WebSocket 上报到 `127.0.0.1:50000-50010`

### 内容扫描引擎

| 组件 | 大小 | 功能 |
|------|------|------|
| TBEngine | 69 MB | 主扫描引擎 (Java) |
| ScanSdk.so | 27.9 MB | 扫描 SDK |
| CloudPivot.so | 32.2 MB | 云枢集成 |
| PaddleOCR | — | 图片文字识别 (det/rec/cls.onnx) |
| jieba | — | 中文分词 |
| xgb_clf.onnx | — | XGBoost 内容分类 |
| Poppler + CMap | — | PDF 文本提取 (CJK) |

## NAC 网络准入控制

`yunshu_nac` 通过 D-Bus 与 NetworkManager 通信：
- 802.1X WiFi 认证（`--ssid` 参数）
- 设备合规性检查
- 自动创建/激活网络连接

## 流量控制与外设封锁

- **Kylin OS netctl**：白名单控制可联网的二进制
- **udev 规则**：封锁 USB 外设
- **蓝牙封锁**：替换 obexd/bluetooth-sendto 为禁用版本
- **MTP/PTP 封锁**：替换 gvfsd-mtp/gvfsd-gphoto2
- **进程封锁**：block_process_policy 配置

## 防护机制

- 卸载需管理员验证码（15 秒内输入）
- `chattr +i` 锁定所有二进制和配置文件
- 禁用 systemd-journald-audit.socket
- GRUB 强制 `audit=1`

## systemd 服务

| 服务 | 类型 | 作用域 | 功能 |
|------|------|--------|------|
| yunshu-daemon.service | system | multi-user | 核心 VPN 守护 |
| yunshu-updater.service | system | multi-user | 自动更新 |
| yunshu-cross.service | user | graphical | Electron GUI |
| yunshu-screenshot.service | user | graphical | 截屏监控 |

## 对我们的启示

### Linux 方案的优势
- **纯用户态**：不需要内核模块，TUN 设备即可拦截所有流量
- **透明代理**：tun2socks 在 IP 层处理，应用无需任何配置
- **Fake DNS**：域名级路由，精确控制哪些流量走 VPN

### 移植到 Windows 的可行性
- Windows 有 WinTun 驱动（WireGuard 使用的 TUN 实现）
- tun2socks 是 Go 库，可编译到 Windows
- **但**：Windows 上 pigeon.sys 已按进程拦截，与 TUN 方案互补而非替代
- **结论**：当前代理 + WPAD 方案对浏览器已实现零配置，TUN 方案可作为终端零配置的后续演进方向
