using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Peers;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class ConfirmedConnectionTests
{
    [Fact]
    public async Task Only_live_owner_exact_confirmation_connects_and_stale_or_foreign_targets_make_zero_calls()
    {
        var f = new Fixture(); await f.Host.InitializeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(f.Caller, Guid.NewGuid(), default));
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(PluginInstanceId.New(), target, default)); Assert.Equal(0, f.Probe.Connects);
        var session = await f.Control.ConnectAsync(f.Caller, target, default);
        Assert.Equal(ProtocolSessionPhase.Authenticated, session.GetSnapshot().Phase); Assert.Equal(1, f.Probe.Connects);
        f.Source.Dispose(); await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(f.Caller, target, default)); Assert.Equal(1, f.Probe.Connects);
        await f.Host.ShutdownAsync(default); Assert.Equal(1, f.Probe.Wire.Closes);
    }
    [Fact]
    public async Task Missing_protocol_capability_rejects_before_any_active_transport_operation()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); f.Protocol.Available = false;
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(0, f.Probe.Connects); Assert.Empty(f.SessionControl.GetProtocolSessions()); await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Revoked_target_after_transport_return_closes_only_new_wire_and_never_authenticates()
    {
        var f = new Fixture(); await f.Host.InitializeAsync();
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        f.Probe.BeforeReturn = token => { f.Source.Dispose(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(1, f.Probe.Wire.Closes); Assert.Empty(f.SessionControl.GetProtocolSessions()); await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Shutdown_cancels_pending_confirmed_dispatch_without_authenticating_a_late_target()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        f.Probe.BeforeReturn = async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); };
        var connecting = f.Control.ConnectAsync(f.Caller, target, default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5)); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Empty(f.SessionControl.GetProtocolSessions());
    }
    private sealed class Fixture
    {
        internal readonly PeerDirectory Directory = new(); internal readonly PeerDirectory.Source Source;
        internal readonly PluginInstanceId Caller = PluginInstanceId.New(); internal readonly Protocol Protocol = new();
        internal readonly Probe Probe = new(); internal readonly SessionDirectoryPlugin SessionControl;
        internal readonly ConfirmedConnectionDispatcher Control; internal PluginRuntimeHost Host;
        internal Fixture()
        {
            var sessions = new MoDi.Sessions.SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions);
            Host = null!; var hub = new TransportRuntime(instance => Host.IsCurrentPlugin(instance));
            SessionControl = new(sessions, pool, Protocol, PluginInstanceId.New);
            Control = new(Directory, hub, pool, SessionControl, Protocol, caller => caller == Caller);
            var manifest = PluginDependencyGraphTests.Manifest("test.transport") with { Roles = [PluginRole.Transport] };
            Host = new([new(TransportRuntime.Declaration, () => hub), new(SessionDirectoryPlugin.Declaration, () => SessionControl),
                new(ConfirmedConnectionDispatcher.Declaration, () => Control),
                new(manifest, () => Probe, AttachNative: (p, c, t) => hub.AttachAsync(manifest, p, c, t))]);
            Source = Directory.OpenSource(Probe.Descriptor.Id); Source.Observe("remote", 1, TransportEndpoint.Parse("opaque:target"), "not trusted", PeerId.Parse("remote"));
        }
    }
    private sealed class Protocol : IProtocolControl
    {
        internal bool Available = true; private readonly ProtocolSessionOwnerTests.Protocol _inner = new();
        public ProtocolAvailability GetSnapshot() => new("test", "test", "test", Available ? [new(CapabilityId.Parse("protocol.sessions"), "0.1.0")] : []);
        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) => _inner.IsCurrentAuthenticated(binding);
        public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token) => _inner.OpenSessionAsync(binding, usage, token);
    }
    private sealed class Probe : IPlugin, ITransport, ITransportConnector
    {
        public TransportProviderDescriptor Descriptor => Wire.Descriptor; internal ProtocolSessionOwnerTests.Wire Wire = new(); internal int Connects; internal Func<CancellationToken, Task>? BeforeReturn;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token) { Connects++; if (BeforeReturn != null) await BeforeReturn(token); return Wire; }
    }
}

