using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Transports;

public enum TransportDeliveryMode { Message, ByteStream }
public enum TransportConnectionState { Connecting, Connected, Closing, Closed, Failed }
public enum ConnectionIntent { ExplicitTarget, QrConfirmedTarget, TrustedReconnect }

public sealed record TransportProviderDescriptor
{
    public TransportProviderDescriptor(TransportProviderId id, TransportDeliveryMode deliveryMode, int maximumSendBytes)
    {
        if (!TransportProviderId.TryParse(id.Value, out _)) throw new ArgumentException("Invalid provider", nameof(id));
        if (!Enum.IsDefined(deliveryMode)) throw new ArgumentOutOfRangeException(nameof(deliveryMode));
        if (maximumSendBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumSendBytes));
        Id = id; DeliveryMode = deliveryMode; MaximumSendBytes = maximumSendBytes;
    }
    public TransportProviderId Id { get; }
    public TransportDeliveryMode DeliveryMode { get; }
    public int MaximumSendBytes { get; }
}

/// <summary>Reachability observation only. Endpoint/display text is never authenticated peer identity.</summary>
public sealed record TransportObservation(TransportEndpoint Endpoint, string? DisplayName);

/// <summary>
/// Host supplies an already selected target. Intent is diagnostic, not a permission token;
/// the host must verify its authorization before dispatching. No address-family/LAN assumption.
/// </summary>
public sealed record TransportConnectRequest(PeerId? ExpectedPeer, TransportEndpoint Endpoint,
    ConnectionIntent Intent, ExecutionGeneration Generation);

public interface ITransport
{
    TransportProviderDescriptor Descriptor { get; }
}

/// <summary>Optional passive role. Must not pair, connect or probe by establishing a session.</summary>
public interface ITransportDiscovery
{
    Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken cancellationToken);
}

public interface ITransportConnector
{
    Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken);
}

public interface ITransportListener
{
    IAsyncEnumerable<ITransportConnection> AcceptAsync(CancellationToken cancellationToken);
}
