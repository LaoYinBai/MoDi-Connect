using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Channels;

/// <summary>
/// A host-bound logical business usage. No socket, provider implementation or physical close authority.
/// Release waits for this binding only. Duplicate release must be safe; stale/revoked usage must fail.
/// Send completion is local accepted transfer, not remote acknowledgement; errors remain observable.
/// Actual wire capability and authorization are mandatory before the host grants a lease.
/// </summary>
public interface IChannelLease
{
    BusinessInstanceId OwnerId { get; }
    SessionId SessionId { get; }
    ChannelId ChannelId { get; }
    ExecutionGeneration Generation { get; }
    Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
    /// <summary>Optional approved protocol feature. Replaces this direction's complete application metadata;
    /// completion is local acceptance, not remote business readiness. Never modifies physical transport.</summary>
    Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken cancellationToken) => throw new NotSupportedException("Channel properties unavailable");
    /// <summary>Current full peer snapshot followed by changes, separately from the one payload reader.
    /// Bidirectional control even for send/receive-only payload usages. Must observe this usage's revocation.</summary>
    IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync(CancellationToken cancellationToken) => throw new NotSupportedException("Channel properties unavailable");
    Task ReleaseAsync(CancellationToken cancellationToken);
}
