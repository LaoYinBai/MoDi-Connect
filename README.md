# 墨堤互联 · MoDi Connect
[English](README_EN.md) | 简体中文
> **跨设备音频互联协议与双端应用** —— 让手机与电脑之间的声音，流动得更自然。

[![License](https://img.shields.io/badge/License-GPL--3.0--or--later-blue)](LICENSE)
[![Protocol](https://img.shields.io/badge/Protocol-0.1.1-orange)](https://github.com/LaoYinBai/MoDi-Connect-Protocol)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Android-green)]()
[![网站](https://img.shields.io/badge/Website-modiconnect.cn-8a2be2)](https://modiconnect.cn)

**[官网](https://modiconnect.cn)** · **[下载](https://github.com/LaoYinBai/MoDi-Connect/releases)** · **[协议规范](https://github.com/LaoYinBai/MoDi-Connect-Protocol)**

墨堤互联是一款开源的跨设备音频互联软件：把手机里的系统声音、麦克风声音，通过**家庭网络 / Wi-Fi Direct / 蓝牙 / USB** 任意一种链路，实时传到电脑上播放，或送入虚拟麦克风供任意软件使用。

---

## ✨ 功能特性

- **四条互联链路**
  - **在家**：局域网 mDNS 自动发现电脑，即开即用
  - **万能**：扫码配对（Wi-Fi Direct），无路由器也能直连
  - **蓝牙 / USB**：经典硬件链路，覆盖无网络场景
- **四种采集路线**
  - 系统音频 → 电脑扬声器
  - 系统音频 + 麦克风混音 → 电脑扬声器
  - 手机麦克风 → 电脑虚拟麦克风（游戏/会议/直播连麦）
  - 系统音频 → 电脑虚拟麦克风
- **低延迟音频链路**：Opus 编码 + JitterBuffer 抗抖动 + FEC 丢包恢复
- **现代水墨风 UI**：Windows / Android 统一设计语言（五字体体系、深浅双主题）
- **受控热切换**：路线或链路切换采用先停止当前资源作用域、再按新链路建链（`stop → start`）的确定性生命周期管理

## 📸 截图

| Windows · 真实应用主界面（深色） | Android · 主界面（管线选择 + 推流） |
|:---:|:---:|
| ![Windows真实UI](assets/screenshots/win-real-ui.png) | ![Android主界面](assets/screenshots/android-main.png) |

---

## 🚀 快速开始

### Windows 端

1. 从 [发布](https://github.com/LaoYinBai/MoDi-Connect/releases) 下载 `MoDi-Windows-x64-<ProductVersion>.exe`
2. 运行安装（安装包已内置 .NET 运行时，无需预装任何环境）
3. 如需要使用**虚拟麦克风**（路线 3 / 4），可单独获取并安装官方 **VB-CABLE** 驱动后在应用内选用（安装包不会擅自修改系统驱动或捆绑第三方驱动安装包）

### Android 端

**主界面**从上到下：
- **左上角**链路入口（默认"在家"）：`在家`（局域网）/ `万能`（扫码配对）/ `蓝牙` / `USB`
- **右上角**扫码按钮（万能模式专用）
- **四张管线卡**：`扬声器`（系统音频→电脑音箱）/ `混音监听`（系统+麦克风→音箱）/ `虚拟麦克风`（麦克风→电脑输入）/ `整活通道`（系统音频→电脑输入）
- **底部**：`音效` 页 / **开始推流** 大按钮 / `我的` 页

**连接步骤**：

1. 打开应用，默认在"在家"链路——自动发现局域网电脑（mDNS），点选目标电脑
2. 选择一张**管线卡**（路线）：
   - 手机声音放电脑音箱 → **扬声器**
   - 游戏/会议连麦 → **虚拟麦克风**
3. 点击底部 **开始推流**
4. 如需切换路线或链路，"开始/停止"受控生命周期会先安全收口旧链路与资源租约再启用新目标（`stop → start`）；"我的"页提供故事/赞助/技术支持/**官网**入口

**换链路**：左上角切换 `万能`（电脑端显示二维码→手机扫码配对，Wi-Fi Direct 直连）/ `蓝牙` / `USB`——推流中切换会自动先断开旧链路再连新链路。

### 常见用法

| 场景 | 链路 | 路线 |
|------|------|------|
| 把手机声音放电脑音箱 | 在家 | 路线 1（扬声器） |
| 游戏 / 会议连麦 | 万能 | 路线 3（虚拟麦克风） |
| 手机直播伴奏进电脑 | 蓝牙 | 路线 4（整活通道） |

---

## 🔧 从源码构建

### 构建前置要求

- **.NET 10 SDK**（Windows 桌面应用与全套架构/运行时单元测试）
- **JDK 17+** 与 **Android SDK**（Android 端构建与单元测试）
- **PowerShell 7 (`pwsh`)** 与 **Python 3**（Android `preBuild` 与 Windows `PrepareForBuild` 会自动执行版本注入、二进制卫生与字体锁校验）
- 如需随包带上应用私有 USB ADB 运行时，构建时传入 `-p:MoDiUsbAdbRuntimeRoot=<含 adb.exe / AdbWinApi.dll / AdbWinUsbApi.dll 目录>`（运行期仅使用应用自身目录下的 `tools/adb/adb.exe`）

### Windows

```powershell
# 运行全套 .NET 测试
dotnet test windows/MoDi.slnx -c Release

# 生成社区版自包含包
pwsh -NoProfile -File scripts/community/Build-CommunityPackage.ps1
```

### Android

```bash
cd android
./gradlew :app:assembleRelease
```

> 协议以固定版本二进制（`0.1.1`）引用并锁死 SHA-256，源码仓内 `third_party/modi-protocol/` 已附带批准二进制与许可文本；公开插件 SDK 契约（当前 `0.1.30` / ABI `1`）位于 `examples/plugins/` 与 `plugin-api.props`。

## 📁 项目结构（NextCore 2.0）

```
├── windows/                 # Windows 端（.NET 10 + Avalonia + C#）
│   ├── MoDi.App.Contracts/  # 平台无关公共插件/连接/通道契约（MoDi.Plugin.Sdk）
│   ├── MoDi.Runtime/        # 最小运行时、生命周期与受控资源作用域
│   ├── MoDi.Plugin.Hosting/ # 静态包解析、准入策略与可回收插件加载器
│   ├── MoDi.Peers|Sessions|State/ # 发现事实、会话拓扑与原子状态存储
│   ├── MoDi.Protocol.Adapter/     # 协议二进制 0.1.1 受控适配层
│   ├── MoDi.Transports.*/   # LAN / Wi-Fi Direct / Bluetooth / USB 独立链路实现
│   ├── MoDi.Plugins.Audio*/ # Opus 编码管线与 WASAPI 平台采集/播放
│   ├── MoDi.Presentation/   # 共享水墨 UI 与交互状态
│   └── MoDi.Desktop/        # 桌面组合根、宿主平台服务与程序入口
├── android/                 # Android 端（Jetpack Compose + Kotlin）
│   ├── core-contracts|core-runtime|plugin-hosting|core-peers|core-sessions|core-state/
│   ├── protocol-adapter/    # 协议二进制受控适配层
│   ├── transport-*/         # LAN / Wi-Fi Direct / Bluetooth / USB 独立链路模块
│   ├── audio-*/             # Opus 管线与 Android 采集适配
│   ├── ui-* & app/          # Compose UI 壳层与 Android 组合根
├── content/                 # 双端共享 Markdown 内容（故事/支持/赞助）
├── examples/plugins/        # 独立公开插件 SDK（0.1.30）消费样例
├── third_party/modi-protocol/  # 协议 0.1.1 锁定二进制与许可文本
└── scripts/                 # 版本、架构门禁、许可证核验与社区打包脚本
```

## 📄 许可证

- **应用**（本仓库代码）：[GPL-3.0-or-later](LICENSE)
- **MoDi Protocol 0.1.1**：专有许可。应用以二进制形式引用，使用与再分发遵循
  `Licenses/MoDi.Protocol/` 下的 `BINARY-REDISTRIBUTION-GRANT.txt` 与
  `MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0.txt`

## 🏠 社区版与官方发行版

> **重要说明：本仓库（GitHub）发布的是社区版，不包含自动更新机制。**

| | 社区版（本仓库） | 官方发行版 |
|---|---|---|
| 获取渠道 | GitHub 源码 + Releases 双包 | 官网 [modiconnect.cn](https://modiconnect.cn) |
| 源码 | ✅ 完全开放（GPL-3.0） | 与社区版同源 |
| 安装包 | ✅ Releases 提供（setup.exe / APK） | 官网提供 |
| 自动更新 | ❌ **无更新入口**（保持纯净开源） | ✅ 官方更新服务 |
| 增值服务 | — | 见官网 |

- **社区版定位**：面向开发者与爱好者，源码开放、可自由构建、可二次开发
- **官方发行版定位**：面向普通用户，提供自动更新与技术支持等增值服务
- **升级官方版**：请访问官网 [modiconnect.cn](https://modiconnect.cn) 了解详情（**收费增值服务，请以官网说明为准**）
- 两个版本功能主体一致，差异仅在自动更新与官方服务

## ⚠️ 免责声明

本软件仅用于合法、正当的设备互联场景。请勿将本软件用于任何未经授权的录音、监听或侵犯他人隐私的行为。开发者不对任何滥用行为负责。

---

**墨堤互联** —— 从一个声音桥接的想法出发，希望不同设备之间的声音，流动得更自然。
