using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Desktop.Composition;
using MoDi.Runtime;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;
public sealed class ProductBusinessPluginTests
{
    [Fact]
    public async Task Product_policy_is_single_active_and_stop_releases_only_its_business_not_the_shared_session()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var session = await f.Open();
        var request = await f.Client.PrepareAsync(session);
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Client.PrepareAsync(session));
        await f.Client.StartPreparedAsync(request, default); Assert.Equal(BusinessInstanceState.Running, f.Client.Snapshot!.State);
        await f.Client.StopAsync(default); Assert.Null(f.Client.Prepared); Assert.Equal(0, f.Wire.Closes);
        Assert.Equal(ProtocolSessionPhase.Authenticated, session.GetSnapshot().Phase);
        var replacement = await f.Client.PrepareAsync(session); Assert.NotEqual(request.Id, replacement.Id);
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Client.StartPreparedAsync(request, default));
        await f.Client.StopAsync(default); await f.Host.ShutdownAsync(default); Assert.Equal(1, f.Wire.Closes);
    }
    [Fact]
    public async Task Stop_during_native_preparation_joins_it_and_never_starts_a_retired_business()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new Fixture(async (_, _, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); });
        await f.Host.InitializeAsync(); var session = await f.Open(); var request = await f.Client.PrepareAsync(session);
        var opening = f.Client.StartPreparedAsync(request, default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Client.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(0, f.Probe.Starts); Assert.Null(f.Client.Prepared); Assert.Equal(0, f.Wire.Closes);
        await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Stop_cannot_report_complete_before_a_late_native_result_has_returned()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new Fixture(async (_, _, _) => { entered.SetResult(); await returned.Task; });
        await f.Host.InitializeAsync(); var request = await f.Client.PrepareAsync(await f.Open());
        var opening = f.Client.StartPreparedAsync(request, default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = f.Client.StopAsync(default); await Task.Delay(50); Assert.False(stop.IsCompleted);
        returned.SetResult(); await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening); Assert.Equal(0, f.Probe.Starts);
        Assert.Null(f.Client.Failure); await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Awaited_stop_of_a_retired_request_cannot_stop_its_replacement()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var session = await f.Open();
        var old = await f.Client.PrepareAsync(session); await f.Client.StartPreparedAsync(old, default); await f.Client.StopPreparedAsync(old, default);
        var next = await f.Client.PrepareAsync(session); await f.Client.StartPreparedAsync(next, default);
        await f.Client.StopPreparedAsync(old, default);
        Assert.Equal(next, f.Client.Prepared); Assert.Equal(BusinessInstanceState.Running, f.Client.Snapshot!.State); Assert.Equal(0, f.Wire.Closes);
        await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Public_business_broker_binds_two_independent_instances_to_exact_authenticated_session()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var session = await f.Open();
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Manager.PrepareAsync(Fixture.Business.Id, SessionId.Parse("not-admitted"), default));
        var a = await f.Manager.PrepareAsync(Fixture.Business.Id, session.GetSnapshot().Binding.SessionId, default);
        var b = await f.Manager.PrepareAsync(Fixture.Business.Id, session.GetSnapshot().Binding.SessionId, default);
        Assert.Equal(BusinessScope.ForPeer(PeerId.Parse("remote")), a.Scope);
        Assert.False(await f.CloseIdle(session.GetSnapshot().Binding.SessionId));
        await f.Manager.StartAsync(a, default); await f.Manager.StartAsync(b, default);
        await f.Manager.StopAsync(a, default); Assert.False(await f.CloseIdle(session.GetSnapshot().Binding.SessionId));
        Assert.Contains(f.Manager.GetSnapshots(), item => item.Id == b.Id && item.State == BusinessInstanceState.Running);
        Assert.Equal(0, f.Wire.Closes); Assert.Equal(ProtocolSessionPhase.Authenticated, session.GetSnapshot().Phase);
        await f.Manager.StopAsync(b, default); Assert.Equal(0, f.Wire.Closes);
        Assert.True(await f.CloseIdle(session.GetSnapshot().Binding.SessionId)); Assert.True(await f.CloseIdle(session.GetSnapshot().Binding.SessionId));
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Manager.PrepareAsync(Fixture.Business.Id, session.GetSnapshot().Binding.SessionId, default));
        await f.Host.ShutdownAsync(default); Assert.Equal(1, f.Wire.Closes);
    }
    [Fact]
    public async Task Peer_session_loss_retires_its_business_but_does_not_stop_an_independent_local_instance()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var session = await f.Open();
        var peer = await f.Manager.PrepareAsync(Fixture.Business.Id, session.GetSnapshot().Binding.SessionId, default);
        var local = await f.Manager.PrepareAsync(Fixture.Business.Id, null, default);
        await f.Manager.StartAsync(peer, default); await f.Manager.StartAsync(local, default);
        try {
            await session.CloseAsync(default);
            for (var i = 0; i < 100 && f.Manager.GetSnapshots().Any(item => item.Id == peer.Id && item.State == BusinessInstanceState.Running); i++) await Task.Delay(10);
            Assert.Contains(f.Manager.GetSnapshots(), item => item.Id == peer.Id && item.State == BusinessInstanceState.Released);
            Assert.Contains(f.Manager.GetSnapshots(), item => item.Id == local.Id && item.State == BusinessInstanceState.Running);
        } finally { await f.Host.ShutdownAsync(default); }
    }
    private sealed class Fixture
    {
        internal static PluginManifest Business => new() { Id = PluginId.Parse("test.product-business"), Publisher = "test", Version = "0.1.0", ApiRange = "*", Roles = [PluginRole.Business] };
        internal readonly Probe Probe = new(); internal readonly Wire Wire = new();
        private readonly MoDi.Sessions.SessionRegistry _registry = new(PeerId.Parse("local"));
        private readonly ConnectionLeasePool _pool; private readonly SessionDirectoryPlugin _sessions;
        internal readonly PluginRuntimeHost Host; internal readonly ProductBusinessPlugin Client; internal readonly BusinessInstancesPlugin Manager;
        internal Fixture(Func<BusinessInstanceRequest, IResourceScope, CancellationToken, Task>? beforeStart = null) {
            _pool = new(_registry); var protocol = new Protocol();
            _sessions = new(_registry, _pool, protocol, PluginInstanceId.New);
            PluginRuntimeHost host = null!; var channels = new BusinessChannelServicesPlugin(id => host.IsCurrentPlugin(id), (_, _, _) => true);
            Client = new(() => host, channels, Business.Id, beforeStart);
            Manager = new(() => host, _sessions, channels, _ => false);
            Host = host = new([new(SessionDirectoryPlugin.Declaration, () => _sessions), new(BusinessChannelServicesPlugin.Declaration, () => channels),
                new(Business, () => Probe), new(BusinessInstancesPlugin.Declaration, () => Manager), new(ProductBusinessPlugin.Declaration(Business.Id), () => Client)]);
        }
        internal Task<bool> CloseIdle(SessionId id) => _sessions.CloseIdleSessionAsync(id, default);
        internal Task<ProtocolSessionOwner> Open() => _sessions.OpenRegisteredConnectionAsync(_pool.Register(PeerId.Parse("remote"), Wire), PeerId.Parse("remote"), default);
    }
    private sealed class Probe : IPlugin, IBusinessPlugin {
        internal int Starts;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context.Request);
        private sealed class Instance(Probe root, BusinessInstanceRequest request) : IBusinessInstance {
            public BusinessInstanceSnapshot Snapshot => new(request.Id, request.Scope, request.Generation, BusinessInstanceState.Created);
            public Task StartAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); root.Starts++; return Task.CompletedTask; }
            public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        }
    }
    // Only a controlled in-memory identity producer, never compiled into production.
    private sealed class Protocol : IProtocolControl {
        private Lease? _lease;
        public ProtocolAvailability GetSnapshot() => new("test", "test", "test", []);
        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) => _lease?.GetSnapshot() is { Phase: ProtocolSessionPhase.Authenticated } snapshot && snapshot.Binding == binding;
        public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token) => Task.FromResult<IProtocolSessionLease>(_lease = new(binding, usage));
        private sealed class Lease(ProtocolSessionBinding binding, IProtocolConnectionUsage usage) : IProtocolSessionLease {
            private bool _closed;
            public ProtocolSessionSnapshot GetSnapshot() => new(binding, _closed ? ProtocolSessionPhase.Closed : ProtocolSessionPhase.Authenticated, []);
            public async IAsyncEnumerable<ProtocolSessionSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken token) { await Task.Delay(Timeout.Infinite, token); yield break; }
            public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, IResourceScope scope, CancellationToken token) => throw new NotSupportedException();
            public Task CloseAsync(CancellationToken token) { _closed = true; return usage.ReleaseAsync(token); }
        }
    }
    private sealed class Wire : ITransportConnection {
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("test.wan"), TransportDeliveryMode.ByteStream, 4096);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        internal int Closes;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => throw new NotSupportedException();
        public Task CloseAsync(CancellationToken token) { Closes++; State = TransportConnectionState.Closed; return Task.CompletedTask; }
    }
}
