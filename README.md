<div align="center">

<img src="assets/app-icon-1024.png" alt="MoDi Logo" width="88" height="88" />

# 墨堤 · MoDi

**去中心化、本地优先（Local-First）、零云端中转的跨生态设备协同与通信底座**

[简体中文](README.md) · [English](README_EN.md) · [社区文档](https://github.com/LaoYinBai/MoDi-Docs-Community) · [移植指南](https://github.com/LaoYinBai/MoDi-Docs-Community/tree/main/porting) · [安全策略](SECURITY.md) · [Releases](https://github.com/LaoYinBai/MoDi-Connect/releases)

[![License](https://img.shields.io/badge/License-GPL--3.0--or--later-2563eb?style=flat-square)](LICENSE)
[![Architecture](https://img.shields.io/badge/Architecture-NextCore%202.0-0f172a?style=flat-square)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/architecture/ARCHITECTURE.md)
[![Plugin SDK](https://img.shields.io/badge/Plugin%20SDK-0.1.30%20Preview-0d9488?style=flat-square)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/plugins/README.md)
[![Protocol](https://img.shields.io/badge/Protocol-0.1.1%20Pinned%20%7C%200.2.0%20Ready-d97706?style=flat-square)](third_party/modi-protocol/protocol-artifacts.v1.json)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20%7C%20Android-16a34a?style=flat-square)](#跨端平台矩阵)

</div>

---

## 概览与版本口径

**墨堤（MoDi）** 是一个本地优先的跨设备协同与通信平台。每台设备运行独立的本地微内核实例，无需依赖中心云端服务器中转，即可在局域网、点对点直连及近场硬件链路上建立受控会话与业务数据通道（当前内置默认业务为低延迟跨端音频管线）。

- **主线架构与版本定位**：当前 `main` 分支已完成 **NextCore 2.0** 微内核架构切换，面向 **墨堤 1.1.0（MoDi 1.1.0）** 演进。当前提交为源码与文档基线存档，1.1.0 正式安装包将另行打包发布；仓库唯一版本源为根目录 [`version.json`](version.json)。
- **与 `1.0.8` 断代说明**：`NextCore 2.0 / 1.1.0` 与旧版 `1.0.8` 单体架构**断代不迁移**旧配对与状态数据。首次启动若检测到残留旧状态或半初始化目录，双端状态存储会自动隔离归档（`nextcore2.abandoned-*`）并干净重建，不引发启动崩溃。
- **界面现状**：当前客户端 UI 已排期重构，本仓库暂不展示旧版界面截图。

---

## 跨端平台矩阵

本仓库采用**按平台顶层平铺的跨端 Monorepo 结构**，各端共享根目录 `third_party/modi-protocol/`、`scripts/` 架构与连通性测试向量及 `version.json`。

| 顶层目录 | 目标平台 | 技术栈 | 当前状态 | 社区移植参考 |
| :--- | :--- | :--- | :--- | :--- |
| `windows/` | Windows x64 桌面端 | C# / .NET 10 / Avalonia 12 | 官方主线维护（完整单测与架构门禁） | [桌面端移植参考（macOS / Linux）](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/porting/DESKTOP-PORTING.md) |
| `android/` | Android 10+ 移动端（API 29–36） | Kotlin 2.1 / Jetpack Compose / Gradle | 官方主线维护（完整单测与构建门禁） | [移动端移植参考（iOS / HarmonyOS）](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/porting/MOBILE-PORTING.md) |
| `harmonyos/` | HarmonyOS（鸿蒙） | ArkTS / N-API | 架构预留位（社区外部移植入口） | [移动端移植参考（iOS / HarmonyOS）](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/porting/MOBILE-PORTING.md) |

---

## 架构设计：双核边界与 NextCore 2.0 微内核

```mermaid
flowchart TD
    UI["UI Shell（Avalonia / Jetpack Compose）"] --> Contracts["Contracts（Peer / Session / Channel / Plugin SDK 0.1.30）"]
    Contracts --> Runtime["NextCore 2.0 Minimal Runtime（生命周期 · 资源作用域 · 服务租约）"]
    Runtime --> Business["Business & CoreService Plugins（内置音频管线 / 外部插件）"]
    Runtime --> Adapter["Protocol Adapter（封装 third_party/modi-protocol Sans-I/O 二进制）"]
    Adapter --> LAN["LAN（mDNS / TCP·UDP）"]
    Adapter --> P2P["Wi-Fi Direct（P2P）"]
    Adapter --> BT["Bluetooth（RFCOMM）"]
    Adapter --> USB["USB（应用私有 ADB / Loopback）"]
```

### 1. Sans-I/O 协议二进制边界（`third_party/modi-protocol/`）
- 应用仓不耦合协议核心源码，仅在 `third_party/modi-protocol/` 锁定经校验的预编译 Sans-I/O 协议制品（含许可证与哈希清单 [`protocol-artifacts.v1.json`](third_party/modi-protocol/protocol-artifacts.v1.json)）。
- 当前公开仓内嵌批准二进制基线为 **MoDi Protocol `0.1.1`**；双端 `Protocol.Adapter` 已同步就绪 **MoDi Protocol `0.2.0`** 候选协议适配与集成测试边界（公开构建默认锁定批准制品，并由构建门禁阻断未批准候选制品对外发布）。
- **发现 ≠ 信任**：设备发现无侵入自动进行，主动建链与鉴权严格依赖用户明确授权。
- **四链路正交隔离**：`LAN`、`Wi-Fi Direct`、`Bluetooth`、`USB` 四个传输域禁止相互引用（由 `MoDi.Architecture.Tests` 与 `scripts/architecture/nextcore2-boundaries.json` 强制校验）；链路切换采用严格限定资源所有权的确定性 **`stop → start`** 语义。

### 2. NextCore 2.0 插件化宿主（`Plugin SDK 0.1.30` Preview）
- **最小运行时职责**：集中管理插件生命周期、子作用域确定性资源释放（`IResourceScope`）、带租约的受控服务总线（`IServicePublisher` / `IServiceResolver`）与原子状态存储。
- **插件角色体系**：当前启用 `Business`、`Transport`、`CoreService`、`Ui` 四类核心角色，并在 `Plugin SDK 0.1.30`（[`plugin-api.props`](plugin-api.props)）中为后续演进预留 `DataPipeline`、`Policy`、`ExternalBridge` 三个默认 fail-closed 占位枚举。
- **双端类加载隔离**：
  - **Windows**：外部托管插件加载于独立可回收 `AssemblyLoadContext`，热停用卸载后释放宿主强引用，支持物理 GC 回收。
  - **Android**：外部 `android-dex` 插件经静态清单/SHA-256 核验后加载于独立 `ClassLoader`（禁止携带原生 `.so` 与重复 SDK 类）。
- **本地样例入口**：可编译、可离线打包的 `local` / `provider` / `peer` 三类插件样例见 [`examples/plugins/README.md`](examples/plugins/README.md)；正式社区插件生态稳定 API 规划说明见 [社区文档 `plugins/README.md`](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/plugins/README.md)。

---

## 仓库目录结构

```text
.
├── windows/                 # Windows 端（.NET 10 解决方案、微内核、四链路、Avalonia UI 与架构测试）
├── android/                 # Android 端（Gradle 多模块、微内核、四链路、Compose UI 与单测）
├── third_party/
│   └── modi-protocol/       # 批准再分发的预编译协议二进制、校验清单与法律例外条款
├── examples/plugins/        # 双端插件 SDK 0.1.30 本地样例（local / provider / peer）
├── scripts/                 # 版本管理、纯社区打包、许可证/二进制卫生/架构向量/负向痕迹门禁
├── content/ & assets/       # 双端共享内容资源与五字体锁定资产
├── version.json             # 唯一产品版本与 Build 源（schemaVersion: 2）
├── plugin-api.props         # 双端共享 Plugin SDK 版本与 ABI Epoch 源
├── license-map.v1.json      # 全仓库文件级 SPDX 许可证映射锁
├── SECURITY.md              # 漏洞私密披露流程与插件安全边界声明
└── THIRD-PARTY-NOTICES.md   # 全量第三方组件与字体许可汇总
```

---

## 环境前置与构建验证

### 环境前置
| 工具 | 最低版本 | 用途 |
| :--- | :--- | :--- |
| **.NET SDK** | `10.0` | Windows 端编译、单测、架构门禁与自包含发布 |
| **JDK** | `17` | Android Gradle 构建与 JVM 单元测试 |
| **PowerShell** | `7.0+`（`pwsh`） | 仓库门禁校验、版本脚本与纯社区打包脚本 |
| **Python** | `3.10+` | 字体制品完整性校验（`scripts/fonts/verify_fonts.py`） |

### 1. 双端编译与测试

```powershell
# Windows：Release 编译（告警视为错误）与全量单元测试（含 MoDi.Architecture.Tests）
dotnet build windows/MoDi.slnx -c Release -warnaserror
dotnet test windows/MoDi.slnx -c Release --no-build

# Android：全模块 JVM 单测与 Debug 单元测试
./android/gradlew -p android test testDebugUnitTest
```

### 2. 纯社区版自包含打包（脱离任何私有仓库）

```powershell
# 生成 Windows x64 社区版自包含目录与 release-manifest.json
# 若需启用应用私有 USB ADB 通道，可额外传入 -AdbRuntimeRoot <含 adb.exe 的 platform-tools 目录>
pwsh -NoProfile -File scripts/community/Build-CommunityPackage.ps1 -OutputRoot artifacts/community-package

# 生成 Android 社区版 Release APK（未配置 keystore.properties 时产出未签名包）
./android/gradlew -p android :app:assembleRelease
```

### 3. 仓库架构、许可证与卫生门禁

```powershell
# 1. 校验唯一版本源格式
pwsh -NoProfile -File scripts/version.ps1 show

# 2. 校验批准协议二进制哈希与法律文件完整性
pwsh -NoProfile -File scripts/protocol/Verify-ProtocolArtifacts.ps1

# 3. 校验仓库二进制卫生（拦截误提交大文件与发版整包）
pwsh -NoProfile -File scripts/repository/Test-RepositoryBinaryHygiene.ps1

# 4. 校验全仓库文件级 SPDX 许可证映射（要求 0 未映射）
pwsh -NoProfile -File scripts/license/Verify-RepositoryLicenses.ps1

# 5. 校验双端跨平台连通性模型共享向量一致性
pwsh -NoProfile -File scripts/architecture/Test-ConnectivityModelVectors.ps1

# 6. 社区版产物负向痕迹扫描（验证 0 违规）
pwsh -NoProfile -File scripts/repository/Test-CommunityNegativeTraces.ps1
```

---

## 安全与许可证

- **安全边界与漏洞披露**：请参阅 [`SECURITY.md`](SECURITY.md)。请勿在公开 Issue 中披露安全漏洞；同进程 `AssemblyLoadContext` / `ClassLoader` 隔离与静态风险审查用于生命周期与故障边界管理，**不构成针对恶意原生代码的操作系统级安全沙箱**。
- **开源许可与第三方声明**：
  - 应用源码遵循 [`LICENSE`](LICENSE)（**GNU General Public License v3.0 or later**）。
  - 预编译协议二进制分发与链接例外见 [`third_party/modi-protocol/MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0.txt`](third_party/modi-protocol/MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0.txt) 及同目录法律文件。
  - 全量第三方依赖、字体与随包工具许可汇总见 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)。
