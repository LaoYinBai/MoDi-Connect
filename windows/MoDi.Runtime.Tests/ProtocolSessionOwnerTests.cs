using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class ProtocolSessionOwnerTests
{
    [Fact]
    public async Task Recovering_exact_session_preserves_its_owner_until_native_reauthentication_or_terminal_failure()
    {
        var remote = PeerId.Parse("remote");
        var sessions = new SessionRegistry(PeerId.Parse("local"));
        var pool = new ConnectionLeasePool(sessions);
        var scope = new OwnedResourceScope();
        var wire = new Wire();
        var protocol = new Protocol();
        var owner = await ProtocolSessionOwner.OpenAsync(sessions, pool.Register(remote, wire), remote,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default);
        var lease = Assert.IsType<SessionLease>(protocol.Lease);
        lease.SetPhase(ProtocolSessionPhase.Recovering);
        await lease.Observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ProtocolSessionPhase.Recovering, owner.GetSnapshot().Phase);
        Assert.Equal(0, wire.Closes);
        Assert.Single(sessions.GetSnapshot().Sessions);
        lease.SetPhase(ProtocolSessionPhase.Authenticated);
        Assert.Equal(ProtocolSessionPhase.Authenticated, owner.GetSnapshot().Phase);
        await owner.CloseAsync(default);
        await scope.StopAsync(default);
        Assert.Equal(1, wire.Closes);
    }

    [Fact]
    public async Task Open_authenticates_exact_binding_and_close_drains_owned_protocol_before_topology_removal()
    {
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions); var scope = new OwnedResourceScope();
        var wire = new Wire(); var protocol = new Protocol(); var revoked = 0;
        var owner = await ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("remote"), wire), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => { revoked++; return Task.CompletedTask; }, default);
        Assert.Equal(ProtocolSessionPhase.Authenticated, owner.GetSnapshot().Phase); Assert.Single(sessions.GetSnapshot().Sessions);
        await owner.CloseAsync(default); await scope.StopAsync(default);
        Assert.Empty(sessions.GetSnapshot().Sessions); Assert.Equal(1, revoked); Assert.Equal(1, protocol.Lease!.Closes); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Mismatched_or_unavailable_protocol_never_publishes_authenticated_session_and_cleans_its_own_connection()
    {
        foreach (var wrong in new[] { false, true })
        {
            var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions); var scope = new OwnedResourceScope();
            var wire = new Wire(); var protocol = new Protocol { Missing = !wrong, WrongBinding = wrong };
            await Assert.ThrowsAnyAsync<Exception>(() => ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("remote"), wire), PeerId.Parse("remote"),
                PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default));
            await scope.StopAsync(default); Assert.Empty(sessions.GetSnapshot().Sessions); Assert.Equal(1, wire.Closes);
        }
    }
    [Fact]
    public async Task Protocol_revocation_observer_cancels_this_session_without_closing_another_one()
    {
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions); var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var wireA = new Wire(); var wireB = new Wire(); var pa = new Protocol(); var pb = new Protocol(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = await ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("a"), wireA), PeerId.Parse("a"),
            PluginInstanceId.New(), PluginInstanceId.New(), pa, a, (_, _) => { entered.TrySetResult(); return Task.CompletedTask; }, default);
        var two = await ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("b"), wireB), PeerId.Parse("b"),
            PluginInstanceId.New(), PluginInstanceId.New(), pb, b, (_, _) => Task.CompletedTask, default);
        pa.Lease!.Revoke(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await one.CloseAsync(default);
        Assert.Equal(0, wireB.Closes); Assert.Equal(ProtocolSessionPhase.Authenticated, two.GetSnapshot().Phase);
        await a.StopAsync(default); await b.StopAsync(default);
    }
    [Fact]
    public async Task Cancellation_during_authentication_waits_cleanup_and_never_leaks_topology()
    {
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions); var scope = new OwnedResourceScope();
        var wire = new Wire(); var protocol = new Protocol { Opening = new() }; using var cancel = new CancellationTokenSource();
        var opening = ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("remote"), wire), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, cancel.Token);
        await protocol.Opening.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening); await scope.StopAsync(default);
        Assert.Empty(sessions.GetSnapshot().Sessions); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Failed_protocol_close_is_retained_and_not_reported_as_closed()
    {
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions); var scope = new OwnedResourceScope(); var protocol = new Protocol();
        var owner = await ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("remote"), new Wire()), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default);
        protocol.Lease!.FailClose = true; await Assert.ThrowsAsync<AggregateException>(() => owner.CloseAsync(default));
        Assert.Equal(ProtocolSessionPhase.Failed, owner.GetSnapshot().Phase);
        Assert.Equal(PluginFailureCode.CleanupIncomplete, owner.GetSnapshot().Failure!.Code);
        Assert.Single(sessions.GetSnapshot().Sessions); await Assert.ThrowsAsync<AggregateException>(() => scope.StopAsync(default));
    }
    [Fact]
    public async Task Cached_authenticated_snapshot_cannot_override_revoked_live_authority()
    {
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions); var scope = new OwnedResourceScope(); var protocol = new Protocol();
        var owner = await ProtocolSessionOwner.OpenAsync(sessions, pool.Register(PeerId.Parse("remote"), new Wire()), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default);
        protocol.Authority = false; Assert.Equal(ProtocolSessionPhase.Revoked, owner.GetSnapshot().Phase); await scope.StopAsync(default);
    }
    internal sealed class Protocol : IProtocolControl
    {
        public ProtocolAuthorizationMode? AuthorizationMode = ProtocolAuthorizationMode.LongTerm;
        public bool Missing, WrongBinding, Companions; public bool Authority = true; public SessionLease? Lease; public TaskCompletionSource? Opening;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ProtocolSessionBinding, SessionLease> _sessions = new();
        public ProtocolAvailability GetSnapshot() => new("test-only", "test-only", "test-only", []);
        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) => Authority && _sessions.TryGetValue(binding, out var session) &&
            session.GetSnapshot() is { Phase: ProtocolSessionPhase.Authenticated } snapshot && snapshot.Binding == binding;
        public async Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token)
        {
            if (Missing) throw new ProtocolCapabilityUnavailableException("TEST_MISSING");
            if (Opening != null) { Opening.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            Lease = new(WrongBinding ? binding with { ExpectedPeer = PeerId.Parse("wrong") } : binding, usage, Companions, AuthorizationMode); _sessions[binding] = Lease; return Lease;
        }
    }
    internal sealed class SessionLease(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, bool companions = false, ProtocolAuthorizationMode? mode = null) : IProtocolSessionLease, IProtocolCompanionSession, IProtocolLocalCapabilities, IProtocolAuthorizationStatus
    {
        private ProtocolSessionSnapshot _snapshot = new(binding, ProtocolSessionPhase.Authenticated, companions ? [new(CapabilityId.Parse("plugin.install-coordination"), "0.1.0")] : []);
        private readonly Channel<ProtocolSessionSnapshot> _events = System.Threading.Channels.Channel.CreateUnbounded<ProtocolSessionSnapshot>();
        public ProtocolSessionBinding Binding => binding;
        internal readonly Channel<ProtocolCompanionEvent> CompanionEvents = System.Threading.Channels.Channel.CreateUnbounded<ProtocolCompanionEvent>();
        internal readonly Channel<ProtocolCompanionDecision> CompanionDecisions = System.Threading.Channels.Channel.CreateUnbounded<ProtocolCompanionDecision>();
        public IAsyncEnumerable<ProtocolCompanionEvent> ReceiveEventsAsync(CancellationToken token) => CompanionEvents.Reader.ReadAllAsync(token);
        public Task SendRequestAsync(ProtocolCompanionRequest request, CancellationToken token) => Task.CompletedTask;
        public Task SendDecisionAsync(ProtocolCompanionDecision decision, CancellationToken token) => CompanionDecisions.Writer.WriteAsync(decision, token).AsTask();
        public readonly Channel<IReadOnlyList<ProvidedService>> Publications = System.Threading.Channels.Channel.CreateUnbounded<IReadOnlyList<ProvidedService>>();
        public TaskCompletionSource? PublicationEntered;
        public async Task UpdateLocalCapabilitiesAsync(IReadOnlyList<ProvidedService> capabilities, CancellationToken token) {
            if (PublicationEntered != null) { PublicationEntered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            await Publications.Writer.WriteAsync(capabilities.ToArray(), token);
        }
        public int Closes; public bool FailClose;
        public readonly List<TestChannel> Channels = [];
        public bool WrongChannel;
        public ProtocolSessionSnapshot GetSnapshot() => _snapshot;
        public ProtocolAuthorizationMode? GetCurrentAuthorizationMode(ProtocolSessionBinding expected) => expected == binding ? mode : null;
        internal TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async IAsyncEnumerable<ProtocolSessionSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var item in _events.Reader.ReadAllAsync(token))
            {
                try { yield return item; }
                finally { Observed.TrySetResult(); }
            }
        }
        internal void SetPhase(ProtocolSessionPhase phase)
        {
            _snapshot = _snapshot with { Phase = phase };
            _events.Writer.TryWrite(_snapshot);
        }
        public void Revoke() { _snapshot = _snapshot with { Phase = ProtocolSessionPhase.Revoked }; _events.Writer.TryWrite(_snapshot); }
        public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
            CapabilityId purpose, ChannelFlowDirection direction, IResourceScope resources, CancellationToken token)
        {
            var lane = new TestChannel(WrongChannel ? request with { Id = BusinessInstanceId.New() } : request, binding.SessionId, channel);
            Channels.Add(lane); return Task.FromResult<IChannelLease>(lane);
        }
        public async Task CloseAsync(CancellationToken token) { Closes++; if (FailClose) throw new IOException("Synthetic protocol close failure");
            _snapshot = _snapshot with { Phase = ProtocolSessionPhase.Closed }; _events.Writer.TryComplete(); await usage.ReleaseAsync(token); }
    }
    internal sealed class TestChannel(BusinessInstanceRequest request, SessionId session, ChannelId channel) : IChannelMessageLease
    {
        public BusinessInstanceId OwnerId => request.Id;
        public ExecutionGeneration Generation => request.Generation;
        public SessionId SessionId => session;
        public ChannelId ChannelId => channel;
        public ChannelProperties? LocalProperties;
        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) { token.ThrowIfCancellationRequested(); LocalProperties = properties; return Task.CompletedTask; }
        public async IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync([EnumeratorCancellation] CancellationToken token) { yield return new([new("test.peer", "value")]); await Task.Delay(Timeout.Infinite, token); }
        public int Sends, Releases; public bool FailRelease;
        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) { token.ThrowIfCancellationRequested(); Sends++; return Task.CompletedTask; }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token) { yield return new byte[] { 42 }; await Task.CompletedTask; }
        public async IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken token)
        { yield return new(new byte[] { 42 }, ChannelSequence.From(22, 16)); await Task.CompletedTask; }
        public Task ReleaseAsync(CancellationToken token) { Releases++; if (FailRelease) throw new IOException("Synthetic channel release failure"); return Task.CompletedTask; }
    }
    internal sealed class Wire : ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("test.wan"), TransportDeliveryMode.ByteStream, 4096);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        public int Closes;
        public TaskCompletionSource? WaitForReader, ReaderDrained;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) => throw new NotSupportedException();
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            if (WaitForReader is { } entered)
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { ReaderDrained!.TrySetResult(); }
            }
            yield break;
        }
        public Task CloseAsync(CancellationToken token)
        {
            if (ReaderDrained is { } drained) Assert.True(drained.Task.IsCompletedSuccessfully, "Physical close raced provisional reader");
            Closes++; State = TransportConnectionState.Closed;
            return Task.CompletedTask;
        }
    }
}
