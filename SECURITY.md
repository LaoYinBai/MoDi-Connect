# Security Policy · 安全策略

## Reporting a Vulnerability · 漏洞上报

Please **do not** open a public GitHub Issue for suspected security vulnerabilities (including protocol/crypto issues, authentication bypasses, path traversal, or plugin admission bypasses).

Report vulnerabilities privately through **GitHub Private Vulnerability Reporting**:

- <https://github.com/LaoYinBai/MoDi-Connect/security/advisories/new>

We acknowledge reports and coordinate fixes and disclosure timelines directly through GitHub Security Advisories.

## Supported Scope · 支持范围

| Component / Track | Status | Notes |
| --- | --- | --- |
| Active community development branch / latest `1.x` release | Supported | Targets NextCore 2.0 host architecture |
| Legacy `1.0.x` Core 1.0 state/pairing data | Unsupported | Clean break; no state/pairing migration to NextCore 2.0 |
| Proprietary protocol binaries (`third_party/modi-protocol/`) | Verified binary | Integrity checked at build/test time against `protocol-artifacts.v1.json` |

## Security Boundaries & Non-Claims · 安全边界说明

1. **Discovery Is Not Trust**: Automatic LAN/BLE/USB/Wi-Fi Direct discovery never authorizes connections, pairings, or audio capture. Explicit user confirmation or persisted cryptographic trust admission is required.
2. **External Plugins Are Not Malicious-Code Sandboxes**: Windows managed plugins (`AssemblyLoadContext`) and Android DEX plugins (`DexClassLoader`) enforce static manifest checks, SHA-256 inventory verification, capability/permission admission policies, and owned lifecycle isolation, **but run in-process under the same OS user / UID**. Only install plugins from trusted publishers.
3. **Private Release Artifacts**: Bundled private `adb.exe` runtimes, release signing keystores, and distribution credentials are excluded from this public repository.
