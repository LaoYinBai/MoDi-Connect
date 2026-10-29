using System.Net;
using System.Net.Sockets;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Lan;

/// <summary>LAN-only raw datagrams. Host confirms the target before dispatch; intent alone is not authorization.
/// No protocol, P2P, discovery probe or authenticated/Ready claim. Current adapter accepts literal IPv4 endpoints.</summary>
public sealed class LanUdpConnector : ITransport, ITransportConnector
{
    private readonly int _queueCapacity;
    public TransportProviderDescriptor Descriptor { get; }
    public LanUdpConnector(int maximumSendBytes = 1200, int receiveQueueCapacity = 64)
    {
        if (maximumSendBytes is <= 0 or > 65507 || receiveQueueCapacity is <= 0 or > 256) throw new ArgumentOutOfRangeException(nameof(maximumSendBytes));
        Descriptor = new(TransportProviderId.Parse("transport.lan"), TransportDeliveryMode.Message, maximumSendBytes); _queueCapacity = receiveQueueCapacity;
    }
    public Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); cancellationToken.ThrowIfCancellationRequested();
        if (!PeerId.TryParse(request.ExpectedPeer.Value, out _) || request.ExpectedPeer.Value.Any(char.IsControl) ||
            request.Generation.Value <= 0 || !Enum.IsDefined(request.Intent)) throw new ArgumentException("Invalid target request");
        var endpoint = ParseEndpoint(request.Endpoint);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Connect(endpoint); // Sets one exact UDP destination, not a peer/protocol handshake.
            return Task.FromResult<ITransportConnection>(new LanUdpConnection(socket, Descriptor, _queueCapacity));
        }
        catch { socket.Dispose(); throw; }
    }
    private static IPEndPoint ParseEndpoint(TransportEndpoint endpoint)
    {
        if (!Uri.TryCreate(endpoint.Value, UriKind.Absolute, out var uri) || uri.Scheme != "udp" || uri.Port is <= 0 or > 65535 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath is not "" and not "/" ||
            !IPAddress.TryParse(uri.Host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("LAN currently requires an exact udp://IPv4:port endpoint");
        return new(address, uri.Port);
    }
}
