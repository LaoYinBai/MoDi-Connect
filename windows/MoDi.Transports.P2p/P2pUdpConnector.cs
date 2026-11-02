using System.Net.Sockets;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.P2p;

/// <summary>P2P-only raw datagrams. Host confirms the target before dispatch; intent alone is not authorization.
/// No protocol, P2P, discovery probe or authenticated/Ready claim. Current adapter accepts literal IPv4 endpoints.</summary>
public sealed class P2pUdpConnector : ITransport, ITransportConnector
{
    private readonly int _queueCapacity;
    public TransportProviderDescriptor Descriptor { get; }
    public P2pUdpConnector(int maximumSendBytes = 1200, int receiveQueueCapacity = 64)
    {
        if (maximumSendBytes is <= 0 or > 65507 || receiveQueueCapacity is <= 0 or > 256) throw new ArgumentOutOfRangeException(nameof(maximumSendBytes));
        Descriptor = new(TransportProviderId.Parse("transport.p2p"), TransportDeliveryMode.Message, maximumSendBytes); _queueCapacity = receiveQueueCapacity;
    }
    public Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); cancellationToken.ThrowIfCancellationRequested();
        if ((request.ExpectedPeer is { } peer && (!PeerId.TryParse(peer.Value, out _) || peer.Value.Any(char.IsControl))) ||
            (request.Intent == ConnectionIntent.TrustedReconnect && request.ExpectedPeer == null) ||
            request.Generation.Value <= 0 || !Enum.IsDefined(request.Intent)) throw new ArgumentException("Invalid target request");
        var endpoint = P2pEndpoint.Parse(request.Endpoint.Value);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Connect(endpoint); // Sets one exact UDP destination, not a peer/protocol handshake.
            return Task.FromResult<ITransportConnection>(new P2pUdpConnection(socket, Descriptor, _queueCapacity));
        }
        catch { socket.Dispose(); throw; }
    }
}
