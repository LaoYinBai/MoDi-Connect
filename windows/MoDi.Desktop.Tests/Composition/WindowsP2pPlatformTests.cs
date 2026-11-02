using System.Net;
using System.Net.Sockets;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using MoDi.Transports.P2p;
using MoDi.Transports.P2p.Windows;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;
public sealed class WindowsP2pPlatformTests
{
    [Fact]
    public async Task Discovery_never_calls_native_connect_and_selected_candidate_owns_independent_UDP_and_peer()
    {
        var api = new Native(); var plugin = new WindowsP2pTransportPlugin(api); var host = new PluginRuntimeHost([new(P2pTransportPlugin.Declaration, () => plugin)]);
        await host.InitializeAsync(); Assert.Equal(0, api.Connects);
        var endpoint = Assert.Single(await plugin.DiscoverAsync(default)).Endpoint; Assert.Equal(0, api.Connects);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.ConnectAsync(Request(endpoint) with { ExpectedPeer = default(PeerId) }, default)); Assert.Equal(0, api.Connects);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.ConnectAsync(Request(endpoint) with { ExpectedPeer = null, Intent = ConnectionIntent.TrustedReconnect }, default)); Assert.Equal(0, api.Connects);
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        var selected = TransportEndpoint.Parse(endpoint.Value.Replace("/udp/12345", "/udp/" + port));
        var wire = await plugin.ConnectAsync(Request(selected), default); Assert.Equal("exact-native-device", api.Selected);
        await wire.SendAsync(new byte[] { 4, 5, 6 }, default); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); Assert.Equal(new byte[] { 4, 5, 6 }, (await receiver.ReceiveAsync(timeout.Token)).Buffer);
        await wire.CloseAsync(default); Assert.Equal(1, api.Peer.Disposals); await host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Stopping_joins_late_native_device_result_without_leaking_or_connecting_another_candidate()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Native { BeforeReturn = async () => { entered.SetResult(); await finish.Task; } }; var plugin = new WindowsP2pTransportPlugin(api);
        var host = new PluginRuntimeHost([new(P2pTransportPlugin.Declaration, () => plugin)]); await host.InitializeAsync(); var endpoint = Assert.Single(await plugin.DiscoverAsync(default)).Endpoint;
        var opening = plugin.ConnectAsync(Request(endpoint), default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var stop = plugin.ReleaseAsync(default); finish.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening); await stop.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, api.Peer.Disposals); await host.ShutdownAsync(default);
    }
    private static TransportConnectRequest Request(TransportEndpoint endpoint) => new(PeerId.Parse("expected"), endpoint, ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    private sealed class Native : IWindowsP2pPlatform
    {
        internal Peer Peer = new(); internal int Connects; internal string? Selected; internal Func<Task>? BeforeReturn;
        public Task<IReadOnlyList<WindowsP2pCandidate>> DiscoverAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<WindowsP2pCandidate>>([new("exact-native-device", "candidate")]);
        public async Task<IWindowsP2pPeer> ConnectAsync(string target, CancellationToken token) { Connects++; Selected = target; if (BeforeReturn != null) await BeforeReturn(); return Peer; }
    }
    private sealed class Peer : IWindowsP2pPeer { internal int Disposals; public string RemoteIpv4 => "127.0.0.1"; public bool IsConnected => Disposals == 0; public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; } }
}
