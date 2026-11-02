# Business Channel API — candidate SDK 0.1.19 / ABI epoch 1

Business plugins consume `IChannelFactory` through the ordinary scoped service resolver. They do not import `MoDi.Sessions`, select a socket, discover/connect a transport, supply a Peer/owner/generation, or mutate a registry. The native business command implementation must reserve the **exact confirmed Session** for its host-created business request before Start. A Peer alone never implicitly selects among Sessions.

Declare `channel.factory` service dependency with contract range `^0.1.0`, the business's provided purpose capability, and its real remote capability/version requirements. Declarations constrain requests; they do not authenticate a Peer or authorize a Channel. Native product policy checks the current load, declared purpose and actual negotiated remote requirements. The approved protocol must still grant the exact owned Channel. Current approved 0.1.1 cannot do that and returns unavailable; no transport/legacy fallback is implied.

Inside a C# business instance:

```csharp
factory = await context.Services.AcquireAsync<IChannelFactory>(
    CapabilityId.Parse("channel.factory"), token);
channel = await factory.Service.OpenAsync(
    ChannelId.Parse("example/primary"), CapabilityId.Parse("business.example"),
    ChannelFlowDirection.Duplex, token);
// Send/Receive through channel, using this instance's owned tasks.
// Stop: cancel/join owned work, release this channel, dispose this factory lease.
```

Kotlin uses the same contracts and ownership:

```kotlin
factory = context.services.acquire(CapabilityId.parse("channel.factory"), IChannelFactory::class.java)
channel = factory.service.open(ChannelId.parse("example/primary"),
    CapabilityId.parse("business.example"), ChannelFlowDirection.Duplex)
// Stop: cancel/join owned work, channel.release(), factory.release().
```

Use `OpenMessagesAsync` / `openMessages` when genuine normalized message metadata is required. This explicit facet refuses a protocol without metadata support; a generic service proxy is not cast to obtain it. No consumer invents sequence numbers from packet arrival order. Sequence width is supplied by the approved profile and must be checked by a business requiring a particular space.

Returned Channels are guarded by the same exact business request/Session reservation and live product policy. Revocation blocks cached I/O; it never removes permission to release an already-owned lease. Releasing the factory service lease closes only the Channels allocated in that lease's scope. It cannot close the shared physical transport or another business/Peer. Native reservation removal revokes further I/O/allocation; the business owner must still await Stop to complete its own resource cleanup. Stop failure must block replacement Start.

`BusinessChannelServicesPlugin` is the actual protected `core.channels` implementation in both product compositions, outside the minimal Runtime. Native binding is an application-host operation, not a public plugin permission. Business/plugin UI consumers use the SDK/profile; they never call its native `Bind` method. The existing Audio receiving/sending instances now acquire this public factory and explicitly choose their message/send facet. Native business command/permission orchestration and GUI adoption remain takeover work; genuine new-protocol/device validation is unverified. This candidate contract is not a claim of production protocol support or malicious-code isolation.


## Normalized Channel properties — candidate SDK 0.1.21

`UpdateLocalPropertiesAsync` / `updateLocalProperties` and `WatchPeerPropertiesAsync` / `watchPeerProperties` are optional **approved-protocol consumer ports** on the same owned Channel. Unsupported providers throw; they must not invent metadata, sequence values, a successful handshake or a private fallback. The application defines no serialization, header, packet tag or cryptographic algorithm here. Only the later approved binary/adapter encodes and routes these normalized values.

Updates replace the complete local snapshot. Peer watching emits the current full snapshot then changes; an empty snapshot withdraws previous values. A properties watcher is separate from the one payload reader, and control is bidirectional even on a send/receive-only payload usage. Both are canceled/drained by this exact usage's Release. Factory/native binding guards remain live for metadata as well as payload. Up to 64 unique canonical names, 2048 UTF-16 code units per value and 16 KiB combined UTF-8 text are allowed; values are immutable data, never executable expressions or ownership instructions.

Audio owns its four existing route values, expressed as application properties `audio.route` (`1`–`4`), `audio.route-ack` (the selected value after local outputs are prepared), or `audio.route-error` (`output-unavailable`). These names/values are Audio business semantics, not protocol-core routing logic. An unavailable required output is refused; no silent route fallback occurs. The sender waits for peer output acknowledgement and actual native PCM source readiness before declaring Running. The receiver refuses route mutation on a live usage: change requires Stop, cleanup, Start. Real new-protocol exchange is still unverified; test producers are not production.
