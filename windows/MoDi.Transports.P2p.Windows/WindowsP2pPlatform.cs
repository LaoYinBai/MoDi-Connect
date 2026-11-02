using System.Net;
using System.Net.Sockets;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect;

namespace MoDi.Transports.P2p.Windows;
/// <summary>Same WinRT physical operation as the accepted 1.0.8 path: passive enumerate, explicit
/// FromIdAsync to Android GO, then independent UDP. No old trust store, HELLO or background reconnect loop.</summary>
internal sealed class WindowsP2pPlatform : IWindowsP2pPlatform
{
    public async Task<IReadOnlyList<WindowsP2pCandidate>> DiscoverAsync(CancellationToken token)
    {
        var devices = await DeviceInformation.FindAllAsync(WiFiDirectDevice.GetDeviceSelector()).AsTask(token).ConfigureAwait(false);
        return Array.AsReadOnly(devices.Take(256).Select(item => new WindowsP2pCandidate(item.Id, item.Name)).ToArray());
    }
    public async Task<IWindowsP2pPeer> ConnectAsync(string exactDeviceId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Join the native result even on cancellation: an abandoned late WiFiDirectDevice would leak a link.
        var device = await WiFiDirectDevice.FromIdAsync(exactDeviceId).AsTask().ConfigureAwait(false)
            ?? throw new IOException("Selected Wi-Fi Direct device is unavailable");
        try
        {
            token.ThrowIfCancellationRequested();
            if (device.ConnectionStatus != WiFiDirectConnectionStatus.Connected) throw new IOException("Wi-Fi Direct did not connect");
            var address = device.GetConnectionEndpointPairs().Select(pair => pair.RemoteHostName.CanonicalName)
                .FirstOrDefault(value => IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                ?? throw new IOException("Connected Wi-Fi Direct endpoint has no IPv4 address");
            return new Peer(device, address);
        }
        catch { device.Dispose(); throw; }
    }
    private sealed class Peer(WiFiDirectDevice device, string address) : IWindowsP2pPeer
    {
        private int _closed;
        public string RemoteIpv4 => address;
        public bool IsConnected => Volatile.Read(ref _closed) == 0 && device.ConnectionStatus == WiFiDirectConnectionStatus.Connected;
        public ValueTask DisposeAsync() { if (Interlocked.Exchange(ref _closed, 1) == 0) device.Dispose(); return ValueTask.CompletedTask; }
    }
}
