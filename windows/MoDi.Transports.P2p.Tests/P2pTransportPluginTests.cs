using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using Xunit;
using System.Net;
using System.Net.Sockets;

namespace MoDi.Transports.P2p.Tests;

public sealed class P2pTransportPluginTests
{
    [Fact]
    public async Task Explicit_passive_listener_and_accepted_connections_belong_to_the_plugin_lifetime()
    {
        var plugin = new P2pTransportPlugin("127.0.0.1", 0); var host = await Start(plugin);
        Assert.NotNull(plugin.ListeningPort); var port = plugin.ListeningPort.Value; using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); sender.Connect(IPAddress.Loopback, port);
        await using var accepted = plugin.AcceptAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
        await sender.SendAsync(new byte[] { 1 }, SocketFlags.None, deadline.Token); Assert.True(await accepted.MoveNextAsync()); var wire = accepted.Current;
        await host.ShutdownAsync(CancellationToken.None); Assert.Equal(TransportConnectionState.Closed, wire.State);
        using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }
    [Fact]
    public async Task A_pending_creation_does_not_delay_cleanup_of_existing_connections()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
        var factory = new Factory(async () => { if (Interlocked.Increment(ref calls) == 2) { entered.SetResult(); await finish.Task; } });
        var plugin = new P2pTransportPlugin(factory, factory); var host = await Start(plugin); await plugin.ConnectAsync(Request(), CancellationToken.None);
        var existing = factory.Created[0]; var creating = plugin.ConnectAsync(Request(), CancellationToken.None); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = plugin.ReleaseAsync(CancellationToken.None);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (Volatile.Read(ref existing.Closes) == 0) await Task.Delay(1, deadline.Token);
            Assert.False(stopping.IsCompleted);
        }
        finally { finish.TrySetResult(); try { await creating; } catch (InvalidOperationException) { } await stopping; await host.ShutdownAsync(CancellationToken.None); }
    }
    private static TransportConnectRequest Request() => new(PeerId.Parse("fixture.remote"), TransportEndpoint.Parse("udp://127.0.0.1:1234"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    private static async Task<PluginRuntimeHost> Start(P2pTransportPlugin plugin)
    {
        var host = new PluginRuntimeHost([]); host.RegisterExternal(new(P2pTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync(); return host;
    }
    [Fact]
    public async Task Startup_does_not_connect_transport_cannot_hot_unload_and_shutdown_closes_owned_connections()
    {
        var factory = new Factory(); var plugin = new P2pTransportPlugin(factory, factory);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plugin.ConnectAsync(Request(), CancellationToken.None));
        var host = await Start(plugin); Assert.Equal(0, factory.Calls); Assert.False(Assert.Single(host.Snapshots).Protected);
        var wire = await plugin.ConnectAsync(Request(), CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeactivateExternalAsync(P2pTransportPlugin.Declaration.Id, CancellationToken.None));
        Assert.Equal(TransportConnectionState.Connected, wire.State); await host.ShutdownAsync(CancellationToken.None);
        Assert.Equal(TransportConnectionState.Closed, wire.State); Assert.Equal(1, factory.Created.Single().Closes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plugin.ConnectAsync(Request(), CancellationToken.None));
    }
    [Fact]
    public async Task Closing_one_connection_reclaims_its_budget_without_closing_another()
    {
        var factory = new Factory(); var plugin = new P2pTransportPlugin(factory, factory, 2); var host = await Start(plugin);
        var a = await plugin.ConnectAsync(Request(), CancellationToken.None); var b = await plugin.ConnectAsync(Request(), CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plugin.ConnectAsync(Request(), CancellationToken.None)); Assert.Equal(2, factory.Calls);
        await a.CloseAsync(CancellationToken.None); var c = await plugin.ConnectAsync(Request(), CancellationToken.None);
        Assert.Equal(TransportConnectionState.Connected, b.State); Assert.Equal(3, factory.Calls);
        await host.ShutdownAsync(CancellationToken.None); Assert.Equal(TransportConnectionState.Closed, b.State); Assert.Equal(TransportConnectionState.Closed, c.State);
        Assert.All(factory.Created, wire => Assert.Equal(1, wire.Closes));
    }
    [Fact]
    public async Task Shutdown_joins_pending_creation_and_closes_a_late_result_before_reporting_done()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new Factory(async () => { entered.SetResult(); await finish.Task; }); var plugin = new P2pTransportPlugin(factory, factory); var host = await Start(plugin);
        var creating = plugin.ConnectAsync(Request(), CancellationToken.None); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = plugin.ReleaseAsync(CancellationToken.None);
        try { Assert.False(stopping.IsCompleted); }
        finally { finish.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => creating);
        await stopping; Assert.Equal(1, factory.Created.Single().Closes); Assert.Equal(0, plugin.OwnedConnectionCount); await host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Failed_connection_cleanup_is_retained_and_module_cannot_report_release_success()
    {
        var factory = new Factory(failClose: true); var plugin = new P2pTransportPlugin(factory, factory); var host = await Start(plugin);
        var wire = await plugin.ConnectAsync(Request(), CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => wire.CloseAsync(CancellationToken.None)); Assert.Equal(1, plugin.OwnedConnectionCount);
        await Assert.ThrowsAsync<AggregateException>(() => host.ShutdownAsync(CancellationToken.None));
        Assert.Equal(PluginRuntimeState.ReleaseFailed, host.Snapshots.Single().State); Assert.Equal(1, factory.Created.Single().Closes);
    }
    private sealed class Factory(Func<Task>? creating = null, bool failClose = false) : ITransport, ITransportConnector
    {
        public int Calls; public List<Wire> Created { get; } = [];
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("transport.p2p"), TransportDeliveryMode.Message, 1200);
        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
        { Calls++; if (creating != null) await creating(); var wire = new Wire(Descriptor, failClose); Created.Add(wire); return wire; }
    }
    private sealed class Wire(TransportProviderDescriptor descriptor, bool fail) : ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New(); public TransportProviderDescriptor Descriptor => descriptor;
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected; public int Closes;
        public Task CloseAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref Closes); State = TransportConnectionState.Closing; if (fail) return Task.FromException(new IOException("Synthetic close failure")); State = TransportConnectionState.Closed; return Task.CompletedTask; }
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => throw new NotSupportedException("Ownership fixture");
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException("Ownership fixture");
    }
}
