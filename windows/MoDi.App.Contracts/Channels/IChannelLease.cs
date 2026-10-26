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
    Task ReleaseAsync(CancellationToken cancellationToken);
}
