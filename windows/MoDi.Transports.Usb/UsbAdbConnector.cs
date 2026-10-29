using System.Text.RegularExpressions;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Usb;

/// <summary>PC client to an explicit Android loopback service through a host-owned ADB endpoint.
/// Core confirms the serial before dispatch. Endpoint/intent are not authenticated peer identity.</summary>
public sealed class UsbAdbConnector : ITransport, ITransportConnector
{
    private readonly int _serverPort, _expectedVersion;
    private static readonly Regex Target = new(@"\Aadb://([A-Za-z0-9][A-Za-z0-9._-]{0,127})/tcp/([1-9][0-9]{0,4})\z", RegexOptions.CultureInvariant);
    public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("transport.usb"), TransportDeliveryMode.ByteStream, 65536);
    public UsbAdbConnector(int serverPort, int expectedServerVersion)
    {
        if (serverPort is < 1 or > 65535 || expectedServerVersion is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(serverPort));
        _serverPort = serverPort; _expectedVersion = expectedServerVersion;
    }
    public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request); cancellationToken.ThrowIfCancellationRequested();
        if (!PeerId.TryParse(request.ExpectedPeer.Value, out _) || request.ExpectedPeer.Value.Any(char.IsControl) ||
            request.Generation.Value <= 0 || !Enum.IsDefined(request.Intent)) throw new ArgumentException("Invalid target request");
        var match = Target.Match(request.Endpoint.Value ?? string.Empty);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var port) || port > 65535) throw new ArgumentException("Exact confirmed adb://serial/tcp/port required");
        // Pure socket query: unlike invoking an incompatible adb client, this cannot automatically restart a shared daemon.
        if (await AdbSmartSocket.ReadVersionAsync(_serverPort, cancellationToken).ConfigureAwait(false) != _expectedVersion)
            throw new IOException("Incompatible ADB server; not selecting a device or restarting the server");
        var client = await AdbSmartSocket.OpenServiceAsync(_serverPort, match.Groups[1].Value, port, cancellationToken).ConfigureAwait(false);
        try { cancellationToken.ThrowIfCancellationRequested(); return new UsbStreamConnection(client, Descriptor); }
        catch { client.Dispose(); throw; }
    }
}
