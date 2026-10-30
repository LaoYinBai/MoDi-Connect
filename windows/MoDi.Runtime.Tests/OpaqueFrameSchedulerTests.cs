using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class OpaqueFrameSchedulerTests
{
    [Fact]
    public async Task Slow_peer_has_no_global_await_that_blocks_another_connection()
    {
        var slow = new Wire(); var fast = new Wire(); fast.Allow.SetResult();
        var a = new OpaqueFrameScheduler(slow, 64, 32); var b = new OpaqueFrameScheduler(fast, 64, 32);
        var stalled = a.OpenLane(Key()).SendAsync(new byte[] { 1 }, default); await slow.Started.Task;
        try { await b.OpenLane(Key()).SendAsync(new byte[] { 2 }, default).WaitAsync(TimeSpan.FromSeconds(2)); Assert.False(stalled.IsCompleted); }
        finally { slow.Allow.SetResult(); await stalled; await a.CloseAsync(); await b.CloseAsync(); }
    }
    [Fact]
    public async Task Total_budget_is_reserved_during_write_and_reclaimed_after_actual_completion()
    {
        var wire = new Wire(); var scheduler = new OpaqueFrameScheduler(wire, 3, 3); var a = scheduler.OpenLane(Key()); var b = scheduler.OpenLane(Key());
        var first = a.SendAsync(new byte[] { 1, 1 }, default); await wire.Started.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.SendAsync(new byte[] { 2, 2 }, default));
        wire.Allow.SetResult(); await first; await b.SendAsync(new byte[] { 2, 2 }, default); await scheduler.CloseAsync();
    }
    [Fact]
    public async Task Physical_write_failure_fails_pending_frames_without_closing_foreign_owned_connection()
    {
        var wire = new Wire { Fail = true }; var scheduler = new OpaqueFrameScheduler(wire, 64, 32);
        var a = scheduler.OpenLane(Key()); var b = scheduler.OpenLane(Key()); var first = a.SendAsync(new byte[] { 1 }, default); await wire.Started.Task;
        var queued = b.SendAsync(new byte[] { 2 }, default); wire.Allow.SetResult();
        await Assert.ThrowsAsync<IOException>(() => first); await Assert.ThrowsAsync<IOException>(() => queued);
        Assert.NotNull(scheduler.Failure); await scheduler.CloseAsync(); Assert.Equal(0, wire.Closes);
    }
    private static FrameLaneKey Key() => new(SessionId.Parse(Guid.NewGuid().ToString("N")), BusinessInstanceId.New(), ChannelId.Parse("test/same-role"), ExecutionGeneration.From(1));
    [Fact]
    public async Task Stopping_one_lane_joins_its_inflight_frame_without_closing_shared_connection_or_losing_other_lane()
    {
        var wire = new Wire(); var scheduler = new OpaqueFrameScheduler(wire, 64, 32); var a = scheduler.OpenLane(Key()); var b = scheduler.OpenLane(Key());
        var first = a.SendAsync(new byte[] { 1 }, default); await wire.Started.Task; var other = b.SendAsync(new byte[] { 2 }, default);
        var closing = a.CloseAsync(); Assert.False(closing.IsCompleted); Assert.Equal(0, wire.Closes); wire.Allow.TrySetResult();
        await first; await closing; await other; Assert.Equal(new byte[] { 1, 2 }, wire.Sent.ToArray()); Assert.Equal(0, wire.Closes);
        await scheduler.CloseAsync(); Assert.Equal(0, wire.Closes);
    }
    [Fact]
    public async Task Round_robin_and_owned_budget_keep_a_queued_lane_from_monopolizing_connection()
    {
        var wire = new Wire(); var scheduler = new OpaqueFrameScheduler(wire, 8, 4); var a = scheduler.OpenLane(Key()); var b = scheduler.OpenLane(Key());
        var first = a.SendAsync(new byte[] { 1 }, default); await wire.Started.Task;
        var next = a.SendAsync(new byte[] { 3, 3, 3 }, default); var other = b.SendAsync(new byte[] { 2 }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendAsync(new byte[] { 9 }, default));
        wire.Allow.TrySetResult(); await Task.WhenAll(first, next, other);
        Assert.Equal(new byte[] { 1, 2, 3 }, wire.Sent.ToArray()); await scheduler.CloseAsync();
    }
    [Fact]
    public async Task Queue_cancellation_does_not_cancel_another_inflight_write_and_stale_generation_cannot_reopen()
    {
        var wire = new Wire(); var scheduler = new OpaqueFrameScheduler(wire, 64, 32); var key = Key(); var lane = scheduler.OpenLane(key);
        var first = lane.SendAsync(new byte[] { 1 }, default); await wire.Started.Task; using var cancel = new CancellationTokenSource();
        var queued = lane.SendAsync(new byte[] { 9 }, cancel.Token); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        wire.Allow.TrySetResult(); await first; await lane.CloseAsync(); Assert.Equal(new byte[] { 1 }, wire.Sent.ToArray());
        Assert.Throws<InvalidOperationException>(() => scheduler.OpenLane(key)); var replacement = scheduler.OpenLane(key with { Generation = key.Generation.Next() });
        await replacement.SendAsync(new byte[] { 4 }, default); await scheduler.CloseAsync(); Assert.Equal(0, wire.Closes);
    }
    private sealed class Wire : ITransportConnection
    {
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously), Allow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<byte> Sent = []; public int Closes; public bool Fail { get; init; }
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("fixture.transport"), TransportDeliveryMode.Message, 64);
        public TransportConnectionState State => TransportConnectionState.Connected;
        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        { if (Sent.Count == 0) { Started.TrySetResult(); await Allow.Task; } if (Fail) throw new IOException("Fixture connection lost"); Sent.Add(payload.Span[0]); return new(payload.Length); }
        public Task CloseAsync(CancellationToken cancellationToken) { Closes++; return Task.CompletedTask; }
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
