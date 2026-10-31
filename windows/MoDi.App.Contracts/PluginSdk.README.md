# MoDi experimental plugin SDK

This is a local NextCore candidate, not a stable public SDK or a production plugin loader announcement.
Package/API identity comes from `plugin-api.props`, independently of the application version.
Assembly name and ABI epoch are retained for compatible binary consumption.

Supported candidate contracts are the reviewed Plugins, Channels and Transports API baseline.
Candidate 0.1.6 adds optional `IChannelMessageLease` (same usage, one receive consumer) for normalized
payload and explicitly sized channel sequence metadata. It does not change the raw `IChannelLease` API,
define a wire envelope, authenticate a peer, or grant an unsupported protocol capability. Providers must
never invent sequence metadata from arrival order; consumers must reject unsupported sequence spaces.
Other types in the assembly are not automatically a supported extension surface.
Reference the SDK; do not ship its DLL in a plugin payload. Private libraries belong to each plugin inventory.
Same-process loading is not a malicious-code sandbox. Risk review does not prove code safe.

The repository's existing LICENSE is included without changing its terms.
Public documentation and package publication require separate approval.

## Extension entry points and ownership

Keep extension documentation beside the API source and update it with each migrated consumer.
These are candidate interfaces, not promises that every implementation is production-admitted.

| Extension | Entry points | Ownership / implementation reference |
| --- | --- | --- |
| Every plugin | `IPlugin`, `IPluginContext`, `PluginManifest` | Initialize/release; declare roles, dependencies, permissions and compatibility; use only the supplied scoped services/resources |
| Business | `IBusinessPlugin`, `IBusinessContext`, `IBusinessInstance` | Each business owns its generation, work and usages; see the Audio business roots |
| Transport | `ITransport`, `ITransportConnection` plus `IPlugin` root | Restart-only implementation; own only that connection's I/O; LAN and P2P maintain independent UDP implementations |
| Logical channel | `IChannelLease`, optional `IChannelMessageLease` | Approved adapter grants owner/generation-bound usage; releasing it must not close another business's physical connection |
| Shared control service | `IServicePlugin`, `IServicePublisher`, `IServiceBindingContext` | Declared, scoped registration/consumer usage; current generic registry admits synchronous control contracts, not arbitrary async streams |
| Windows UI | [Avalonia integration profile](../MoDi.Ui.Avalonia.Contracts/README.md) | Platform types stay out of common SDK; borrowed backend façades never grant application shutdown authority |
| Client UI data | [Independent Kotlin client UI contracts](../../android/ui-client-contracts/README.md) | Read-only StateFlow and explicit commands; no Activity/backend lifetime/wire authority |
| Android UI | [Compose integration profile](../../android/ui-android-contracts/README.md) | `IAndroidUiPlugin`/surface lifecycle, borrowed backend/native consent bridge; [independent example](../../android/plugin-fixtures/alternate-ui/README.md) |

Audio's PCM/output ports remain audio-specific implementation contracts; do not turn them into
Runtime services by hardcoding Audio names in the kernel. Before depending on a capability, check
its documented implementation/admission state. A missing protocol capability must fail explicitly;
neither a compiled interface nor a passing synthetic test proves a real remote feature available.
