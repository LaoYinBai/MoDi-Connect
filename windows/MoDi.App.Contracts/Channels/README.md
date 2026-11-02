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
