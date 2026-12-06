# NextCore protocol consumer boundary (candidate)

This is the application's consumer contract, not a wire protocol specification. Source signatures
are authoritative: [C#](IProtocolControl.cs),
[Kotlin](../../../android/core-contracts/src/main/kotlin/com/modi/connect/core/protocols/IProtocolControl.kt).
Only the protocol plugin references owner-approved binary artifacts. Business plugins use
`IChannelLease`/optional `IChannelMessageLease`; transports only carry bytes.

## Authority and ownership

- `IProtocolControl`, `IProtocolConnectionUsage` and `IProtocolSessionLease` are native `IHostControl`
  profiles, not ordinary published services. The marker denies accidental publication; it grants
  no authority or malicious-code sandbox. The native product chooses the approved implementation.
- `IProtocolStatus` is a borrowed read-only capability (`protocol.status`, contract 0.1.0).
  Its scoped proxy does not expose the underlying native control implementation.
- `ProtocolSessionBinding` identifies exactly two app peers, a Session, Connection and connection
  generation. IDs, names, IPs, discovery claims and `TransportBound` are correlation, not identity
  evidence. Only an approved binary's verified result may establish authentication.
- A byte usage belongs to one plugin load (`OwnerId`) and binding. It exposes send/receive and
  release of that usage only. It never exposes a Socket, provider implementation or physical close.
  Descriptor delivery mode distinguishes message and byte stream without a four-link enum.
- Failed `OpenSession` leaves ownership with the caller, which must release its own allocation.
  Successful return transfers that usage to this Session. Session close may close its children and
  release its usage; other Sessions/usages on the shared physical connection remain independent.
- Native `OpenChannel` receives the exact owner/business request, channel, purpose, direction and
  owned resource scope. A business Stop releases its own channel/binding, not the Session master.
  Sequence metadata may only reflect approved negotiated wire evidence; never arrival order.
- `IsCurrentAuthenticated(binding)` queries the approved live implementation, not a caller-built
  snapshot. Revocation, closed connection, changed peer or generation invalidate its result.
  `Authenticated` is distinct from remote capability satisfaction and business readiness.

## Current approved artifact

### Native byte-use ownership

`ConnectionLeasePool.ConnectionOwner.AcquireProtocolUsageAsync` / `acquireProtocolUsage` binds a
real registered physical connection to the registry's exact local/remote Peer, Session and binding
generation. It grants one native protocol I/O owner per physical lifetime, never one reader per
business. Writes are serialized and a second concurrent reader is rejected. The older opaque frame
scheduler cannot run alongside that protocol owner. A failed attempt needs cleanup/new physical
ownership; it cannot reuse the same byte engine with an ambiguous old generation.

This port is not authentication. Only the approved protocol may grant a business Channel. The protocol
usage and every business usage have separate resource scopes: releasing one leaves other usages
alive. Last release/native shutdown closes the transport, cancels and drains owned I/O, then clears
bindings; a failed close retains failure and forbids reuse. Cancellation of an await does not abandon
the retained close task. Protocol/session consumers and production entry adoption are later takeover
slices; existence of this handle alone does not mean a real peer/session has been authenticated.

The source tree currently approves Protocol 0.1.1. Build verification checks vendored/resolved
NuGet/JVM bytes and legal/provenance metadata; the plugin executes the actual public binary codec
with bounded local bytes. This self-check does not connect, send HELLO, authenticate or grant channels.
The explicitly supported profile reports `protocol.legacy-codec` only and refuses NextCore session
creation with `APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION`. It never wraps legacy HELLO as a new
authenticated identity or adds an application-private header/envelope to fake multiplexing.

Current tests prove rejection, target/generation/owner checks, bootstrap and failure ownership. They
do not prove a new wire handshake, cryptography, cross-device channels, ART/R8 or real streaming.
The native pairing/invitation consumer, confirmed-target/listener dispatcher, three-entry pairing commands (`IPairingAdmissionCommands` for QR, SAS, PAKE and active `DisconnectSessionAsync`/`disconnectSession` in `LongTerm` and fixed-24h `Temporary` modes), per-Channel `allowedProviders` transport-subset policies (`IChannelFactory`), multi-path candidate attachment (`IProtocolSessionMultiPathControl` and `ProtocolSessionSnapshot.ActivePaths`), and session/channel broker use these profiles inside `NextCoreProductComposition`; default-build `0.2.0` promotion remains behind explicit capability and owner approval gates.

### Native authentication consumer

`MoDi.Sessions.ProtocolSessionOwner` / Android `sessions.ProtocolSessionOwner` uses a real pool byte
usage and creates its own two-party topology handle. Its caller must first obtain the physical owner
through confirmed-target/listener policy. It never performs discovery, connection or wire decoding.
Successful admission requires the exact owned binding, an Authenticated snapshot **and** the protocol's
current live authority. A cached snapshot cannot override revocation. Missing/bad admission releases
only the newly owned connection/topology; errors during cleanup remain observable, not Closed.
Failure before byte acquisition leaves the original registered physical owner with its caller;
the consumer never closes a foreign connection merely because admission was attempted.

The native consumer owns `IProtocolSessionLease.WatchAsync` / `watch()` so connection-generation,
identity or authority revocation is not inferred from UI polling. Producers supply validated current
state/capability changes for this binding, terminate on close and honor subscriber cancellation; they
must not run consumers under internal locks or turn subscriber cancellation into Session close.
Owner close first cancels/joins initialization and its state reader, invokes the exact-binding
companion revocation hook, closes the protocol lease, releases its byte usage and removes its own
topology only after convergence. The state reader signals a retained close task without joining
itself. Caller cancellation does not abandon owned cleanup.

`NextCoreProductComposition` integrates these native consumers alongside `ConfirmedConnectionDispatcher`,
`BusinessChannelServicesPlugin` and `PluginCompanionExchange`. Controlled test leases prove the
application contract, while isolated `0.2.0-alpha.1` (`wire 2.0` / `API 1` / `ABI 1`) candidate builds
verify real native QR admission (`entry = 1`), durable authorized reconnect (`entry = 4`), generalized
multi-channel (`SendOnly` / `ReceiveOnly` / `Duplex`), and `IProtocolCompanionSession` exchange.

### Business Channel binding

The native session owner now brokers `OpenChannelAsync` / `openChannel` using a host-created business
request and its own resource scope. It reserves topology (not business Ready), acquires a separate
physical usage, awaits the approved protocol channel, verifies owner/Session/Channel/generation and
returns only the SDK Channel surface. Wrong peer scopes are rejected before protocol calls. A foreign
returned identity grants **no release authority**: only local reservations/usages are undone and the
owning protocol session is quarantined; an unchecked handle is never disposed as convenient cleanup.

Send-only/receive-only direction is enforced before I/O. Raw and structured receive views share one
consumer slot. `IChannelMessageLease` is present only when the actual protocol supplied that facet;
payload/sequence are forwarded without invented sequence numbers. Stale/live-revoked handles fail.
Release cancels/joins this channel's I/O, releases this protocol channel and business usage, then
detaches this exact business generation. It never closes the shared Session. Failed cleanup retains
the binding; a completed old generation cannot detach its replacement. Whole Session close joins
pending opens and drains all of its Channels before closing its protocol lease/byte usage.

The product/service-resolver wiring still follows this consumer slice. In particular, service
creation must be truly asynchronous when it negotiates a Channel; no synchronous blocking wrapper
may fake an already granted lease. An ordinary resolver proxy typed as `IChannelLease` need not keep
an optional message facet, so the audio/provider integration must select a supported explicit service
contract rather than assuming a cast survives that proxy. These are application integration gates
before handing off the next protocol, not claims that production audio has migrated already.

## Protected Session plugin integration

The native product composition now supplies the actual approved protocol instance, its host load
identity and the companion-revocation hook to `core.sessions` (`SessionDirectoryPlugin`). Its
`CoreSessionLifecycle` stores ownership entries, not a second copy of authenticated state. Each
pending/active attempt receives a separately releasable child scope; the registry is bounded at 128.
A single owned cleanup loop reaps terminated sessions and returns their parent slots. Failed cleanup
is retained per entry and surfaced as Failed; it cannot prevent a different device's own cleanup.

The native `OpenRegisteredConnectionAsync` / `openRegisteredConnection` consumer does **not** obtain
or probe a transport. Its caller must dispatch an already confirmed target or authorized listener.
Read-only directory services do not export this control surface. Product tests using the actual
approved 0.1.1 binary prove missing-session admission sends/receives nothing and cleans its attempt
while core bootstrap remains available; controlled test protocol leases prove concurrent devices,
pending-auth shutdown and repeated lifetimes. None of these tests claims a new approved handshake.

The companion revocation cleanup remains idempotent even after its management port has shut down;
new install requests stay rejected. Default builds remain locked to `0.1.1` (`protocol.legacy-codec`
only) until explicit owner promotion of `0.2.0` (`releaseApproved = true`).

## Next approved delivery

Deliver versioned NuGet/JVM artifacts, public APIs, source/vector identities, file sizes/SHA-256,
license/distribution approval and shared positive/negative vectors. Required semantics include peer
identity/revocation, two-party Session and connection-generation binding, channel/direction/sequence,
compatible capabilities, scoped close/recovery, concurrency limits and companion-install coordination.
No key, credential, private source or guessed wire algorithm belongs in this SDK documentation.

Map those APIs inside the protocol plugin and update artifact references/approval metadata and
vectors. Kernel, transport implementations, Audio and UI must not begin decoding protocol messages.
Local `0.2.0-alpha.1` (`wire 2.0`, API `1`, ABI `1`) development candidates provide native admission,
framing, multi-channel (`SendOnly`/`ReceiveOnly`/`Duplex` + normalized channel properties) and
`IProtocolCompanionSession` APIs for isolated candidate/integration consumers, while the default
production profile remains `0.1.1` (`releaseApproved = false` on `0.2.0-alpha.1`) and lacks a NextCore
Session. Activation as the default shipping profile requires owner promotion of the reproducible
artifact, its explicit adapter, and live device validation.

## Invitation / pairing consumer profile (SDK 0.1.13)

`IProtocolPairingControl` is another native-only profile, not an ordinary business service. The approved adapter alone serializes a presentation and locally parses it. Creating an invitation receives a caller-owned issuer scope; issuer keys/tasks/state must expire and revoke with that scope. Parsed `ProtocolInvitationTarget` is **target selection only**, never an authenticated Peer/Session or permission to auto-connect. Session admission must independently authenticate the exact expected Peer. No application-private QR JSON, credentials or wire envelope is introduced.

The actual protected connection dispatcher consumes the profile: current caller, explicit feature `protocol.invitations`, bounded presentation (64 KiB UTF-8), bounded lifetime (at most ten minutes), and 1–8 distinct registered generic provider endpoints. An owned returned invitation releases only its issuer scope. The UI consumer must release the previous issuer before refreshing and pass a selected parsed endpoint through the same owner-bound target confirmation/connection path. It must not log presentation bodies. The existing approved 0.1.1 bridge explicitly refuses both methods; test producers are not shipped or granted real authentication.

`ConfirmInvitationAsync` / `confirmInvitation` checks that the selected endpoint came from the parsed document, then records a caller-owned, expiring target in the Peer directory. The dispatcher binds the confirmation to a digest of the exact presentation. The host-only `IProtocolInvitationAdmissionUsage` exposes the presentation to the approved adapter during provisional admission and drops it when that usage quiesces. Invitation and Session feature contracts use version 0.1.0. The dispatcher checks the advertised contract versions before parser or transport calls.

After a successful Android invitation connection, the audio screen releases its selected presentation.
Any later trusted reconnect is governed by the retained target and current authorization.
The companion Session control profile and `0.1.27` authorization/recovery facets are described below.

## Authenticated companion Session profile (SDK 0.1.14)

`IProtocolCompanionSession` is an optional native facet of an approved `IProtocolSessionLease`, never a published business service. Its binding must equal the exact live authenticated Session. `plugin.install-coordination` contract 0.1.0 must actually be negotiated before the native owner exposes it. The binary/adapter owns encoding, control-message replay/order and demultiplexing; this SDK defines no wire IDs, envelope, keys or serialization. Current 0.1.1 cannot create such a Session and supplies no fake profile.

A request carries a nonempty request ID, exact binding, selected companion plugin, explicit supported source and bounded versioned capability requirements. Receipt is **not consent**. The actual native management backend attaches `PluginCompanionExchange` through the protected Session plugin's authentication callback. Its Session-owned reader feeds the existing consent/review/exact-package-confirmation coordinator; a separate owned, throttled state task relays phase changes. A foreign binding or uncorrelated state quarantines this coordination route, not another Session/business. Backend shutdown cancels/joins routes before closing management; Session revocation closes its route then cancels/drains only its exact coordinator requests.

Outbound request IDs are retained for the route, including ambiguous send failures; there is no automatic resend or consent replay. Remote decisions are reported remote-half state, not a local Channel/Ready grant. Actual local capability publication and withdrawal reconcile AwaitingCapability/Ready, rather than latching installation success. Application UI mounting, business capability-version publication/negotiation, the real approved binary and cross-device exchange still require their respective takeover/protocol gates. `GetCompanionSession` is native borrowed authority, never handed to ordinary plugins or allowed to close a foreign Session.

## First-connection identity admission (candidate SDK 0.1.17)

`IProtocolAdmissionControl` is an optional **native** approved-binary profile. It solves the first incoming/explicit-target case without inventing a remote Peer or allocating a Session before identity is established. `ProtocolAdmissionBinding` correlates local Peer, optional expected Peer constraint, exact physical connection, unique attempt generation and incoming/outgoing role. None is authentication evidence by itself.

The actual protected connection dispatcher accepts only a live caller's owned explicit confirmation, or an explicitly authorized native listener. Passive discovery never calls admission or Connect. An absent expected Peer is permitted for explicit physical selection, **not** trusted automatic reconnect. Unknown identity requires both `protocol.admission` and `protocol.sessions` contract 0.1.0 before any connector/listener effect. Current approved 0.1.1 explicitly refuses; the test provider is never production.

The Session plugin owns provisional single-reader/serialized-writer I/O. Only the approved implementation authenticates and returns a live admission lease with the exact attempt binding and verified remote identity. A foreign binding confers no release authority. A local/self or mismatched expected identity is refused. The consumer cancels and joins all provisional I/O before registering the real Peer/connection and creating a two-party Session. `BindSession` is one-shot: preserve buffered/authenticated state **inside** the approved implementation, then map it to the real Session byte usage. Existing exact-binding and live protocol-authority checks remain mandatory. This contract specifies no handshake, wire IDs, crypto, serialized state or new protocol binary.

Successful bind transfers approved internal state to the returned Session. Closing the provisional lease afterward must not close that Session or its usage. Failure drains provisional work, closes only the newly owned wire, and retains cleanup failure. Native listener shutdown joins pending admission and buffered physical handles, while previously transferred Sessions keep independent core ownership. Duplicate listeners are refused; ordinary identity rejection is bounded diagnostic state, not a global runtime failure. Missing protocol never reports Authenticated/Ready. Native OS/P2P stability and real approved-protocol device tests remain separate gates.

## Local capability publication (candidate SDK 0.1.18)

`IProtocolLocalCapabilities` is a native facet of the exact approved Session lease, not a service resolver or direct registry reference. The product authentication callback awaits the first full local publication before delivering the Session to business orchestration, then a Session-owned task checks for changes at a one-second interval. Updates replace the complete snapshot; an empty list withdraws previous publications. Completion means local protocol processing, not peer acceptance, Channel permission or business Ready. The approved implementation owns negotiation, encoding and remote capability events.

Native `PluginRuntimeHost.GetPublishedCapabilities` / `getPublishedCapabilities` reads the actual current, initialized, active service publications, including actual withdrawal while a plugin root remains initialized. Static `ProvidedCapabilities`, an installed package, and the package's Version do not provide a contract version. Ambiguous multiple providers of the same capability are omitted, matching the resolver's refusal to select one implicitly. The local companion coordinator consumes this same source. Business plugins publish their declared versioned business capability through the normal typed service mechanism. The protected Audio roots now publish `IBusinessCapability.GetContract` with business contract 0.1.0, independently of plugin/App version. This metadata states implemented contract support, not current capture permission, device readiness or a Channel grant. Native business command/permission orchestration remains a separate actual consumer gate.

Initial publication is cancellable and joined by Session close. Later publication failures revoke/close only that Session and are observable; there is no hidden retry or permanently cached Ready. Snapshot size is bounded and identifiers/duplicates are checked before passing it to the approved profile. The current 0.1.1 artifact cannot create a NextCore Session and never implements fake negotiation. This interface defines no wire format or protocol algorithm. The source contract, actual production callback, controlled test provider, and real future protocol/device evidence are distinct.

## Authorization mode, invitation admission usage and recovery phase (candidate SDK 0.1.27)

- `ProtocolAuthorizationMode` (`LongTerm`, `Temporary`) and `IProtocolAuthorizationStatus`
  (`GetCurrentAuthorizationMode(ProtocolSessionBinding)` / `getCurrentAuthorizationMode`, defined in
  [C#](IProtocolControl.cs) and
  [Kotlin](../../../android/core-contracts/src/main/kotlin/com/modi/connect/core/protocols/IProtocolControl.kt))
  expose host-only `IHostControl` inspection of the live Session lease's verified authorization mode
  on an exact `ProtocolSessionBinding`. `ProtocolSessionOwner` records long-term reconnect eligibility
  only when `GetCurrentAuthorizationMode` returns `ProtocolAuthorizationMode.LongTerm` on an
  authenticated binding; discovery observations and caller-supplied Peer IDs never elevate mode.
- `IProtocolInvitationAdmissionUsage` (`GetInvitationPresentation()` / `getInvitationPresentation()`,
  defined in [C#](IProtocolAdmissionControl.cs) and
  [Kotlin](../../../android/core-contracts/src/main/kotlin/com/modi/connect/core/protocols/IProtocolAdmissionControl.kt))
  narrows invitation presentation access to the provisional `IProtocolAdmissionUsage` lifetime during
  `IProtocolAdmissionControl.AdmitAsync` / `admit`, dropping presentation access once provisional I/O
  drains prior to `BindSessionAsync` / `bindSession`.
- `ProtocolSessionPhase.Recovering` distinguishes in-progress Session recovery from `Authenticated`,
  `Closing`, `Closed`, `Revoked` and `Failed` without claiming active channel readiness or revoking
  independent Sessions sharing a physical transport.

## SAS/PAKE admission usages, fixed 24-hour temporary deadline and multi-path session control (candidate SDK 0.1.29)

- `IProtocolSasAdmissionUsage` and `IProtocolPakeAdmissionUsage` (defined in
  [C#](IProtocolAdmissionControl.cs) and
  [Kotlin](../../../android/core-contracts/src/main/kotlin/com/modi/connect/core/protocols/IProtocolAdmissionControl.kt))
  supply provisional SAS mode (`entry = 2`) and redacted PAKE prover parameters/secret (`entry = 3`)
  only during `IProtocolAdmissionControl.AdmitAsync` / `admit`, clearing secret access before `BindSession`.
  `ProtocolInvitationTarget.AuthorizationMode` surfaces previewed QR mode (`LongTerm` vs `Temporary`).
- `IProtocolAuthorizationStatus.GetTemporaryDeadlineMonotonicUs` / `getTemporaryDeadlineMonotonicUs`
  reports the fixed 24-hour monotonic deadline stamped on the first verified `Temporary` reconnect
  (`null` on the initial continuous `Temporary` session before any verified reconnect).
- `IProtocolSessionMultiPathControl` (`AttachPathAsync` / `attachPath`, `DetachPathAsync` / `detachPath`,
  `RequestRekeyAsync` / `requestRekey`) attaches additional owner-bound, single-reader `IProtocolConnectionUsage`
  paths (`MaximumSendBytes >= 296`) to an authenticated `0.2.0` Session and projects native-verified
  schedulable paths onto `ProtocolSessionSnapshot.ActivePaths` (`ProtocolVerifiedPathSnapshot`). Dropping
  one physical path while another verified path remains active revokes only the lost path (`RevokePath`)
  and preserves continuous Session and Channel readiness without consuming full-Session recovery budgets.
