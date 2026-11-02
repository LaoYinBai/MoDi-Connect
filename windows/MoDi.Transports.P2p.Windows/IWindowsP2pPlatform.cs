namespace MoDi.Transports.P2p.Windows;
internal sealed record WindowsP2pCandidate(string DeviceId, string? DisplayName);
internal interface IWindowsP2pPeer : IAsyncDisposable
{
    string RemoteIpv4 { get; }
    bool IsConnected { get; }
}
internal interface IWindowsP2pPlatform
{
    Task<IReadOnlyList<WindowsP2pCandidate>> DiscoverAsync(CancellationToken token);
    Task<IWindowsP2pPeer> ConnectAsync(string exactDeviceId, CancellationToken token);
}
