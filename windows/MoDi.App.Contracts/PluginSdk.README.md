# MoDi experimental plugin SDK

This is a local NextCore candidate, not a stable public SDK or a production plugin loader announcement.
Package/API identity comes from `plugin-api.props` (`0.1.29` / ABI epoch `1`), independently of the
application version (`1.0.8` / Build `26` in `version.json`), capability contract versions (such as
`channel.factory` `0.1.0`, `trust.directory` `0.1.0`, `trust.updates` `0.1.0` or `plugin.install-coordination` `0.1.0`), and protocol profile versions
(shipped default `0.1.1` vs local candidate `0.2.0-alpha.1`, wire `2.0`, API `1`, ABI `1`).
Assembly name (`MoDi.App.Contracts`, `1.0.0.0`) and ABI epoch `1` are retained so compatible binary
packages (including pre-compiled `0.1.26`, `0.1.27` and `0.1.28` packages) load without recompilation; ordinary application
updates do not invalidate compatible NextCore plugins, and legacy Core 1.0 has no plugin compatibility contract.

Supported candidate contracts are the reviewed Plugins, Channels, Transports, Peers, Sessions, Trust and
protocol-consumer API baseline. Candidate 0.1.29 adds `IPairingAdmissionCommands` (`PairingEntryKind`,
redacted `PakeSecretCode` and `PakeVerifierSecret`, `SasConfirmationPromptSnapshot`,
`PakeVerificationWindowSnapshot`, `TemporaryPeerAuthorizationSnapshot`,
`SessionAuthorizationProjectionSnapshot`, `PairingAdmissionSnapshot`), `ProtocolVerifiedPathSnapshot`
(`ProtocolSessionSnapshot.ActivePaths`), `IProtocolSessionMultiPathControl`,
`IProtocolSasAdmissionUsage`, `IProtocolPakeAdmissionUsage` and `ProtocolInvitationTarget.AuthorizationMode`,
with borrowed `PairingAdmission` / `pairingAdmission` handles on `IAvaloniaUiBackend` and
`IClientUiBackend`. Candidate 0.1.28 adds `MoDi.App.Contracts.Trust` / `com.modi.connect.core.trust`
(`ITrustDomainDirectory`, `ITrustUpdates`, `ITrustRecoveryCommands`, `TrustSecretPassphrase` and read-only
Active/Observed/Trusted projections). Candidate 0.1.27 documents `ProtocolAuthorizationMode`,
`IProtocolAuthorizationStatus`, `IProtocolInvitationAdmissionUsage` and `ProtocolSessionPhase.Recovering`
alongside generalized multi-channel `IChannelFactory` (`SendOnly`, `ReceiveOnly`, `Duplex`) and
`IProtocolCompanionSession`; candidate 0.1.8 adds generic `IHostControl` profiles and an approved
binary consumer boundary; see [protocol ownership and delivery contract](Protocols/README.md).
Native control profiles are denied by ordinary service publication/acquisition using that generic
marker, including derived types, rather than feature-specific names in the kernel.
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
| Logical channel | `IChannelFactory`, `IChannelLease`, optional `IChannelMessageLease` | Approved adapter grants owner/generation-bound `SendOnly`/`ReceiveOnly`/`Duplex` usage and normalized properties; releasing one channel never closes another channel or the shared Session |
| Shared control service | `IServicePlugin`, `IServicePublisher`, `IServiceBindingContext` | Declared scoped calls; supported async/stream shapes and ownership limits are defined below |
| Trust & recovery | `ITrustDomainDirectory`, `ITrustUpdates`, `ITrustRecoveryCommands` | Protected `core.trust` publishes read-only `trust.directory` / `trust.updates` (`0.1.0`); `ITrustRecoveryCommands` is `IHostControl` for trusted UI only |
| Windows UI | [Avalonia integration profile](../MoDi.Ui.Avalonia.Contracts/README.md) | Platform types stay out of common SDK; borrowed backend façades never grant application shutdown authority |
| Client UI data | [Independent Kotlin client UI contracts](../../android/ui-client-contracts/README.md) | Read-only StateFlow and explicit commands; no Activity/backend lifetime/wire authority |
| Android UI | [Compose integration profile](../../android/ui-android-contracts/README.md) | `IAndroidUiPlugin`/surface lifecycle, borrowed backend/native consent bridge; [independent example](../../android/plugin-fixtures/alternate-ui/README.md) |

