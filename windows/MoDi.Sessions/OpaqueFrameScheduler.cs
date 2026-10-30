using System.Runtime.ExceptionServices;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

public sealed record FrameLaneKey(SessionId Session, BusinessInstanceId Owner, ChannelId Channel, ExecutionGeneration Generation);

/// <summary>Core-only scheduling of already encoded opaque frames, not an encoder or Channel authorization grant.
/// One pump per physical connection; lane stop never cancels an in-flight shared-stream write or closes the connection.
/// Root close joins work; the physical resource owner must independently interrupt stuck I/O when revoking a connection.</summary>
public sealed class OpaqueFrameScheduler
{
    private readonly object _gate = new();
    private readonly ITransportConnection _connection;
    private readonly int _totalBudget, _laneBudget;
    private readonly Dictionary<(SessionId, BusinessInstanceId, ChannelId), long> _generations = [];
    private readonly Dictionary<FrameLaneKey, Lane> _lanes = [];
    private readonly List<Lane> _order = [];
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Task _pump;
    private Lane? _last;
    private int _reserved;
    private bool _stopping, _signalled;
    private Task? _closing;
    private Exception? _failure;
    public Exception? Failure { get { lock (_gate) return _failure; } }
    public OpaqueFrameScheduler(ITransportConnection connection, int totalBudgetBytes, int perLaneBudgetBytes)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (totalBudgetBytes is < 1 or > 67108864 || perLaneBudgetBytes < 1 || perLaneBudgetBytes > totalBudgetBytes) throw new ArgumentOutOfRangeException(nameof(totalBudgetBytes));
        _connection = connection; _totalBudget = totalBudgetBytes; _laneBudget = perLaneBudgetBytes; _pump = Task.Run(PumpAsync);
    }
    public Lane OpenLane(FrameLaneKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!SessionId.TryParse(key.Session.Value, out _) || key.Owner.Value == Guid.Empty || string.IsNullOrWhiteSpace(key.Channel.Value) || key.Channel.Value.Any(char.IsControl) || key.Generation.Value <= 0)
            throw new ArgumentException("Initialized owner/session/channel/generation required");
        lock (_gate)
        {
            var history = (key.Session, key.Owner, key.Channel);
            if (_stopping || _lanes.Count >= 64 || _lanes.ContainsKey(key) ||
                _generations.TryGetValue(history, out var last) && key.Generation.Value <= last ||
                _order.Any(lane => (lane.Key.Session, lane.Key.Owner, lane.Key.Channel) == history) ||
                !_generations.ContainsKey(history) && _generations.Count >= 256)
                throw new InvalidOperationException("Stopped scheduler, unresolved prior generation or lane budget exceeded");
            var lane = new Lane(this, key); _generations[history] = key.Generation.Value; _lanes.Add(key, lane); _order.Add(lane); return lane;
        }
    }
    public async Task<Lane> OpenOwnedLaneAsync(IResourceScope resources, FrameLaneKey key)
    {
        ArgumentNullException.ThrowIfNull(resources); var lane = OpenLane(key);
        try { resources.Defer(() => new ValueTask(lane.CloseAsync())); return lane; }
        catch (Exception registration)
        {
            try { await lane.CloseAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(registration, cleanup); }
            throw;
        }
    }
    internal sealed record FrameResult(TransportSendReceipt? Receipt, Exception? Error);
    internal sealed record Frame(byte[] Bytes, CancellationToken Token)
    { internal readonly TaskCompletionSource<FrameResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public sealed class Lane
    {
        internal readonly OpaqueFrameScheduler Scheduler;
        internal readonly Queue<Frame> Queue = new();
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Closing, Inflight;
        internal int Reserved;
        public FrameLaneKey Key { get; }
        internal Lane(OpaqueFrameScheduler scheduler, FrameLaneKey key) { Scheduler = scheduler; Key = key; }
        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> encodedFrame, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (encodedFrame.Length == 0 || encodedFrame.Length > Scheduler._connection.Descriptor.MaximumSendBytes) throw new ArgumentOutOfRangeException(nameof(encodedFrame));
            Frame frame;
            lock (Scheduler._gate)
            {
                if (Closing || Scheduler._stopping || Queue.Count >= 256 || encodedFrame.Length > Scheduler._laneBudget - Reserved || encodedFrame.Length > Scheduler._totalBudget - Scheduler._reserved)
                    throw new InvalidOperationException("Lane unavailable or bounded frame budget exceeded");
                frame = new(encodedFrame.ToArray(), cancellationToken); Reserved += frame.Bytes.Length; Scheduler._reserved += frame.Bytes.Length;
                Queue.Enqueue(frame); Scheduler.Wake();
            }
            // Cancellation abandons this caller's wait; queued cancelled work is skipped, in-flight bytes must quiesce.
            var result = await frame.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.Error != null) ExceptionDispatchInfo.Capture(result.Error).Throw();
            return result.Receipt!;
        }
        public Task CloseAsync() { lock (Scheduler._gate) { Scheduler.StopLane(this); return Closed.Task; } }
    }
    private void StopLane(Lane lane)
    {
        lane.Closing = true;
        while (lane.Queue.TryDequeue(out var frame))
        {
            lane.Reserved -= frame.Bytes.Length; _reserved -= frame.Bytes.Length;
            frame.Completion.TrySetResult(new(null, _failure ?? new OperationCanceledException("Lane owner stopped")));
        }
        CompleteLane(lane);
    }
    private void CompleteLane(Lane lane)
    {
        if (!lane.Closing || lane.Inflight) return;
        _lanes.Remove(lane.Key); _order.Remove(lane); lane.Closed.TrySetResult();
    }
    private void Wake() { if (!_signalled) { _signalled = true; _signal.Release(); } }
    private async Task PumpAsync()
    {
        while (true)
        {
            await _signal.WaitAsync().ConfigureAwait(false);
            Lane? lane = null; Frame? frame = null;
            lock (_gate)
            {
                _signalled = false;
                if (_stopping) return;
                var start = _last == null ? 0 : (_order.IndexOf(_last) + 1) % Math.Max(1, _order.Count);
                for (var offset = 0; offset < _order.Count; offset++)
                {
                    var candidate = _order[(start + offset) % _order.Count];
                    if (candidate.Closing || candidate.Queue.Count == 0) continue;
                    lane = candidate; frame = candidate.Queue.Dequeue(); lane.Inflight = true; _last = lane; break;
                }
                if (_order.Any(item => item.Queue.Count > 0)) Wake();
            }
            if (lane == null || frame == null) continue;
            FrameResult result;
            if (frame.Token.IsCancellationRequested) result = new(null, new OperationCanceledException(frame.Token));
            else try
            {
                // A business token must never cancel a shared stream after a frame write has begun.
                var receipt = await _connection.SendAsync(frame.Bytes, CancellationToken.None).ConfigureAwait(false);
                if (receipt.BytesTransferred != frame.Bytes.Length) throw new IOException("Transport returned an incomplete local transfer");
                result = new(receipt, null);
            }
            catch (Exception error)
            {
                result = new(null, error);
                lock (_gate) { _failure = error; _stopping = true; foreach (var item in _order.ToArray()) StopLane(item); }
            }
            lock (_gate)
            {
                lane.Inflight = false; lane.Reserved -= frame.Bytes.Length; _reserved -= frame.Bytes.Length;
                frame.Completion.TrySetResult(result); CompleteLane(lane);
                if (_stopping) return;
            }
        }
    }
    public Task CloseAsync()
    {
        lock (_gate)
        {
            if (_closing != null) return _closing;
            _stopping = true; foreach (var lane in _order.ToArray()) StopLane(lane); Wake();
            return _closing = Task.Run(async () => { await _pump.ConfigureAwait(false); _signal.Dispose(); });
        }
    }
}
