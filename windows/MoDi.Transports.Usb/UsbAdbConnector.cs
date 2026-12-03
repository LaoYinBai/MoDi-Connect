using System.Globalization;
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
    private readonly TimeSpan _handshakeTimeout;
    private static readonly Regex Target = new(@"\Aadb://([A-Za-z0-9][A-Za-z0-9._-]{0,127})/tcp/([1-9][0-9]{0,4})\z", RegexOptions.CultureInvariant);
    public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("transport.usb"), TransportDeliveryMode.ByteStream, 65536);
    public UsbAdbConnector(int serverPort, int expectedServerVersion, TimeSpan? handshakeTimeout = null)
    {
        if (serverPort is < 1 or > 65535 || expectedServerVersion is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(serverPort));
        _serverPort = serverPort; _expectedVersion = expectedServerVersion;
        _handshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(8);
        if (_handshakeTimeout <= TimeSpan.Zero || _handshakeTimeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(handshakeTimeout));
    }
    public static (string Serial, int Port) ValidateTarget(TransportConnectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if ((request.ExpectedPeer is { } peer && (!PeerId.TryParse(peer.Value, out _) || peer.Value.Any(char.IsControl))) ||
            (request.Intent == ConnectionIntent.TrustedReconnect && request.ExpectedPeer == null) ||
            request.Generation.Value <= 0 || !Enum.IsDefined(request.Intent)) throw new ArgumentException("Invalid target request");
        var match = Target.Match(request.Endpoint.Value ?? string.Empty);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var port) || port > 65535) throw new ArgumentException("Exact confirmed adb://serial/tcp/port required");
        return (match.Groups[1].Value, port);
    }
    public static TransportEndpoint BindInvitationEndpoint(TransportEndpoint hint, string selectedSerial)
    {
        const string prefix = "usb://loopback/tcp/";
        var value = hint.Value;
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(value.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535 ||
            !value.AsSpan(prefix.Length).SequenceEqual(port.ToString(CultureInfo.InvariantCulture)))
            throw new ArgumentException("Invalid USB invitation endpoint", nameof(hint));

        var endpoint = TransportEndpoint.Parse($"adb://{selectedSerial}/tcp/{port.ToString(CultureInfo.InvariantCulture)}");
        var validated = ValidateTarget(new(null, endpoint, ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1)));
        if (!string.Equals(validated.Serial, selectedSerial, StringComparison.Ordinal))
            throw new ArgumentException("Invalid USB device selection", nameof(selectedSerial));
        return endpoint;
    }

    public static Task<int> QueryServerVersionAsync(int serverPort, CancellationToken token) => AdbSmartSocket.ReadVersionAsync(serverPort, token);
    public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); var (serial, port) = ValidateTarget(request);
        // Pure socket query: unlike invoking an incompatible adb client, this cannot automatically restart a shared daemon.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_handshakeTimeout);
        try
        {
            if (await AdbSmartSocket.ReadVersionAsync(_serverPort, deadline.Token).ConfigureAwait(false) != _expectedVersion)
                throw new IOException("Incompatible ADB server; not selecting a device or restarting the server");
            var client = await AdbSmartSocket.OpenServiceAsync(_serverPort, serial, port, deadline.Token).ConfigureAwait(false);
            try { deadline.Token.ThrowIfCancellationRequested(); return new UsbStreamConnection(client, Descriptor); }
            catch { client.Dispose(); throw; }
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("ADB service handshake timed out; server left unchanged", error); }
    }
}
