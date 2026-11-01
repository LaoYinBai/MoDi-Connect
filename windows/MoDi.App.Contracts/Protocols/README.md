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

The source tree currently approves Protocol 0.1.1. Build verification checks vendored/resolved
NuGet/JVM bytes and legal/provenance metadata; the plugin executes the actual public binary codec
with bounded local bytes. This self-check does not connect, send HELLO, authenticate or grant channels.
The explicitly supported profile reports `protocol.legacy-codec` only and refuses NextCore session
creation with `APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION`. It never wraps legacy HELLO as a new
authenticated identity or adds an application-private header/envelope to fake multiplexing.

Current tests prove rejection, target/generation/owner checks, bootstrap and failure ownership. They
do not prove a new wire handshake, cryptography, cross-device channels, ART/R8 or real streaming.
The application's pairing/invitation producer and final native session/channel consumer integration
remain subsequent takeover consumers; keep them behind the same explicit capability gate.

## Next approved delivery

Deliver versioned NuGet/JVM artifacts, public APIs, source/vector identities, file sizes/SHA-256,
license/distribution approval and shared positive/negative vectors. Required semantics include peer
identity/revocation, two-party Session and connection-generation binding, channel/direction/sequence,
compatible capabilities, scoped close/recovery, concurrency limits and companion-install coordination.
No key, credential, private source or guessed wire algorithm belongs in this SDK documentation.

Map those APIs inside the protocol plugin and update artifact references/approval metadata and
vectors. Kernel, transport implementations, Audio and UI must not begin decoding protocol messages.
Actual binary APIs are not delivered yet: a thin mapping and integration debugging may still be
needed; replacing one DLL/JAR without any adapter work is not promised. Candidate APIs are reviewed
again against actual consumers before the takeover is closed, not silently treated as stable SDK.
