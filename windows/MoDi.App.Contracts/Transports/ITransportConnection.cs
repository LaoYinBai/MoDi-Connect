using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Transports;

/// <summary>Successful local transfer only; never a remote delivery/application acknowledgement.</summary>
public sealed record TransportSendReceipt
{
    public TransportSendReceipt(int bytesTransferred)
    {
        if (bytesTransferred < 0) throw new ArgumentOutOfRangeException(nameof(bytesTransferred));
        BytesTransferred = bytesTransferred;
    }
    public int BytesTransferred { get; }
}

/// <summary>
/// Physical connection owned by transport/resource host, never handed to business plugins.
/// Message mode preserves a message per item; ByteStream has no message boundary guarantee.
/// Send awaits local transfer/backpressure; errors/cancellation throw and cannot report success.
/// Caller retains send buffer until completion; receive memory remains valid for its item lifetime.
/// Closing succeeds only after owned I/O is quiescent; cancellation alone is not closure.
/// </summary>
public interface ITransportConnection
{
    ConnectionId Id { get; }
    TransportProviderDescriptor Descriptor { get; }
    TransportConnectionState State { get; }
    Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
    Task CloseAsync(CancellationToken cancellationToken);
}
