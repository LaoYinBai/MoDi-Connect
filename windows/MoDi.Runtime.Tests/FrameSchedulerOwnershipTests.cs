using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class FrameSchedulerOwnershipTests
{
    [Fact]
    public async Task One_usage_stop_waits_its_frame_without_closing_other_usage_or_changing_connection_identity()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var wire = new Wire(); var owner = new ConnectionLeasePool(sessions).Register(peer, wire); var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var one = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(peer), ExecutionGeneration.From(1)); var two = one with { Id = BusinessInstanceId.New() };
        await owner.AcquireAsync(a, session, PluginInstanceId.New(), one, CapabilityId.Parse("audio"));
        var other = await owner.AcquireAsync(b, session, PluginInstanceId.New(), two, CapabilityId.Parse("file"));
        var sender = owner.GetOrCreateFrameScheduler(64, 32); Assert.Same(sender, owner.GetOrCreateFrameScheduler(64, 32));
        Assert.Throws<InvalidOperationException>(() => owner.GetOrCreateFrameScheduler(32, 16));
        var audio = await sender.OpenOwnedLaneAsync(a, new(session.GetSnapshot().Id, one.Id, ChannelId.Parse("audio/main"), one.Generation));
        var file = await sender.OpenOwnedLaneAsync(b, new(session.GetSnapshot().Id, two.Id, ChannelId.Parse("file/main"), two.Generation));
        var first = audio.SendAsync(new byte[] { 1 }, default); await wire.Started.Task;
        var queued = file.SendAsync(new byte[] { 2 }, default); var stopped = a.StopAsync(default);
        Assert.False(stopped.IsCompleted); Assert.Equal(0, wire.CloseCalls); wire.Allow.TrySetResult();
        await first; await stopped; await queued; Assert.Equal(0, wire.CloseCalls); Assert.Equal(wire.Id, other.GetSnapshot().ConnectionId);
        await file.SendAsync(new byte[] { 3 }, default); await b.StopAsync(default); Assert.Equal(1, wire.CloseCalls);
        Assert.Equal(TransportConnectionState.Closed, wire.State); Assert.Empty(session.GetSnapshot().Connections);
    }
    [Fact]
    public async Task Last_usage_close_interrupts_physical_io_then_joins_its_scheduler()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var wire = new Wire(); var owner = new ConnectionLeasePool(sessions).Register(peer, wire); var resources = new OwnedResourceScope();
        var request = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(peer), ExecutionGeneration.From(1));
        var usage = await owner.AcquireAsync(resources, session, PluginInstanceId.New(), request, CapabilityId.Parse("test"));
        var scheduler = owner.GetOrCreateFrameScheduler(64, 32); var lane = scheduler.OpenLane(new(session.GetSnapshot().Id, request.Id, ChannelId.Parse("test/main"), request.Generation));
        var sending = lane.SendAsync(new byte[] { 1 }, default); await wire.Started.Task;
        await usage.ReleaseAsync(default).WaitAsync(TimeSpan.FromSeconds(3)); await sending; await lane.CloseAsync();
        Assert.Equal(1, wire.CloseCalls); Assert.Throws<InvalidOperationException>(() => owner.GetOrCreateFrameScheduler(64, 32)); await resources.StopAsync(default);
    }
    private sealed class Wire : ITransportConnection
    {
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously), Allow = new(TaskCreationOptions.RunContinuationsAsynchronously), Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CloseCalls;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("fixture.transport"), TransportDeliveryMode.Message, 64);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        { Started.TrySetResult(); try { await Allow.Task; return new(payload.Length); } finally { Settled.TrySetResult(); } }
        public async Task CloseAsync(CancellationToken cancellationToken) { CloseCalls++; Allow.TrySetResult(); if (Started.Task.IsCompleted) await Settled.Task; State = TransportConnectionState.Closed; }
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
