using System.Net;
using System.Net.Sockets;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Transports.Lan;
using Xunit;

namespace MoDi.Transports.Bluetooth.Tests;

public sealed class BluetoothListenerTests
{
    [Fact]
    public async Task Listener_failure_closes_only_Bluetooth_resources_and_keeps_LAN_usable()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var lan = await new LanUdpConnector().ConnectAsync(new(PeerId.Parse("fixture.peer"), TransportEndpoint.Parse($"udp://127.0.0.1:{port}"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1)), token);
        var server = new Server { FailAfterFirst = true }; var plugin = new BluetoothTransportPlugin(() => server); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(BluetoothTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync();
        try
        {
            using var phone = new TcpClient(); await phone.ConnectAsync(IPAddress.Loopback, server.Port, token);
            await using var accepts = plugin.AcceptAsync(token).GetAsyncEnumerator(token); Assert.True(await accepts.MoveNextAsync()); var child = accepts.Current;
            server.FailRequested.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => accepts.MoveNextAsync().AsTask());
            await plugin.ReleaseAsync(token); Assert.Equal(TransportConnectionState.Closed, child.State);
            Assert.Equal(TransportConnectionState.Connected, lan.State);
            await lan.SendAsync(new byte[] { 4, 6, 8 }, token); var packet = await udp.ReceiveAsync(token);
            Assert.Equal(new byte[] { 4, 6, 8 }, packet.Buffer);
        }
        finally { await host.ShutdownAsync(default); await lan.CloseAsync(default); }
    }
    [Fact]
    public async Task Startup_is_passive_shutdown_unblocks_accept_and_transport_cannot_hot_unload()
    {
        var server = new Server(); var plugin = new BluetoothTransportPlugin(() => server); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(BluetoothTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync();
        Assert.Equal(0, server.Accepts); Assert.False(plugin is ITransportConnector);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeactivateExternalAsync(BluetoothTransportPlugin.Declaration.Id, default));
        await using var reader = plugin.AcceptAsync(default).GetAsyncEnumerator(); var pending = reader.MoveNextAsync().AsTask();
        await server.Accepting.Task.WaitAsync(TimeSpan.FromSeconds(3)); await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(await pending); Assert.True(server.Stopped);
    }
    [Fact]
    public async Task One_accepted_stream_close_leaves_another_stream_usable()
    {
        var server = new Server(); var plugin = new BluetoothTransportPlugin(() => server); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(BluetoothTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync();
        try
        {
            using var one = new TcpClient(); using var two = new TcpClient(); await one.ConnectAsync(IPAddress.Loopback, server.Port); await two.ConnectAsync(IPAddress.Loopback, server.Port);
            await using var accepts = plugin.AcceptAsync(default).GetAsyncEnumerator(); Assert.True(await accepts.MoveNextAsync()); var first = accepts.Current;
            Assert.True(await accepts.MoveNextAsync()); var second = accepts.Current; await first.CloseAsync(default);
            Assert.Equal(TransportConnectionState.Connected, second.State); await second.SendAsync(new byte[] { 8, 9 }, default);
            var bytes = new byte[2]; using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await two.GetStream().ReadExactlyAsync(bytes, deadline.Token); Assert.Equal(new byte[] { 8, 9 }, bytes);
            await host.ShutdownAsync(default); Assert.Equal(TransportConnectionState.Closed, second.State);
        }
        finally { await host.ShutdownAsync(default); }
    }
    private sealed class Server : IBluetoothAcceptServer
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Accepts; public bool Stopped;
        public bool FailAfterFirst { get; init; }
        public TaskCompletionSource FailRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Accepting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Server() => _listener.Start();
        public async Task<BluetoothAcceptedStream> AcceptAsync() {
            Accepts++; Accepting.TrySetResult();
            if (FailAfterFirst && Accepts > 1) { await FailRequested.Task; throw new IOException("Fixture adapter lost"); }
            var client = await _listener.AcceptTcpClientAsync(); return new(client.GetStream(), client);
        }
        public void Stop() { Stopped = true; _listener.Stop(); }
    }
}