Audio's PCM/output ports remain audio-specific implementation contracts; do not turn them into
Runtime services by hardcoding Audio names in the kernel. Before depending on a capability, check
its documented implementation/admission state. A missing protocol capability must fail explicitly;
neither a compiled interface nor a passing synthetic test proves a real remote feature available.

## Scoped asynchronous services — candidate implementation

The common SDK signatures remain unchanged. Windows host services support synchronous methods,
`Task`/`Task<T>`, `ValueTask`/`ValueTask<T>` and cold `IAsyncEnumerable<T>`. Kotlin host services support
synchronous methods, `suspend` methods with concrete result signatures and cold `Flow<T>` methods.
Declare a direct stream method; do not return Task-of-Task, Task-of-stream, suspend-returned-Flow,
raw Job/Deferred/Future, custom stream subtypes or unresolved generic service results. The host rejects
shapes it cannot guard. A result/parameter cannot smuggle a publisher, resolver, plugin/business context,
resource scope or mutable transport authority past the same admission check.

Register native resources and cleanup on the factory's `IServiceBindingContext.Resources`, not on
the whole provider. Acquired facades belong to the one consumer lease. A cached facade or stream
cannot start work after that lease is revoked. Async results arriving after revocation are rejected;
an already invoked operation's actual termination is still awaited before owned resources are freed.
Windows links declared CancellationToken arguments to the binding scope; Kotlin supplies an owned
child Job and retains inherited children through their real termination. Code outside supplied
scopes, arbitrary Task.Run/GlobalScope, native threads and same-process malicious code are not sandboxed.

Streams are cold: their method/factory executes on each enumeration/collection, with one owned call
retained until the iterator/producer and its cleanup actually finish. Unmount/Stop must cancel and
await the owning work; cancelling only a cleanup waiter never authorizes replacement. Ordinary I/O
failure propagates to its consumer. Iterator disposal failure and scope-owned cleanup failure remain
failures and block successful lease release/replacement. Kotlin `OwnedCleanupException` is a host
implementation detail, not a type community plugins should import or construct. Use only the SDK's
`Resources.defer/Defer` for native cleanup so failures enter the framework ledger; a Flow's arbitrary
IOException is not evidence that native cleanup failed or succeeded. Never swallow a cleanup error.

These are cooperative API/lifecycle guarantees, not malicious-code isolation. They were exercised
against the candidate .NET/JVM hosts; Android ART/R8/package compatibility is a separate evidence
gate. Suspend admission reads generic method signatures, which must be retained in DEX/R8 builds.
Do not claim arbitrary minifier settings are supported merely because a JVM test passed.

## Client plugin-management presentation

Existing `IPluginCatalogService` exposes borrowed snapshots and trusted-host commands to the UI;
it is not mutable registry/loader access. `PluginEntrySnapshot.Safety` is optional, selected-package
evidence supplied by the host. Missing evidence remains unverified even when a plugin is healthy.
`PluginSafetySnapshot` keeps review status, rule version, coverage/findings and three independent
support states: installation isolation, cooperative resource ownership and malicious-code isolation.
`NoKnownRisk` never means absolutely safe. Package declarations cannot grant these guarantees.

`PluginCatalogSnapshot.LastImportReview` describes the latest attempted import, including rejection
or incomplete review; it never certifies a different selected package. Candidate SDK 0.1.7 adds
`IPluginImportCommands`: `ReviewLocalPackageAsync` stages and checks captured bytes; a host-issued,
expiring, single-use request ID binds `ConfirmInstallAsync` to the exact source/package/review.
Review does not construct the entry. Rejection, cancellation, replay and changed evidence cannot
execute a candidate. Structural `Rejected` evidence cannot be overridden; other findings require an
explicit matching acknowledgement. Review never waives compatibility, permission or isolation rules.

Native composition owns `PluginInventoryStore`, the actual managed/DEX loader, installation manager,
review controller and catalog. Windows `NextCoreProductComposition` exposes this backend directly;
Android's native `open(Context, profile)` supplies `IPluginImportCommands` and
`IPluginManagementCommands`, including a borrowed StateFlow. Android's context-free headless core
composition cannot load DEX. These are trusted UI/platform management profiles, denied by ordinary
plugin service registration even if a package claims a core/UI role. General plugins use scoped SDK
services, not mutable inventories or administrative commands. Both Windows and Android product
entrypoints compose `NextCoreProductComposition` and expose borrowed `IAvaloniaUiBackend` /
`IClientUiBackend` profiles to the selected UI without granting mutable registry access.

