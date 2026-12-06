# MoDi Connect

[English](README_EN.md) | [简体中文](README.md)

> **Cross-device audio connectivity for Windows and Android** — making audio flow more naturally between your devices.

[![License](https://img.shields.io/badge/License-GPL--3.0--or--later-blue)](LICENSE)
[![Protocol](https://img.shields.io/badge/Protocol-0.1.1-orange)](https://github.com/LaoYinBai/MoDi-Connect-Protocol)
[![Platform](https://img.shields.io/badge/Platform-Windows%20%7C%20Android-green)]()
[![网站](https://img.shields.io/badge/Website-modiconnect.cn-8a2be2)](https://modiconnect.cn)

**[网站](https://modiconnect.cn)** ·
**[Downloads](https://github.com/LaoYinBai/MoDi-Connect/releases)** ·
**[Protocol Specification](https://github.com/LaoYinBai/MoDi-Connect-Protocol)**

MoDi Connect is an open-source cross-device audio connectivity application.

It can transmit system audio or microphone audio from an Android device to a Windows PC in real time through **LAN / Wi-Fi Direct / Bluetooth / USB**.

The received audio can either be played through the PC speakers or routed into a virtual microphone for use by games, meeting apps, streaming software, and other applications.

---

## ✨ Features

- **Four connection methods**
  - **主页**: automatically discovers PCs on the local network via mDNS
  - **Direct**: pair via QR code and connect directly through Wi-Fi Direct, with no router required
  - **Bluetooth / USB**: traditional hardware links for environments without an available network

- **Four audio routes**
  - System audio → PC speakers
  - System audio + microphone → PC speakers
  - Phone microphone → PC virtual microphone
  - System audio → PC virtual microphone

- **Low-latency audio transport**
  - Opus codec
  - JitterBuffer for network jitter handling
  - FEC for packet-loss recovery

- **Modern ink-inspired UI**
  - A unified visual language across Windows and Android
  - Five-font typography system
  - Light and dark themes

- **Controlled route & transport switching**
  - Deterministic `stop → start` teardown and re-establishment across audio routes and physical links

---

## 📸 Screenshots

| Windows · Main Interface (Dark) | Android · Main Interface |
|:---:|:---:|
| ![Windows UI](assets/screenshots/win-real-ui.png) | ![Android UI](assets/screenshots/android-main.png) |

---

## 🚀 Quick Start

### Windows

1. Download `MoDi-Windows-x64-<ProductVersion>.exe` from [Releases](https://github.com/LaoYinBai/MoDi-Connect/releases).
2. Run the installer. The .NET runtime is bundled with the package, so no additional runtime installation is required.
3. If you want to use the **Virtual Microphone** routes, install the official **VB-CABLE** driver separately and select it in the app (the installer does not alter system drivers or bundle third-party driver setups).

### Android

The main screen contains:

- **Top-left connection selector**
  - `主页`
  - `Direct`
  - `Bluetooth`
  - `USB`

- **Top-right QR scanner**
  - Used for Direct mode pairing

- **Four audio route cards**
  - **Speaker** — System audio → PC speakers
  - **Mixed Audio** — System audio + microphone → PC speakers
  - **Virtual Microphone** — Phone microphone → PC input
  - **System-to-Mic** — System audio → PC input

- **Bottom navigation**
  - Audio Effects
  - **Start Streaming**
  - My

### Connecting

1. Open MoDi Connect. The app starts in **主页** mode by default and automatically discovers PCs on the local network using mDNS.

2. Select an audio route.

   For example:

   - To play phone audio through your PC speakers → **Speaker**
   - To use your phone as a microphone for games or meetings → **Virtual Microphone**

3. Tap **Start Streaming**.

4. Audio routes or transports can be switched explicitly via controlled `stop → start` lifecycle re-binding.

The **My** page also provides access to project stories, support options, technical support, and the official website.

### Switching Connection Methods

Use the selector in the upper-left corner to switch between:

- **Direct** — Scan the QR code shown on the PC and establish a Wi-Fi Direct connection
- **Bluetooth**
- **USB**

If the connection method is changed during streaming, MoDi Connect will automatically disconnect the previous link before connecting through the new one.

---

## 💡 Common Use Cases

| Use Case | Connection | Audio Route |
|---|---|---|
| Play phone audio through PC speakers |主页| Speaker |
| Use phone microphone in games or meetings | Direct | Virtual Microphone |
| Send phone system audio into streaming software | Bluetooth | System-to-Mic |

---

## 🔧 Build from Source

### Prerequisites

- **.NET 10 SDK** (Windows desktop app, architecture/runtime tests)
- **JDK 17+** & **Android SDK** (Android modules & APK build)
- **PowerShell 7 (`pwsh`)** & **Python 3** (required by Gradle `preBuild` and MSBuild `PrepareForBuild` hygiene/font/protocol checks)
- For Windows USB bundled ADB packaging, pass `-p:MoDiUsbAdbRuntimeRoot=<dir-with-adb.exe-and-dlls>` (runtime uses only its own `tools/adb/adb.exe`).

### Windows

```powershell
dotnet test windows/MoDi.slnx -c Release
pwsh -NoProfile -File scripts/community/Build-CommunityPackage.ps1
```

### Android

```bash
cd android
./gradlew :app:assembleRelease
```

> MoDi Connect consumes pinned protocol `0.1.1` binaries verified by SHA-256 under `third_party/modi-protocol/`. Standalone plugin SDK (`0.1.30` / ABI `1`) examples live under `examples/plugins/` and `plugin-api.props`.

---

## 📁 Project Structure (NextCore 2.0)

```text
├── windows/                 # Windows (.NET 10 + Avalonia + C#)
│   ├── MoDi.App.Contracts/  # Platform-independent public contracts (MoDi.Plugin.Sdk)
│   ├── MoDi.Runtime/        # Microkernel host, lifecycle & owned resource scopes
│   ├── MoDi.Plugin.Hosting/ # Static declaration parser, admission policy & collectible loader
│   ├── MoDi.Peers|Sessions|State/ # Peer discovery facts, session topology & atomic store
│   ├── MoDi.Protocol.Adapter/     # Pinned protocol binary 0.1.1 adapter
│   ├── MoDi.Transports.*/   # LAN / Wi-Fi Direct / Bluetooth / USB transports
│   ├── MoDi.Plugins.Audio*/ # Opus pipeline & Windows WASAPI capture/playback
│   ├── MoDi.Presentation/   # Shared ink-inspired UI & view models
│   └── MoDi.Desktop/        # Desktop composition root & entrypoint
│
├── android/                 # Android (Jetpack Compose + Kotlin)
│   ├── core-contracts|core-runtime|plugin-hosting|core-peers|core-sessions|core-state/
│   ├── protocol-adapter/    # Protocol binary adapter
│   ├── transport-*/         # LAN / Wi-Fi Direct / Bluetooth / USB modules
│   ├── audio-*/             # Opus pipeline & Android capture/playback
│   └── ui-* & app/          # Compose UI shell & Android application composition root
│
├── content/                 # Shared Markdown content
├── examples/plugins/        # Standalone plugin SDK (0.1.30) examples
├── third_party/modi-protocol/ # Pinned MoDi Protocol 0.1.1 binaries & licenses
└── scripts/                 # Version, architecture gates, license checks & community packaging
```

---

## 📄 License

- **Application code in this repository**:
  [GPL-3.0-or-later](LICENSE)

- **MoDi Protocol 0.1.1**:
  Proprietary license.

  The application links against the protocol as a binary dependency.
  Usage and redistribution are governed by:

  - `Licenses/MoDi.Protocol/BINARY-REDISTRIBUTION-GRANT.txt`
  - `Licenses/MoDi.Protocol/MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0.txt`

---

## 🏠 Community Edition and Official Edition

> **Important: GitHub distributes the Community Edition, which does not include the official automatic update service.**

| | Community Edition | Official Edition |
|---|---|---|
| Distribution | GitHub source code + Releases | [modiconnect.cn](https://modiconnect.cn) |
| Source Code | ✅ Fully available under GPL-3.0 | Based on the same source |
| Installers | ✅ Setup.exe / APK available through Releases | Available from the official website |
| Automatic Updates | ❌ Not included | ✅ Official update service |
| Additional Services | — | See the official website |

### Community Edition

Designed for developers, enthusiasts, and open-source users.

The source code is available for building, studying, modifying, and redistributing under the applicable license.

### Official Edition

Designed for users who prefer a maintained distribution with services such as automatic updates and official technical support.

The core application functionality is the same between the two editions.

The primary differences are the official update service and additional support services.

To learn more about the Official Edition, visit:

**https://modiconnect.cn**

Official services may be paid. Please refer to the website for the latest information.

---

## ⚠️ Disclaimer

MoDi Connect is intended solely for lawful and authorized device-connectivity scenarios.

Do not use the software for unauthorized recording, surveillance, monitoring, or any activity that infringes upon the privacy or rights of others.

The developer assumes no responsibility for misuse of the software.

---

**MoDi Connect** began with a simple idea: bridge audio between devices, and make sound flow more naturally from one device to another.
