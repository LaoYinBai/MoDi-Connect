<div align="center">

<img src="assets/app-icon-1024.png" alt="MoDi Logo" width="88" height="88" />

# MoDi · 墨堤

**Decentralized, local-first, zero-cloud-relay cross-ecosystem device collaboration and communication runtime**

[简体中文](README.md) · [English](README_EN.md) · [Community Docs](https://github.com/LaoYinBai/MoDi-Docs-Community) · [Porting Guides](https://github.com/LaoYinBai/MoDi-Docs-Community/tree/main/porting) · [Security](SECURITY.md) · [Releases](https://github.com/LaoYinBai/MoDi-Connect/releases)

[![License](https://img.shields.io/badge/License-GPL--3.0--or--later-2563eb?style=flat-square)](LICENSE)
[![Architecture](https://img.shields.io/badge/Architecture-NextCore%202.0-0f172a?style=flat-square)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/architecture/ARCHITECTURE.md)
[![Plugin SDK](https://img.shields.io/badge/Plugin%20SDK-0.1.30%20Preview-0d9488?style=flat-square)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/plugins/README.md)
[![Protocol](https://img.shields.io/badge/Protocol-0.1.1%20Pinned%20%7C%200.2.0%20Ready-d97706?style=flat-square)](third_party/modi-protocol/protocol-artifacts.v1.json)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20%7C%20Android-16a34a?style=flat-square)](#cross-platform-matrix)

</div>

---

## Overview & Versioning

**MoDi** is a local-first cross-device collaboration and communication platform. Each device runs an independent local microkernel with no central cloud relay, establishing authenticated sessions and business data channels across LAN, Wi-Fi Direct, Bluetooth, and USB transports (shipping with a low-latency cross-device audio pipeline as the built-in default workload).

- **Architecture & Release Track**: The `main` branch now runs on the **NextCore 2.0** microkernel targeting **MoDi 1.1.0**. This milestone archives verified source code and documentation; official 1.1.0 release installers will be built separately. The single source of truth for version and build metadata is [`version.json`](version.json).
- **Clean Break from `1.0.8`**: `NextCore 2.0 / 1.1.0` does **not** migrate legacy `1.0.8` monolithic state or pairing records. Stale or half-initialized local state directories are automatically quarantined (`nextcore2.abandoned-*`) and cleanly recreated on startup without crashing.
- **UI Note**: Client UI is scheduled for a ground-up redesign; legacy UI screenshots have been intentionally removed from this README.

---

## Cross-Platform Matrix

This repository is organized as a **flat platform-first monorepo** sharing `third_party/modi-protocol/`, `scripts/` architecture/connectivity vectors, and `version.json`.

| Directory | Target Platform | Stack | Status | Community Porting Guide |
| :--- | :--- | :--- | :--- | :--- |
| `windows/` | Windows x64 Desktop | C# / .NET 10 / Avalonia 12 | Official mainline (full tests & boundary gates) | [Desktop Porting Guide (macOS / Linux)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/porting/DESKTOP-PORTING.md) |
| `android/` | Android 10+ Mobile (API 29–36) | Kotlin 2.1 / Jetpack Compose / Gradle | Official mainline (full tests & build gates) | [Mobile Porting Guide (iOS / HarmonyOS)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/porting/MOBILE-PORTING.md) |
| `harmonyos/` | HarmonyOS | ArkTS / N-API | Reserved top-level slot for external porting | [Mobile Porting Guide (iOS / HarmonyOS)](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/porting/MOBILE-PORTING.md) |

---

## Architecture: Dual-Core Boundary & NextCore 2.0 Microkernel

```mermaid
flowchart TD
    UI["UI Shell (Avalonia / Jetpack Compose)"] --> Contracts["Contracts (Peer / Session / Channel / Plugin SDK 0.1.30)"]
    Contracts --> Runtime["NextCore 2.0 Minimal Runtime (Lifecycle · Resource Scope · Service Leases)"]
    Runtime --> Business["Business & CoreService Plugins (Built-in Audio Pipeline / External Plugins)"]
    Runtime --> Adapter["Protocol Adapter (Wraps third_party/modi-protocol Sans-I/O Binary)"]
    Adapter --> LAN["LAN (mDNS / TCP·UDP)"]
    Adapter --> P2P["Wi-Fi Direct (P2P)"]
    Adapter --> BT["Bluetooth (RFCOMM)"]
    Adapter --> USB["USB (App-Private ADB / Loopback)"]
```

### 1. Precompiled Sans-I/O Protocol Binary (`third_party/modi-protocol/`)
- The application repository never embeds proprietary protocol core source. Instead, it consumes verified precompiled Sans-I/O artifacts pinned by SHA-256 and legal notices in [`third_party/modi-protocol/protocol-artifacts.v1.json`](third_party/modi-protocol/protocol-artifacts.v1.json).
- The currently pinned public binary baseline is **MoDi Protocol `0.1.1`**, while both platform `Protocol.Adapter` modules already align with the **MoDi Protocol `0.2.0`** candidate integration boundary (unapproved candidate profiles are blocked from publication by build gates).
- **Discovery != Trust**: Passive discovery never implies authorization or connection; active links require explicit user confirmation.
- **Orthogonal Transports & `stop → start` Switching**: `LAN`, `Wi-Fi Direct`, `Bluetooth`, and `USB` modules have zero cross-transport dependencies (enforced by `MoDi.Architecture.Tests` and `scripts/architecture/nextcore2-boundaries.json`). Switching transports follows deterministic **`stop → start`** resource ownership.

### 2. NextCore 2.0 Plugin Host (`Plugin SDK 0.1.30` Preview)
- **Minimal Runtime**: Manages plugin lifecycle, deterministic `IResourceScope` cleanup, lease-scoped service publishing (`IServicePublisher` / `IServiceResolver`), and atomic local state storage.
- **Role Taxonomy**: Supports four active roles (`Business`, `Transport`, `CoreService`, `Ui`) and reserves three fail-closed future roles (`DataPipeline`, `Policy`, `ExternalBridge`) in [`plugin-api.props`](plugin-api.props) (`0.1.30`).
- **Class-Loading Isolation**:
  - **Windows**: External managed plugins run inside collectible `AssemblyLoadContext` instances; deactivation clears host strong references to allow physical GC unloading.
  - **Android**: External `android-dex` packages undergo manifest and SHA-256 verification before loading into isolated `ClassLoader` instances (native `.so` binaries and duplicate SDK classes are rejected).
- **Local Samples**: End-to-end buildable `local`, `provider`, and `peer` samples live in [`examples/plugins/README.md`](examples/plugins/README.md). See [Community Docs `plugins/README.md`](https://github.com/LaoYinBai/MoDi-Docs-Community/blob/main/plugins/README.md) for current preview scope and stability boundaries.

---

## Repository Layout

```text
.
├── windows/                 # Windows client (.NET 10 solution, microkernel, transports, Avalonia UI, tests)
├── android/                 # Android client (Gradle multi-module, microkernel, transports, Compose UI, tests)
├── third_party/
│   └── modi-protocol/       # Approved precompiled protocol binaries, checksum manifest, and legal notices
├── examples/plugins/        # Cross-platform Plugin SDK 0.1.30 sample packages (local / provider / peer)
├── scripts/                 # Versioning, community packaging, license/hygiene/vector/negative-trace gates
├── content/ & assets/       # Shared public content and locked font artifacts
├── version.json             # Single source of truth for ProductVersion and Build (schemaVersion: 2)
├── plugin-api.props         # Shared Plugin SDK version and ABI epoch
├── license-map.v1.json      # File-level SPDX license inventory
├── SECURITY.md              # Private vulnerability disclosure policy and plugin security boundary
└── THIRD-PARTY-NOTICES.md   # Consolidated third-party library, font, and tool notices
```

---

## Prerequisites, Build & Verification

### Prerequisites
| Tool | Minimum Version | Purpose |
| :--- | :--- | :--- |
| **.NET SDK** | `10.0` | Windows build, unit tests, architecture tests, and self-contained publish |
| **JDK** | `17` | Android Gradle build and JVM unit tests |
| **PowerShell** | `7.0+` (`pwsh`) | Repository gate scripts, versioning, and standalone community packaging |
| **Python** | `3.10+` | Font artifact verification (`scripts/fonts/verify_fonts.py`) |

### 1. Build & Test

```powershell
# Windows: Release build (warnings as errors) and full test suite (including MoDi.Architecture.Tests)
dotnet build windows/MoDi.slnx -c Release -warnaserror
dotnet test windows/MoDi.slnx -c Release --no-build

# Android: JVM and Debug unit tests across all modules
./android/gradlew -p android test testDebugUnitTest
```

### 2. Standalone Community Packaging

```powershell
# Stage self-contained Windows x64 community directory + release-manifest.json
# Optionally pass -AdbRuntimeRoot <platform-tools dir> to bundle an app-private USB ADB runtime
pwsh -NoProfile -File scripts/community/Build-CommunityPackage.ps1 -OutputRoot artifacts/community-package

# Build Android community Release APK (unsigned when keystore.properties is absent)
./android/gradlew -p android :app:assembleRelease
```

### 3. Repository & Architecture Gates

```powershell
pwsh -NoProfile -File scripts/version.ps1 show
pwsh -NoProfile -File scripts/protocol/Verify-ProtocolArtifacts.ps1
pwsh -NoProfile -File scripts/repository/Test-RepositoryBinaryHygiene.ps1
pwsh -NoProfile -File scripts/license/Verify-RepositoryLicenses.ps1
pwsh -NoProfile -File scripts/architecture/Test-ConnectivityModelVectors.ps1
pwsh -NoProfile -File scripts/repository/Test-CommunityNegativeTraces.ps1
```

---

## Security & Licensing

- **Security Policy**: See [`SECURITY.md`](SECURITY.md). Report vulnerabilities privately via GitHub Private Vulnerability Reporting. In-process `AssemblyLoadContext` / `ClassLoader` isolation and static risk checks enforce lifecycle boundaries and are **not** an OS-level sandbox against malicious native code.
- **License & Notices**:
  - Application source code is licensed under [`LICENSE`](LICENSE) (**GNU General Public License v3.0 or later**).
  - Precompiled protocol binary redistribution and GPL linking exception terms are located under [`third_party/modi-protocol/`](third_party/modi-protocol/MODI-PROTOCOL-BINARY-LINKING-EXCEPTION-1.0.txt).
  - Full third-party dependency, font, and bundled tool notices are consolidated in [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).