A local decision receipt persists the exact package/review fingerprint and desired enabled state.
On restart, inventories and current risk/admission are rechecked; changed rules, missing approval,
corruption and interrupted activation do not execute automatically. Disabled packages stay disabled.
Receipts are local user decisions, not cryptographic publisher authentication or protection from
malicious same-user disk writes. Unfinished cleanup remains recovery-required; no automatic rollback
starts an old implementation while resource state is uncertain. Uninstall retains private plugin data.

Windows catalog notifications coalesce host lifecycle changes and isolate throwing observers; Android
uses host StateFlow snapshots. Native shutdown drains management operations before releasing the
kernel/profile. `CanToggle` and catalog flags are presentation only: backend core protection and
transport restart-only rules remain mandatory. NoKnownRisk does not mean absolutely safe. DEX/ALC
installation and cooperative resource ownership do not provide a malicious-code sandbox; actual ART,
minifier and device integration are separate verification gates.

Android's read-only `IPluginCatalogView` display contract remains in `ui-client-contracts`. Its old
unavailable default is not evidence of the new native backend being mounted by the production UI.
`IPluginImportCommands.ReviewSourceAsync` / `reviewSource` accepts a canonical GitHub repository URL
or `npm:package-name` (including scoped names). The dedicated public source client resolves current
metadata and downloads with a fixed byte/HTTPS redirect/timeout budget, then reuses the same exact
review/confirmation transaction. It does not invoke npm, Git, scripts, updater credentials or cookies.
The source identity, declared version and SHA-256 stay bound to the package. A hash supplied by source
metadata is integrity evidence, not a publisher certificate or proof of safety. UI file/source chooser
presentation delegates to these review/confirmation commands; a download never activates a package by itself.

GitHub source packages use exactly one `modi-plugin-windows-managed.zip` or
`modi-plugin-android-dex.zip` asset on the latest published Release. The Release tag (optional `v`)
must match the canonical plugin version and the asset's API digest must be SHA-256. npm is metadata
only: `modiPlugin.artifacts[platform]` supplies `url` and `sha256`; `dist.tarball` and lifecycle scripts
are never used. Packages must contain a bounded `plugin.json` and its exact hash/size file inventory.
Current loader formats are managed DLL inventories and a combined DEX JAR; arbitrary install scripts,
system components, native loaders and dynamic UI platform adapters are not implied by these formats.

## Private plugin data (candidate SDK 0.1.7)

Declare a service dependency on `plugin.data` with contract range `^0.1.0`, then acquire
`IPluginDataStore` through the ordinary scoped resolver. It offers read/write/delete of byte values;
the resolver's host-assigned local plugin owner selects the namespace, never a caller-supplied owner
ID or filesystem path. Stores survive plugin Stop/uninstall, while access through a released lease
is rejected. Instances of the same plugin intentionally share its persistent state. Builtin protected
service data and managed-package data use different native namespaces.

Keys are flat ASCII names, 1–64 characters, beginning with a letter/digit, followed by letters,
digits, `.`, `_`, `-`; case folds to lowercase on both platforms. Traversal, separators, reserved
Windows device stems and trailing dots are rejected. The small-state API currently permits 1 MiB
per value, 8 MiB and 128 keys per owner; these are SDK store limits, not a claim of a filesystem
sandbox or a maximum for all future business payloads. Large blob/recording services are separate
capabilities, not a reason for business code to control host paths.

Writes snapshot caller bytes, check the owner's quota, fsync a reserved temporary file, then rename
atomically. Cancellation/failure before selection preserves the old value. Read arrays are detached.
Only reserved unselectable temporary filenames may be reconciled on reopen under the native profile
writer's ownership; selected data is retained. File operations run outside registry locks, serialized
per plugin, and use the existing async service lease tracking rather than a new kernel special case.

```csharp
// From IPluginContext or IBusinessContext; keep/release the lease with this one owner scope.
await using var data = await context.Services.AcquireAsync<IPluginDataStore>(
    CapabilityId.Parse("plugin.data"), cancellationToken);
await data.Service.WriteAsync("settings.json", jsonBytes, cancellationToken);
var previous = await data.Service.ReadAsync("settings.json", cancellationToken);
```

```kotlin
val data = context.services.acquire(CapabilityId.parse("plugin.data"), IPluginDataStore::class.java)
try {
    data.service.write("settings.json", jsonBytes)
    val previous = data.service.read("settings.json")
} finally { data.release() }
```

## Child ownership scopes

