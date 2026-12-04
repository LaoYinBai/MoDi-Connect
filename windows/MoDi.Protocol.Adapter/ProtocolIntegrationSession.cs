#if MODI_PROTOCOL_INTEGRATION
using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Keeps one native owner and record reader across the provisional and bound usages.</summary>
internal sealed partial class ProtocolIntegrationSession
    : IProtocolSessionLease, IProtocolAuthorizationStatus, IProtocolLocalCapabilities, IProtocolCompanionSession
{
    private readonly ProtocolSession _native;
    private readonly ProtocolHostIo _io;
    private readonly ProtocolHostDriver _driver;
    private readonly ProtocolHostSessionState _state;
    private readonly ProtocolUsageHandoff _handoff;
    private readonly ProtocolRecordReader _reader;
    private readonly Func<ulong> _now;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly SemaphoreSlim _transfer = new(1, 1);
    private readonly Action<ProtocolIntegrationSession> _unregister;
    private readonly bool _incoming;
    private ulong _capabilitiesRevision;
    private IReadOnlyList<ProvidedService> _localCapabilities = [];
    private bool _localCapabilitiesPublished;
    private volatile ProtocolSessionBinding? _binding;
    private byte[]? _prefetched;
    private Task? _receiver, _close;
    private volatile PluginFailure? _failure;
    private volatile bool _closing, _closed;

    internal ProtocolIntegrationSession(ProtocolSession native, ProtocolHostIo io, ProtocolHostDriver driver,
        ProtocolHostSessionState state, ProtocolUsageHandoff handoff, ProtocolRecordReader reader, Func<ulong> now,
        bool incoming, string provider, Action<ProtocolIntegrationSession> unregister)
    {
        _native = native;
        _io = io;
        _driver = driver;
        _state = state;
        _handoff = handoff;
        _reader = reader;
        _now = now;
        _incoming = incoming;
        _audioCommands = new(io, provider, incoming);
        _unregister = unregister;
    }

    internal async Task AuthenticateAsync(byte[] path, byte[]? firstOffer, RecordCursor records,
        CancellationToken token)
    {
        await SubmitAsync(() => path, token).ConfigureAwait(false);
        if (firstOffer is not null) await SubmitAsync(() => _io.Receive(firstOffer), token).ConfigureAwait(false);
        await ReceiveAsync(records, provisional: true, token).ConfigureAwait(false);
        _prefetched = await records.StopAsync().ConfigureAwait(false);
    }

    internal ProtocolAdmissionHandoff CreateHandoff(IProtocolAdmissionUsage usage, PluginInstanceId owner)
    {
        return ProtocolAdmissionHandoff.FromNative(usage, owner, _state, async (bound, token) =>
        {
            await _transfer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_closing) throw new InvalidOperationException("Native Session is closing");
                await _handoff.TransferAsync(bound.SendAsync, bound.ReleaseAsync, token).ConfigureAwait(false);
                _binding = bound.Binding;
                _receiver = Task.Run(() => MonitorAsync(bound));
                return this;
            }
            finally { _transfer.Release(); }
        }, () => CloseAsync(default));
    }

    private async Task MonitorAsync(IProtocolConnectionUsage bound)
    {
        try
        {
            await using var records = new RecordCursor(_reader, bound.ReceiveAsync, _stop.Token, provisional: false);
            if (Interlocked.Exchange(ref _prefetched, null) is { } prefetched)
                await ReceiveRecordAsync(prefetched, provisional: false, _stop.Token).ConfigureAwait(false);
            await ReceiveAsync(records, provisional: false, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            _failure = new(PluginFailureCode.Unavailable, "protocol-receive:" + error.GetType().Name);
            _companionEvents.Writer.TryComplete(error);
        }
    }

    private async Task ReceiveAsync(RecordCursor records, bool provisional, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            await SubmitAsync(() => [], token).ConfigureAwait(false);
            var phase = _state.Phase;
            if (provisional && phase == ProtocolSessionPhase.Authenticated) return;
            if (phase != (provisional ? ProtocolSessionPhase.Authenticating : ProtocolSessionPhase.Authenticated))
                throw new IOException("Native session ended");
            var read = records.StartRead();
            if (!read.IsCompleted)
            {
                ulong now = _now();
                ulong due = _native.GetSnapshot().NextDeadlineUs ?? ulong.MaxValue;
                int delay = due > now ? (int)Math.Clamp((due - now) / 1000, 1UL, 250UL) : 1;
                // Keep the same in-flight read while waking for native deadlines.
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                var timer = Task.Delay(delay, wake.Token);
                if (await Task.WhenAny(read, timer).ConfigureAwait(false) == timer)
                    continue;
                await wake.CancelAsync().ConfigureAwait(false);
            }
            var record = await records.TakeAsync().ConfigureAwait(false);
            await ReceiveRecordAsync(record, provisional, token).ConfigureAwait(false);
        }
    }

    private async Task ReceiveRecordAsync(byte[] record, bool provisional, CancellationToken token)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            await _commands.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_closing) throw new OperationCanceledException("Native session is closing");
                byte[] cmd = _io.Receive(record);
                var result = await _native.DriveAsync(cmd, _now(), 32, token).ConfigureAwait(false);
                if (result.Status == NativeStatus.WrongState && !provisional && _state.Phase == ProtocolSessionPhase.Authenticated)
                {
                    await DriveAsync([], token).ConfigureAwait(false);
                    return;
                }
                if (result.Status == NativeStatus.Backpressure)
                {
                    await DriveAsync([], token).ConfigureAwait(false);
                }
                else if (result.Status != NativeStatus.Ok)
                {
                    throw new ProtocolException(result.Status);
                }
                else
                {
                    await _driver.DrainAsync(64, token).ConfigureAwait(false);
                    if (_native.GetSnapshot().WorkRemaining)
                        await DriveAsync([], token).ConfigureAwait(false);
                    return;
                }
            }
            finally { _commands.Release(); }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
        throw new IOException("Native protocol receive backpressure did not clear");
    }

    internal sealed class RecordCursor : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly IAsyncEnumerator<byte[]> _records;
        private Task<bool>? _read;
        private bool _disposed;

        internal RecordCursor(ProtocolRecordReader reader,
            Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> receive, CancellationToken token, bool provisional)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            _records = reader.ReadAsync(receive(_stop.Token), _stop.Token, endsConnection: !provisional).GetAsyncEnumerator();
        }

        internal Task<bool> StartRead() => _read ??= _records.MoveNextAsync().AsTask();

        internal async Task<byte[]> TakeAsync()
        {
            var pending = StartRead();
            try
            {
                if (!await pending.ConfigureAwait(false))
                    throw new EndOfStreamException("Physical protocol input ended");
                return _records.Current;
            }
            finally { _read = null; }
        }

        internal async Task<byte[]?> StopAsync()
        {
            if (_disposed) return null;
            _disposed = true;
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                return _read is not null && await _read.ConfigureAwait(false) ? _records.Current : null;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return null; }
            finally
            {
                try { await _records.DisposeAsync().ConfigureAwait(false); }
                finally { _stop.Dispose(); }
            }
        }

        public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
    }

    private async Task SubmitAsync(Func<byte[]> build, CancellationToken token)
    {
        for (int retry = 0; retry < 200; retry++)
        {
            await _commands.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_closing) throw new OperationCanceledException("Native session is closing");
                if (await DriveAsync(build(), token, yieldOnBackpressure: true).ConfigureAwait(false))
                    return;
            }
            finally { _commands.Release(); }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
        throw new IOException("Native protocol command backpressure did not clear");
    }

    private async Task<bool> DriveAsync(byte[] input, CancellationToken token, bool yieldOnBackpressure = false)
    {
        byte[] command = input;
        bool flushedBackpressure = false;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var result = await _native.DriveAsync(command, _now(), 32, token).ConfigureAwait(false);
            if (result.Status is not (NativeStatus.Ok or NativeStatus.Backpressure))
                throw new ProtocolException(result.Status);
            bool more = await _driver.DrainAsync(64, token).ConfigureAwait(false);
            if (result.Status == NativeStatus.Ok && !more && !_native.GetSnapshot().WorkRemaining) return true;
            if (result.Status == NativeStatus.Backpressure && command.Length > 0)
            {
                if (!flushedBackpressure)
                {
                    flushedBackpressure = true;
                    var flush = await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, _now(), 32, token).ConfigureAwait(false);
                    if (flush.Status is not (NativeStatus.Ok or NativeStatus.Backpressure))
                        throw new ProtocolException(flush.Status);
                    await _driver.DrainAsync(64, token).ConfigureAwait(false);
                    continue;
                }
                if (yieldOnBackpressure) return false;
            }
            if (result.Status == NativeStatus.Ok) command = [];
        }
        throw new IOException("Native protocol work could not be drained");
    }

    public ProtocolSessionSnapshot GetSnapshot()
    {
        var binding = _binding ?? throw new InvalidOperationException("Session usage has not been bound");
        var phase = _closed ? ProtocolSessionPhase.Closed : _failure is not null ? ProtocolSessionPhase.Failed :
            _closing ? ProtocolSessionPhase.Closing : _state.Phase;
        return new(binding, phase, phase == ProtocolSessionPhase.Authenticated ? _state.PeerCapabilities : [], _failure);
    }

    public async IAsyncEnumerable<ProtocolSessionSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken token)
    {
        ProtocolSessionSnapshot? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = GetSnapshot();
            if (previous != snapshot) yield return snapshot;
            if (snapshot.Phase is ProtocolSessionPhase.Closed or ProtocolSessionPhase.Failed or ProtocolSessionPhase.Revoked)
                yield break;
            previous = snapshot;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    internal bool IsCurrent(ProtocolSessionBinding binding) =>
        binding == _binding && GetSnapshot().Phase == ProtocolSessionPhase.Authenticated;

    public ProtocolAuthorizationMode? GetCurrentAuthorizationMode(ProtocolSessionBinding binding) =>
        IsCurrent(binding) ? _state.AuthorizationMode : null;

    public ProtocolSessionBinding Binding => _binding ?? throw new InvalidOperationException("Session usage has not been bound");

    public async Task UpdateLocalCapabilitiesAsync(IReadOnlyList<ProvidedService> capabilities, CancellationToken token)
    {
        var snapshot = capabilities.ToArray();
        for (int retry = 0; retry < 200; retry++)
        {
            await _commands.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_closing) throw new OperationCanceledException("Native session is closing");
                if (GetSnapshot().Phase != ProtocolSessionPhase.Authenticated)
                    throw new InvalidOperationException("Session cannot publish capabilities");
                ulong nextRevision = checked(_capabilitiesRevision + 1);
                byte[] encoded = ProtocolHostCapabilities.Encode(snapshot, nextRevision, _incoming);
                if (await DriveAsync(_io.Command(18, encoded), token, yieldOnBackpressure: true).ConfigureAwait(false))
                {
                    _capabilitiesRevision = nextRevision;
                    _localCapabilities = snapshot;
                    _localCapabilitiesPublished = true;
                    return;
                }
            }
            finally { _commands.Release(); }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
        throw new IOException("Native capability publication backpressure did not clear");
    }

    public Task CloseAsync(CancellationToken token)
    {
        lock (_gate)
        {
            _closing = true;
            return (_close ??= Task.Run(CloseCoreAsync)).WaitAsync(token);
        }
    }

    private async Task CloseCoreAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _companionEvents.Writer.TryComplete();
        await _transfer.WaitAsync().ConfigureAwait(false);
        _transfer.Release();
        if (_receiver is not null) await _receiver.ConfigureAwait(false);
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseAllChannelsBeforeStopAsync().ConfigureAwait(false);
            await StopNativeAsync().ConfigureAwait(false);
            ClearAllChannelsAfterStop();
        }
        finally { _commands.Release(); }
    }

    private async Task StopNativeAsync()
    {
        await _driver.RequestStopAsync(() =>
        {
            var result = _native.Stop(_now());
            if (result.Status is not (NativeStatus.Ok or NativeStatus.Busy))
                throw new ProtocolException(result.Status);
        }, default).ConfigureAwait(false);
        for (int turn = 0; turn < 64; turn++)
        {
            await _driver.DrainAsync(64, default).ConfigureAwait(false);
            if (ReleaseClosingChannelMessage() is { } release)
            {
                await DriveAsync(release.Command, default).ConfigureAwait(false);
                release.Accepted?.Invoke();
                continue;
            }
            if (_native.GetSnapshot().Phase == 10)
            {
                await _native.DisposeAsync().ConfigureAwait(false);
                await _driver.DisposeAsync().ConfigureAwait(false);
                _closed = true;
                _unregister(this);
                _stop.Dispose();
                return;
            }
            var result = await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, _now(), 32).ConfigureAwait(false);
            if (result.Status is not (NativeStatus.Ok or NativeStatus.Backpressure))
                throw new ProtocolException(result.Status);
        }
        throw new IOException("Native Session cleanup did not converge");
    }
}
#endif
