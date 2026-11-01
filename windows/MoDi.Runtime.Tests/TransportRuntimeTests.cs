using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class TransportRuntimeTests
{
    private static readonly TransportProviderId Provider = TransportProviderId.Parse("community.wan");
    private static readonly PluginManifest Manifest = PluginDependencyGraphTests.Manifest("community.transport-test") with { Roles = [PluginRole.Transport] };
    private static TransportConnectRequest Request() => new(PeerId.Parse("remote"), TransportEndpoint.Parse("opaque:remote"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    [Fact]
    public async Task Dynamically_attached_generic_provider_discovers_without_connecting_and_closes_owned_connections_on_shutdown()
    {
        PluginRuntimeHost host = null!; var hub = new TransportRuntime(instance => host.IsCurrentPlugin(instance)); var probe = new Probe();
        host = new([new(TransportRuntime.Declaration, () => hub)]);
        host.RegisterExternal(new(Manifest, () => probe, AttachNative: (plugin, context, token) => hub.AttachAsync(Manifest, plugin, context, token)), true);
        await host.InitializeAsync(); Assert.Equal(Provider, Assert.Single(hub.GetProviders()).Id); Assert.Equal(0, probe.Connects);
        Assert.Single(await hub.DiscoverAsync(Provider, default)); Assert.Equal(0, probe.Connects);
        var connection = await hub.ConnectAsync(Provider, Request(), default); Assert.Equal(1, probe.Connects);
        await host.ShutdownAsync(default); Assert.Equal(1, probe.Wire.Closes);
        await Assert.ThrowsAnyAsync<Exception>(() => hub.ConnectAsync(Provider, Request(), default));
        await Assert.ThrowsAnyAsync<Exception>(() => connection.SendAsync(new byte[] { 1 }, default));
    }
    [Fact]
    public async Task Duplicate_provider_identity_does_not_replace_live_provider_or_trigger_connection()
    {
        PluginRuntimeHost host = null!; var hub = new TransportRuntime(instance => host.IsCurrentPlugin(instance)); var first = new Probe(); var second = new Probe();
        host = new([new(TransportRuntime.Declaration, () => hub)]);
        host.RegisterExternal(new(Manifest, () => first, AttachNative: (plugin, context, token) => hub.AttachAsync(Manifest, plugin, context, token)), true);
        var other = Manifest with { Id = PluginId.Parse("community.second-provider"), PackageDependencies = [new(Manifest.Id, "*")] };
        host.RegisterExternal(new(other, () => second, AttachNative: (plugin, context, token) => hub.AttachAsync(other, plugin, context, token)));
        await host.InitializeAsync(); await Assert.ThrowsAnyAsync<Exception>(() => host.ActivateExternalAsync(other.Id));
        Assert.Single(hub.GetProviders()); await hub.ConnectAsync(Provider, Request(), default); Assert.Equal(1, first.Connects); Assert.Equal(0, second.Connects);
        await host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Duplicate_physical_handle_is_rejected_without_closing_the_previously_transferred_connection()
    {
        PluginRuntimeHost host = null!; var hub = new TransportRuntime(instance => host.IsCurrentPlugin(instance)); var probe = new Probe();
        host = new([new(TransportRuntime.Declaration, () => hub)]);
        host.RegisterExternal(new(Manifest, () => probe, AttachNative: (plugin, context, token) => hub.AttachAsync(Manifest, plugin, context, token)), true);
        await host.InitializeAsync(); var first = await hub.ConnectAsync(Provider, Request(), default);
        await Assert.ThrowsAnyAsync<Exception>(() => hub.ConnectAsync(Provider, Request(), default)); Assert.Equal(0, probe.Wire.Closes);
        await first.CloseAsync(default); Assert.Equal(1, probe.Wire.Closes); await host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Shutdown_during_noncooperative_connect_closes_the_late_returned_owned_connection()
    {
        PluginRuntimeHost host = null!; var hub = new TransportRuntime(instance => host.IsCurrentPlugin(instance));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new Probe { BeforeReturn = async token => { entered.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { cancelled.SetResult(); }
            await finish.Task; } };
        host = new([new(TransportRuntime.Declaration, () => hub)]);
        host.RegisterExternal(new(Manifest, () => probe, AttachNative: (plugin, context, token) => hub.AttachAsync(Manifest, plugin, context, token)), true);
        await host.InitializeAsync(); var connecting = hub.ConnectAsync(Provider, Request(), default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = host.ShutdownAsync(default); await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)); finish.SetResult(); await Assert.ThrowsAnyAsync<Exception>(() => connecting);
        await stopping.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, probe.Wire.Closes);
    }
    [Fact]
    public async Task Ending_listener_keeps_transferred_connection_and_shutdown_closes_it()
    {
        PluginRuntimeHost host = null!; var hub = new TransportRuntime(instance => host.IsCurrentPlugin(instance)); var probe = new Probe();
        host = new([new(TransportRuntime.Declaration, () => hub)]);
        host.RegisterExternal(new(Manifest, () => probe, AttachNative: (plugin, context, token) => hub.AttachAsync(Manifest, plugin, context, token)), true);
        await host.InitializeAsync(); ITransportConnection accepted;
        await using (var iterator = hub.AcceptAsync(Provider, default).GetAsyncEnumerator())
        { Assert.True(await iterator.MoveNextAsync()); accepted = iterator.Current; }
        Assert.Equal(0, probe.Connects); Assert.Equal(0, probe.Wire.Closes);
        await accepted.SendAsync(new byte[] { 1 }, default);
        await host.ShutdownAsync(default); Assert.Equal(1, probe.Wire.Closes);
    }
    [Fact]
    public async Task Ending_listener_closes_buffered_unclaimed_connection_only()
    {
        PluginRuntimeHost host = null!; var hub = new TransportRuntime(instance => host.IsCurrentPlugin(instance));
        var probe = new Probe { Extra = new Connection() };
        host = new([new(TransportRuntime.Declaration, () => hub)]);
        host.RegisterExternal(new(Manifest, () => probe, AttachNative: (plugin, context, token) => hub.AttachAsync(Manifest, plugin, context, token)), true);
        await host.InitializeAsync();
        await using (var iterator = hub.AcceptAsync(Provider, default).GetAsyncEnumerator())
        { Assert.True(await iterator.MoveNextAsync()); await probe.Buffered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Equal(1, probe.Extra.Closes); Assert.Equal(0, probe.Wire.Closes);
        await host.ShutdownAsync(default); Assert.Equal(1, probe.Wire.Closes); Assert.Equal(1, probe.Extra.Closes);
    }
    private sealed class Probe : IPlugin, ITransport, ITransportConnector, ITransportDiscovery, ITransportListener
    {
        public TransportProviderDescriptor Descriptor { get; } = new(Provider, TransportDeliveryMode.ByteStream, 4096);
        public int Connects; public Connection Wire { get; } = new();
        public Func<CancellationToken, Task>? BeforeReturn;
        public Connection? Extra; public TaskCompletionSource Buffered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask; // Hub must retain its own returned ownership.
        public Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<TransportObservation>>([new(TransportEndpoint.Parse("opaque:remote"), "candidate")]);
        public async IAsyncEnumerable<ITransportConnection> AcceptAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { yield return Wire; if (Extra != null) { yield return Extra; Buffered.TrySetResult(); } await Task.Delay(Timeout.Infinite, token); }
        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token) { Connects++; if (BeforeReturn != null) await BeforeReturn(token); return Wire; }
    }
    private sealed class Connection : ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(Provider, TransportDeliveryMode.ByteStream, 4096);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        public int Closes;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) => Task.FromResult(new TransportSendReceipt(payload.Length));
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { await Task.CompletedTask; yield break; }
        public Task CloseAsync(CancellationToken token) { Closes++; State = TransportConnectionState.Closed; return Task.CompletedTask; }
    }
}