`context.Resources.CreateChild()` / `context.resources.createChild()` allocates an independent,
parent-owned child. The optional `IChildResourceScopeFactory` is implemented by the real runtime;
a scope from a limited test/alternative host can reject the extension explicitly. The returned
`IChildResourceScope` exposes only its child's `Resources` and awaitable release (`DisposeAsync` /
`release`). Those resources do not expose the parent's or host's Stop. Ordinary service contracts
cannot return or borrow these ownership controls.

Releasing one child cancels/joins only that child and detaches its parent registration **after
successful cleanup**. Repeated session lifetimes therefore reclaim the long-lived parent's budget.
Failure retains ownership and the same failed release result. Parent Stop still owns unreleased
children, first invalidating them before joining dependent work. Cancelling a release waiter does
not abandon cleanup/detachment. Children inherit the resource entry budget; nesting is bounded at
32 levels. These are cooperative lifecycle limits, not a malicious-code or memory sandbox.

Child work failure is local to that child: observe each `IOwnedWork.Completion` / `awaitCompletion`
and apply the owning session/business error policy. Resource cleanup success means termination,
not that its work succeeded. A child cannot implicitly mark another session or the whole plugin
failed. Failed child cleanup is still surfaced when the parent later stops.

```csharp
await using var session = context.Resources.CreateChild();
var work = session.Resources.Run(token => RunOwnedSessionAsync(token));
await work.Completion; // Apply this session's recovery policy; release only this child.
```

```kotlin
val session = context.resources.createChild()
try {
    val work = session.resources.launch { runOwnedSession() }
    work.awaitCompletion()
} finally { withContext(NonCancellable) { session.release() } }
```

## Asynchronous service creation

`IServicePublisher.PublishAsyncFactory<T>` / `publishAsyncFactory` registers a lazy async factory.
Registration itself is synchronous and executes no factory; the existing `AcquireAsync<T>` / `acquire`
awaits the result before exposing any service. This uses the same admission, dependency/range checks,
provider/consumer binding, scoped proxy and retained cleanup as ordinary `Publish` / `publish`.
It does not introduce another service container or grant access to native management/transport ports.

The factory receives `IServiceBindingContext` with the **host-assigned** consumer plugin/load/business
identity and this lease's resources. Register owned effects on `context.Resources` / `context.resources`
before awaiting I/O. C# receives a token linked to the caller and binding; Kotlin gets a structured
cancellable coroutine. Stop of either owner cancels creation and waits for real exit/cleanup; a late
result is not granted after revocation. A different consumer can acquire while one factory is waiting.
No `.Result`, `GetAwaiter().GetResult()`, `runBlocking` or fake pre-granted channel is needed.

```csharp
// Illustrative provider-owned implementation; IPreparedService is the provider's own public contract.
publisher.PublishAsyncFactory<IPreparedService>(capability, async (binding, token) => {
    var implementation = new PreparedService();
    binding.Resources.Defer(() => implementation.ReleaseAsync());
    await implementation.PrepareAsync(token);
    return implementation;
});
```

Channel providers can now await real native Channel negotiation inside this binding. A consumer
requiring message metadata acquires a declared `IChannelMessageLease` service explicitly; acquiring a
proxy typed only as `IChannelLease` does not promise it retains extra interfaces. SDK integration tests
run acquisition -> native broker -> owned protocol Channel -> scoped metadata/message I/O -> single
consumer release -> other consumer continues, using controlled protocol leases, not a fake production
binary. Cancellation is not successful Stop: on JVM, a cancelled Deferred can expose only its
`CancellationException`; retained owner cleanup outcomes remain authoritative for cleanup failure.

## Coordinated installation

`PluginDeployment.SingleEnd` never asks the peer to install anything. For `Coordinated`, the native
planner compares each `RemoteCapabilityRequirement` with **negotiated** peer services using the
same contract-range solver as admission. A compatible implementation already on the peer satisfies
the requirement even when its package ID differs. A missing `CompanionPlugin` is only a suggestion;
the host never guesses a GitHub repository or npm package from that ID.

The native `PluginCompanionCoordinator` in each platform's package-hosting module consumes requests
only on a current `ProtocolSessionBinding`, checked through the actual protocol authority. The
selected trusted UI receives `IPluginCompanionCommands`; ordinary plugins cannot publish/acquire
this `IHostControl` service. Session topology, discovery observations and supplied IDs grant nothing.

The local flow is `AwaitingConsent -> Reviewing -> AwaitingConfirmation -> Installing ->
AwaitingCapability -> Ready`. The first decision permits download/static review; the second is
bound to the exact local archive, hash, source, review and nonce. No code runs during review.
`Ready` here means **this local half** actually published the requested compatible services on the
same authenticated binding. It is not proof that the other half is ready and grants no business
Channel. Only the session/protocol owner may negotiate both sides and allocate such a channel.
Transport installation can remain `AwaitingCapability` until restart; an installed package is not
automatically an available capability.

Cancel, expiry (10 minutes), session/generation revocation and shutdown revoke the review owner,
including attempts to confirm its raw nonce through the ordinary import port. Operations are
request-owned; closing one does not cancel another. Shutdown waits for actual owned work to finish,
not just token cancellation. Cancellation does not uninstall an already committed package or pretend
to roll back a completed lifecycle transition: the inventory/catalog remain authoritative.
The host retains at most 32 request IDs, including terminal ones, until restart to prevent delayed
retransmissions from recycling consent. IDs cannot be rebound to different peers/sources/requirements.

These are application contracts, **not a new packet format**. The default shipped 0.1.1 binary has no
NextCore authenticated-session/companion exchange support, so the default production receiver rejects
requests before any download. In isolated 0.2.0-alpha.1 (`wire 2.0` / `API 1` / `ABI 1`) candidate
integration builds, `ProtocolIntegrationSession` and `NativeIntegrationSession` implement
`IProtocolCompanionSession` over negotiated `plugin.install-coordination` `0.1.0` channels; default
production promotion still requires explicit `releaseApproved` sign-off and target ART/device gates.
No app-defined wire envelope or legacy HELLO fallback is used.

## Recovery notification platform preparation

`RecoveryOperation` still owns the five-attempt budget and its one exhaustion callback. The Windows
and Android application platform directories contain thin, target-bound OS notification sinks for
that callback; they are host composition adapters, not stable public plugin APIs or extra connection
authority. Create one sink per immutable recovery episode and pass `NotifyExhausted`/`notifyExhausted`.
Wrong targets are rejected, repeated callback invocation never posts again, and synchronous policy/
permission errors propagate to `RecoverySnapshot.NotificationFailed`. Windows also retains late OS
failure in that sink's `LastFailureCode`; a successful submission is never called confirmed delivery.

No window, custom sound or automatic permission prompt is created by these callbacks. Windows needs
an installed Start-menu shortcut with AUMID `MoDi.Connect.Desktop`; the adapter does not create or
repair shortcuts. See [Microsoft's registration requirement](https://learn.microsoft.com/en-us/windows/win32/shell/enable-desktop-toast-with-appusermodelid).
Android respects app/POST_NOTIFICATIONS/channel permission; see
[Android notification permission](https://developer.android.com/develop/ui/compose/notifications/notification-permission).
Current tests use controlled OS submission delegates. Real OS delivery/installer registration and
NextCore production recovery producer wiring remain unverified/deferred; legacy reconnect logic is
not silently replaced and missing protocol admission is not bypassed.

### Native transport role attachment

A reviewed transport package is selected at restart; its actual ITransport and optional discovery/connector/listener roles attach through the native host after initialization. Provider IDs remain open-ended. Ordinary service publication cannot lend these native controls to a business plugin. Registration and passive discovery never connect or authenticate. The protected transport registry owns each transferred physical handle; listener cancellation closes unclaimed buffered handles but does not close handles already handed to a Session. Cleanup failure keeps ownership and makes that provider unavailable. This cooperative lifetime contract is not a malicious-code sandbox.

### Registration rejected during stop (SDK 0.1.15)

`IResourceScope.Run`/`launch`, `Defer`/`defer` and supported child-scope creation reject new registrations with `ResourceScopeStoppedException` once ownership invalidation begins. It derives from the existing invalid-operation/state exception family; budget/depth errors and cleanup failures remain distinct. A caller must close only its own not-yet-registered result, then stop that producer. Do not match exception text, dispose shared providers, or treat a canceled waiter as completed cleanup. The runtime still joins existing work and retains failed effect cleanup.

### Passive provider discovery

The protected Peer discovery plugin consumes the native transport registry's actual discovery roles and writes bounded reachability observations into the one Peer directory. Per-provider child workers prevent a pending native browse from blocking other sources. Missing observations expire/become unavailable; failures remain queryable. Neither observations nor names/addresses become authenticated identities or trigger connection/installation. Native LAN composition starts owned DNS-SD work asynchronously, while explicit endpoint UDP remains independent of DNS readiness. These native consumers are not proof of approved protocol authentication or completed GUI adoption.

### Windows / Android USB native composition

The Windows USB platform plugin prepares only the bundled `tools/adb/adb.exe` with hidden windows, redirected/joined pipes and a private child environment/key directory. Initialization/discovery do not launch ADB. Exact target validation precedes preparation; a compatible shared server is queried through the existing bounded raw ADB socket port, an incompatible one is refused before invoking the client, and absence may bootstrap the bundled client during explicit user-target connection. No kill-server, PATH fallback or global forward removal is issued. Client process launch and shutdown admission are serialized; only owned client processes are terminated/joined, never a shared daemon or unrelated process tree. Failed termination retains the process handle and reports incomplete cleanup. Android uses its separate owned loopback listener and never launches ADB.

This native composition is not authentication, final USB UI selection, a new protocol implementation or a claim of new real-device validation. Physical device and actual OS shutdown testing remain separate gates. Historical private-tool helpers stay only until their old callers are retired; the new plugin does not import their static device/forward/session state.

### Bluetooth platform composition

The protected Windows Bluetooth transport opens its real RFCOMM platform server only when the native listener is explicitly used, on its owned worker rather than the UI/kernel initialization path. Missing hardware therefore fails that operation, not local core bootstrap. Stop joins pending creation; a late server is owned/stopped and cleanup failure is retained. The existing service UUID is preserved. Android composes the actual Bluetooth socket factory; explicit endpoints still require system-paired devices and current platform permission. These roots never invoke pairing, scan-and-connect or LAN/USB lifetime control. Hardware, permission UX and actual radio tests are separate from controlled TCP-stream lifecycle tests and build proof.

### Explicit local transport preparation (SDK 0.1.16)

An optional `ITransportPreparation : IHostControl` lets a transport prepare local invitation/listener endpoints. Only native confirmed user actions call it; passive discovery and ordinary business services cannot acquire it. The transport owns those local resources until its declared provider lifetime ends; a UI surface/invitation release cannot close another active connection. The generic native registry dispatches the optional role without a four-provider switch. The actual invitation consumer checks approved `protocol.invitations` contract availability **before** preparation, then delegates presentation serialization to the protocol plugin.

P2P keeps the accepted 1.0.8 physical topology: Windows uses passive device metadata then an explicitly selected `WiFiDirectDevice.FromIdAsync` connection to Android GO; Android uses public `createGroup`/connection/group info and the existing Group-formed wait. UDP implementation, queues and state remain separate from LAN. A late native Windows device is awaited and owned, never abandoned on cancellation. Android borrows an existing Group without removing it; successful own creation records a private fingerprint and cleanup refuses a different/unknown Group. Android's global Group API provides no atomic cross-application ownership lease; this is a conservative cooperative guard, not a security guarantee or proof of vendor cleanup stability. Unknown creation outcomes remain cleanup-incomplete rather than deleting an unproven Group. No old HELLO, paired-device store, automatic scan/connect or app-private protocol packet is imported.

The Windows selector currently exposes bounded provider-local opaque candidate keys and an explicit native P2P UDP port. Android explicit preparation supplies the GO/listener endpoint. Final GUI rendezvous mounting and the protocol's first-identity admission consumer are separate takeover consumers; actual P2P stability, reconnection metrics and device cleanup remain deferred per the owner. Controlled fake native ports and real loopback datagrams are not real Group validation.

## Trusted UI business instance control (candidate 0.1.23)

The selected UI receives `IBusinessInstanceCommands` from its platform backend (`BusinessInstances`).
This is `IHostControl`, not an ordinary service obtainable by declaring a plugin role or capability.
Install/review/enable the package first, then use the actual host-controlled entry:

```csharp
var request = await backend.BusinessInstances!.PrepareAsync(PluginId.Parse("community.example"), null, ct);
await backend.BusinessInstances.StartAsync(request, ct);
// UI detach only unsubscribes. Explicit user Stop retires this exact request:
await backend.BusinessInstances.StopAsync(request, ct);
```

A null Session creates `BusinessScope.Local`. A peer instance requires an existing, fully admitted
authenticated Session ID; fabricated/closed IDs are rejected. The broker creates IDs/generations,
validates remote contracts and binds `IChannelFactory` to that exact Session. Start/Stop never borrow
a global socket or close another business's Session. Stop joins cleanup and finally retires the handle;
old Start is rejected, and repeated old Stop cannot stop a replacement. Cancellation ends a caller's
wait, not the retained operation. Failed cleanup remains visible and is not reported as Released.

Native built-in Audio uses its dedicated product/platform consent profile, not this generic entry,
so a UI cannot bypass Android capture consent. Local/peer scope and single/coordinated deployment
remain separate dimensions. `GetSnapshots` contains current instances plus a bounded recent terminal
window, not a persistent activity-history feature. No new protocol/wire support is implied.

## Explicit peer connection control (candidate 0.1.24)

The selected UI gets `IPeerConnectionCommands` through its backend `Connections`. Query providers
by generic `TransportProviderId`, not the legacy four-item UI enum. `GetPeers` returns observations
and remembered policy, not authentication; `GetSessions` returns the protocol's actual Session state.
Connect only an explicitly selected observation, or parse an opaque invitation and pass back one of
its exact endpoints. The host clears consumed confirmations; repeated failures do not exhaust the
selection budget. Nothing derives trust from name/address or tries every nearby device.

`CreateInvitationAsync(providers)` returns an owned `IPeerInvitationLease`; close it when that UI
invitation ends. It revokes only the issued document, never a transferred Session. Explicitly call
`ListenAsync(provider, listenerCancellation)` to authorize an incoming listener. Cancel/join that
operation when listening ends; already transferred authenticated Sessions remain core-owned. Both
operations check approved protocol capability before Group/radio/preparation. Missing 0.1.1
capability is a real error, not an old QR/HELLO fallback. `ForgetPeerAsync` revokes remembered
reconnect policy; it does not forcibly terminate unrelated running business. Ordinary plugins do
not obtain this `IHostControl` merely by claiming a role. No wire format is defined here.

## Explicit idle Session close (candidate 0.1.26)

The selected UI's `Connections.CloseIdleSessionAsync` / `connections.closeIdleSession` returns true
for closed/already-absent Sessions, false while any prepared/running business binding or Channel is
owned. Stop only your own business first and await cleanup. Busy never means permission to force
close another business. Ordinary Audio Stop keeps its Session; explicit target replacement/clear
releases an idle Session and leaves a busy one core-owned. Session loss retires only associated
peer instances; unrelated local instances survive. Cancellation ends the caller wait, never proves
cleanup complete; the core retains the close operation and exposes failures.

## Protocol authorization status, invitation admission and recovery phase (candidate 0.1.27)

- `ProtocolAuthorizationMode` (`LongTerm`, `Temporary`) and `IProtocolAuthorizationStatus`
  (`GetCurrentAuthorizationMode(ProtocolSessionBinding)` / `getCurrentAuthorizationMode`) let the
  protected `ProtocolSessionOwner` query the live approved Session lease for whether the exact binding
  carries durable long-term authorization (eligible for remembered reconnect) or bounded temporary
  authorization. Both remain `IHostControl` profiles, denied to ordinary service publication/acquisition.
- `IProtocolInvitationAdmissionUsage` (`GetInvitationPresentation()` / `getInvitationPresentation()`)
  extends provisional `IProtocolAdmissionUsage` so `ConfirmedConnectionDispatcher` supplies a confirmed
  invitation presentation only during provisional `AdmitAsync` / `admit`, clearing it before `BindSession`.
  Presentation bodies are never logged or retained as standing credentials after admission completes.
- `ProtocolSessionPhase.Recovering` represents an in-progress Session recovery transition distinct from
  `Authenticated`, `Closing`, `Closed`, `Revoked` and `Failed`; consumers must not treat `Recovering`
  as `Authenticated` readiness or silently tear down unrelated Sessions.
- Independent version axes:
  - Application: `1.0.8` / Build `26` (`version.json` single source of truth).
  - Plugin SDK / Runtime API: `0.1.29` / ABI epoch `1` (`plugin-api.props`).
  - Capability contracts: explicit per-service SemVer (`channel.factory` `0.1.0`, `plugin.data` `0.1.0`,
    `trust.directory` `0.1.0`, `trust.updates` `0.1.0`, `plugin.install-coordination` `0.1.0`, `protocol.status` `0.1.0`, `business.audio.*` `0.1.0`).
  - Protocol profile: shipped default `0.1.1` (`protocol.legacy-codec` only) vs candidate
    `0.2.0-alpha.1` (`wire 2.0`, API `1`, ABI `1`; `releaseApproved = false` until owner promotion;
    adaptive strategy Lab training and vendor-specific P2P group stability remain separate post-gate tracks).

## Protected trust domain, passphrase backup and domain reset (candidate 0.1.28)

- Protected `core.trust` (`TrustCorePlugin`, `PluginRole.CoreService`) publishes `ITrustDomainDirectory`
  (`trust.directory` `0.1.0`) and `ITrustUpdates` (`trust.updates` `0.1.0`) without adding domain logic to
  Minimal Runtime or exposing writable `NextCoreStateStore` handles.
- `TrustDomainViewSnapshot` separates `TrustedGrants` (cryptographically confirmed grants), `RememberedPeers`
  (local reconnect policy; never `Authenticated`), `ActiveSessions` (live protocol state) and `ObservedCandidates`
  (untrusted discovery claims). Corrupted existing identity/state enters read-only `DiagnosticCorrupted`
  without silently regenerating a fresh default identity.
- `ITrustRecoveryCommands` (`IHostControl`, denied to ordinary plugins) separates `TrustConfigurationDocumentSnapshot`
  (no private keys, temporary 24h grants or traffic keys; importing never grants `LocalIsDomainAdmin`) from
  passphrase-hardened `ExportedIdentityRecoveryBundle` (`MTKP` bounded PBKDF2-HMAC-SHA256 + HKDF + `MTCB`/`MTRB`),
  first-admin backup reminders, stage/diff/conflict inspection, non-exportable replacement-key recovery, explicit
  `LeaveOldDomainAndInitializeNewDomain` reset, and consented `IChannelFactory` transfer (`trust.backup-transfer`).

## Three-entry pairing, fixed 24-hour temporary authorization and multi-path session projection (candidate 0.1.29)

- `IPairingAdmissionCommands` (`IHostControl`, exposed via borrowed `IAvaloniaUiBackend.PairingAdmission` and
  `IClientUiBackend.pairingAdmission` handles) lets the selected UI drive explicit three-entry pairing
  (`QrInvitation`, `SasConfirmation`, `PakeCode`) and `ProtocolAuthorizationMode` (`LongTerm` vs `Temporary`)
  without private backend shortcuts or coupling to official presentation types:
  - SAS (`ConnectSasObservationAsync` / `connectSasObservation`) surfaces `SasConfirmationPromptSnapshot`
    and requires explicit mutual `ConfirmSasAsync` / `confirmSas`; `RejectSasAsync` / `rejectSas` aborts
    immediately without persisting trust.
  - PAKE (`ProvisionPakeVerifier`, `OpenPakeWindow`, `ConnectPakeObservationAsync` / `connectPakeObservation`)
    uses redacted `PakeSecretCode` and `PakeVerifierSecret` containers (`ToString() == "[REDACTED]"`, explicit
    zeroing on `Dispose`/`close`). Fixed PAKE codes on an already domain-owned (`TrustDomain != null`) device
    never open `LongTerm` domain enrollment or grant `LocalIsDomainAdmin`; `LongTerm` and `Temporary` never
    silently mix; ordinary bilateral trust never grants transitive referral or recovery rights.
  - Fixed 24-hour `Temporary` window (`TemporaryPeerAuthorizationSnapshot`, `SessionAuthorizationProjectionSnapshot`):
    initial continuous `Temporary` sessions do not start or extend a 24-hour timer, failed reconnect attempts
    do not start the window, the **first verified reconnect** atomically stamps the fixed 24-hour monotonic
    deadline, subsequent reconnects / heartbeats / key epochs never extend it, crossing the deadline revokes
    even active Sessions and Channels, and host restart never revives temporary grants. Calling explicit user
    disconnect (`DisconnectSessionAsync` / `disconnectSession`) immediately closes the Session and revokes
    any in-memory `Temporary` reconnect authorization without marking `RememberedPeerPolicy.Revoked` (so fresh
    pairing still works and `LongTerm` trust stays intact).
- Per-Channel allowed-provider policy (`IChannelFactory.OpenAsync` / `OpenMessagesAsync` and Kotlin `open` /
  `openMessages` overloads accepting `allowedProviders`, backed by `IProtocolSessionLease.OpenChannelAsync` /
  `openChannel` `allowedProviders` overloads): callers may restrict a Channel to a host-authorized `1..=16`
  unique subset of protocol-capable (`MaximumSendBytes >= 296`) providers; undersized or unregistered
  providers are rejected with `ServiceAccessException(Unauthorized)`.
- Multi-path candidate attachment (`AttachSessionPathAsync` / `AcceptSessionPathAsync` / `DetachSessionPathAsync`
  and host-only `IProtocolSessionMultiPathControl`) feeds additional single-reader `IProtocolConnectionUsage`
  paths (`MaximumSendBytes >= 296`) to an authenticated `0.2.0` Session and projects verified schedulable paths
  onto `ProtocolSessionSnapshot.ActivePaths` (`IReadOnlyList<ProtocolVerifiedPathSnapshot>`), correlated with
  `ISessionDirectory` connection topology without treating single-path drop over a surviving verified path as
  a full Session reconnect.
