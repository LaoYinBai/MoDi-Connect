#if MODI_PROTOCOL_INTEGRATION
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;

namespace MoDi.Protocol.Adapter;

/// <summary>Keeps one native owner and per-path single record readers across provisional and bound usages.</summary>
internal sealed partial class ProtocolIntegrationSession
    : IProtocolSessionLease, IProtocolAuthorizationStatus, IProtocolLocalCapabilities, IProtocolCompanionSession, IProtocolSessionMultiPathControl
{
    private sealed class AttachedPath
    {
        public required uint Alias { get; init; }
        public required byte[] UsageId { get; init; }
        public required ulong IoGeneration { get; init; }
        public required ConnectionId ConnectionId { get; init; }
        public required TransportProviderId ProviderId { get; init; }
        public required ExecutionGeneration ConnectionGeneration { get; init; }
        public required ProtocolHostIo Io { get; init; }
        public required Func<CancellationToken, Task> ReleaseUsage { get; init; }
        public required CancellationTokenSource Stop { get; init; }
        public Task? ReaderTask { get; set; }
        public RecordCursor? Cursor { get; set; }
        public volatile bool Detaching;
    }

    private readonly ProtocolSession _native;
    private readonly ProtocolHostIo _io;
    private readonly ProtocolHostDriver _driver;
    private readonly ProtocolHostSessionState _state;
    private readonly ProtocolUsageHandoff _handoff;
    private readonly ProtocolRecordReader _reader;
    private readonly Func<ulong> _now;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _primaryStop;
    private readonly object _gate = new();
    private readonly object _pathGate = new();
    private readonly Dictionary<uint, AttachedPath> _pathsByAlias = [];
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly SemaphoreSlim _transfer = new(1, 1);
    private readonly Action<ProtocolIntegrationSession> _unregister;
    private readonly bool _incoming;
    private readonly PluginInstanceId _ownerId;
    private readonly byte[] _nativeInstance;
    private readonly ulong _initialIoGeneration;
    private readonly string _primaryProvider;
    private readonly Func<IReadOnlyList<TransportProviderDescriptor>>? _transportProviders;
    private uint _nextPathAlias = 1;
    private string _cachedPathSignature = "";
    private IReadOnlyList<ProtocolVerifiedPathSnapshot> _cachedActivePaths = [];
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
        bool incoming, string provider, Action<ProtocolIntegrationSession> unregister,
        PluginInstanceId ownerId = default, byte[]? nativeInstance = null, ulong initialIoGeneration = 1,
        Func<IReadOnlyList<TransportProviderDescriptor>>? transportProviders = null)
    {
        _native = native;
        _io = io;
        _driver = driver;
        _state = state;
        _handoff = handoff;
        _reader = reader;
        _now = now;
        _incoming = incoming;
        _ownerId = ownerId;
        _nativeInstance = nativeInstance?.ToArray() ?? new byte[16];
        _initialIoGeneration = initialIoGeneration;
        _primaryProvider = provider;
        _transportProviders = transportProviders;
        _primaryStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _audioCommands = new(io, provider, incoming);
        _unregister = unregister;
    }

    internal ProtocolHostIo? ResolveUsage(uint alias, ulong generation)
    {
        if (alias == 1 && generation == _initialIoGeneration) return _io;
        lock (_pathGate)
        {
            return _pathsByAlias.TryGetValue(alias, out var path) && path.IoGeneration == generation ? path.Io : null;
        }
    }

    internal Task SubmitControlAsync(Func<byte[]> build, CancellationToken token) => SubmitAsync(build, token);

    internal async Task AuthenticateAsync(byte[] path, byte[]? firstOffer, RecordCursor records,
        CancellationToken token)
    {
        await SubmitAsync(() => path, token).ConfigureAwait(false);
        if (firstOffer is not null) await SubmitAsync(() => _io.Receive(firstOffer), token).ConfigureAwait(false);
        await ReceiveAsync(records, _io, provisional: true, token).ConfigureAwait(false);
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
                async Task ReleasePrimaryUsageAsync(CancellationToken releaseToken)
                {
                    await StopPathCursorAsync(1).ConfigureAwait(false);
                    await bound.ReleaseAsync(releaseToken).ConfigureAwait(false);
                }
                await _handoff.TransferAsync(bound.SendAsync, ReleasePrimaryUsageAsync, token).ConfigureAwait(false);
                _binding = bound.Binding;
                lock (_pathGate)
                {
                    _pathsByAlias[1] = new AttachedPath
                    {
                        Alias = 1,
                        UsageId = _nativeInstance,
                        IoGeneration = _initialIoGeneration,
                        ConnectionId = bound.Binding.ConnectionId,
                        ProviderId = bound.Descriptor.Id,
                        ConnectionGeneration = bound.Binding.ConnectionGeneration,
                        Io = _io,
                        ReleaseUsage = ReleasePrimaryUsageAsync,
                        Stop = _primaryStop,
                    };
                }
                _receiver = Task.Run(() => MonitorPathAsync(bound, _reader, _io, 1, _primaryStop, isPrimary: true));
                lock (_pathGate)
                {
                    if (_pathsByAlias.TryGetValue(1, out var primary)) primary.ReaderTask = _receiver;
                }
                return this;
            }
            finally { _transfer.Release(); }
        }, () => CloseAsync(default));
    }

    private async Task MonitorPathAsync(IProtocolConnectionUsage bound, ProtocolRecordReader reader, ProtocolHostIo pathIo,
        uint alias, CancellationTokenSource pathStop, bool isPrimary)
    {
        var records = new RecordCursor(reader, bound.ReceiveAsync, pathStop.Token, provisional: false);
        lock (_pathGate)
        {
            if (_pathsByAlias.TryGetValue(alias, out var registered))
                registered.Cursor = records;
        }
        try
        {
            await using (records.ConfigureAwait(false))
            {
                if (isPrimary && Interlocked.Exchange(ref _prefetched, null) is { } prefetched)
                    await ReceiveRecordAsync(prefetched, pathIo, provisional: false, pathStop.Token).ConfigureAwait(false);
                await ReceiveAsync(records, pathIo, provisional: false, pathStop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested || pathStop.IsCancellationRequested || records.IsStopped) { }
        catch (Exception error)
        {
            lock (_pathGate)
            {
                if (_pathsByAlias.TryGetValue(alias, out var entry)) entry.Detaching = true;
            }
            try
            {
                await TryRevokePathOnNativeAsync(alias, pathIo, reason: 1, CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* Best-effort path revocation on physical stream loss. */ }

            if (_closing || _closed || _state.Phase == ProtocolSessionPhase.Authenticated || _state.Phase == ProtocolSessionPhase.Closed)
                return;

            _failure = new(PluginFailureCode.Unavailable, "protocol-receive:" + error.GetType().Name);
            _companionEvents.Writer.TryComplete(error);
        }
        finally
        {
            lock (_pathGate)
            {
                if (_pathsByAlias.TryGetValue(alias, out var registered) && ReferenceEquals(registered.Cursor, records))
                    registered.Cursor = null;
            }
        }
    }

    private async Task StopPathCursorAsync(uint alias)
    {
        RecordCursor? cursor = null;
        lock (_pathGate)
        {
            if (_pathsByAlias.TryGetValue(alias, out var attached))
                cursor = attached.Cursor;
        }
        if (cursor is not null)
            await cursor.StopAsync().ConfigureAwait(false);
    }

    private async Task ReceiveAsync(RecordCursor records, ProtocolHostIo pathIo, bool provisional, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            bool drained = true;
            if (provisional)
            {
                await SubmitAsync(() => [], token).ConfigureAwait(false);
            }
            else
            {
                await _commands.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (_closing) throw new OperationCanceledException("Native session is closing");
                    drained = await DriveAsync([], token, yieldOnBackpressure: true).ConfigureAwait(false);
                }
                finally { _commands.Release(); }
            }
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
                if (!drained && delay > 5) delay = 5;
                else if (_hasPendingClosingDeliveries && delay > 10) delay = 10;
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                var timer = Task.Delay(delay, wake.Token);
                if (await Task.WhenAny(read, timer).ConfigureAwait(false) == timer)
                    continue;
                await wake.CancelAsync().ConfigureAwait(false);
            }
            var record = await records.TakeAsync().ConfigureAwait(false);
            await ReceiveRecordAsync(record, pathIo, provisional, token).ConfigureAwait(false);
        }
    }

    private async Task ReceiveRecordAsync(byte[] record, ProtocolHostIo pathIo, bool provisional, CancellationToken token)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            await _commands.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_closing) throw new OperationCanceledException("Native session is closing");
                var ioToken = !provisional ? _stop.Token : token;
                byte[] cmd = pathIo.Receive(record);
                var result = await _native.DriveAsync(cmd, _now(), 32, ioToken).ConfigureAwait(false);
                if (result.Status == NativeStatus.WrongState && !provisional && _state.Phase == ProtocolSessionPhase.Authenticated)
                {
                    await DriveAsync([], ioToken, yieldOnBackpressure: true).ConfigureAwait(false);
                    return;
                }
                if (result.Status == NativeStatus.Backpressure)
                {
                    await DriveAsync([], ioToken, yieldOnBackpressure: !provisional).ConfigureAwait(false);
                }
                else if (result.Status != NativeStatus.Ok)
                {
                    throw new ProtocolException(result.Status);
                }
                else
                {
                    _releasedClosingDelivery = false;
                    bool more = await _driver.DrainAsync(64, ioToken).ConfigureAwait(false);
                    CompleteClosingChannelsIfNoActivePaths();
                    if (more || _releasedClosingDelivery || _native.GetSnapshot().WorkRemaining)
                        await DriveAsync([], ioToken, yieldOnBackpressure: !provisional).ConfigureAwait(false);
                    CompleteClosingChannelsIfNoActivePaths();
                    return;
                }
            }
            finally { _commands.Release(); }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
        throw new IOException("Native protocol receive backpressure did not clear");
    }

    public async Task<ProtocolVerifiedPathSnapshot> AttachPathAsync(IProtocolConnectionUsage usage, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(usage);
        token.ThrowIfCancellationRequested();
        var sessionBinding = Binding;
        if (_closing || _closed || GetSnapshot().Phase != ProtocolSessionPhase.Authenticated)
            throw new InvalidOperationException("Authenticated Session is required before attaching a candidate path");
        if (!usage.IsActive || (_ownerId.Value != Guid.Empty && usage.OwnerId != _ownerId))
            throw new ArgumentException("Candidate path usage is inactive or belongs to another protocol owner", nameof(usage));
        if (usage.Binding.SessionId != sessionBinding.SessionId ||
            usage.Binding.LocalPeer != sessionBinding.LocalPeer ||
            usage.Binding.ExpectedPeer != sessionBinding.ExpectedPeer ||
            usage.Binding.ConnectionId.Value == Guid.Empty ||
            usage.Binding.ConnectionGeneration.Value <= 0)
            throw new ArgumentException("Candidate path binding does not match this authenticated Session", nameof(usage));
        int maxRecordBytes = Math.Min(usage.Descriptor.MaximumSendBytes, 65_575);
        if (maxRecordBytes < 296)
            throw new ArgumentException("Candidate transport lacks minimum protocol record capacity (296 bytes)", nameof(usage));
        if (_nativeInstance.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidOperationException("Session does not support multi-path attachment");

        AttachedPath entry;
        byte[] addCommand;
        lock (_pathGate)
        {
            if (_pathsByAlias.Values.Any(existing => !existing.Detaching && existing.ConnectionId == usage.Binding.ConnectionId))
                throw new InvalidOperationException("Connection is already attached to this Session");
            if (_pathsByAlias.Count >= 32)
                throw new InvalidOperationException("Session path budget exceeded");
            uint alias = checked(++_nextPathAlias);
            ulong ioGeneration = checked((ulong)usage.Binding.ConnectionGeneration.Value);
            byte[] usageNonce = Guid.NewGuid().ToByteArray(bigEndian: true);
            byte[] pathGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
            var pathStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            async Task ReleaseAttachedUsageAsync(CancellationToken releaseToken)
            {
                await StopPathCursorAsync(alias).ConfigureAwait(false);
                await usage.ReleaseAsync(releaseToken).ConfigureAwait(false);
            }
            var pathIo = new ProtocolHostIo(_nativeInstance, alias, ioGeneration, usage.SendAsync, ReleaseAttachedUsageAsync);
            byte[] endpoint = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(endpoint, alias);
            addCommand = pathIo.AddPath(usageNonce, usage.Binding.ConnectionId.Value, usage.Descriptor, endpoint, pathGrant, 1, probeSeedBytes: 256);
            entry = new AttachedPath
            {
                Alias = alias,
                UsageId = usageNonce,
                IoGeneration = ioGeneration,
                ConnectionId = usage.Binding.ConnectionId,
                ProviderId = usage.Descriptor.Id,
                ConnectionGeneration = usage.Binding.ConnectionGeneration,
                Io = pathIo,
                ReleaseUsage = ReleaseAttachedUsageAsync,
                Stop = pathStop,
            };
            _pathsByAlias[alias] = entry;
        }

        var pathReader = new ProtocolRecordReader(usage.Descriptor.DeliveryMode, maxRecordBytes, (bytes, stream) =>
        {
            var hint = ProtocolSession.InspectRecord(bytes.Span, stream);
            return new(hint.Status switch
            {
                NativeStatus.Ok => ProtocolRecordStatus.Complete,
                NativeStatus.WouldBlock => ProtocolRecordStatus.NeedMore,
                _ => ProtocolRecordStatus.Invalid,
            }, checked((int)hint.Bytes));
        });
        entry.ReaderTask = Task.Run(() => MonitorPathAsync(usage, pathReader, entry.Io, entry.Alias, entry.Stop, isPrimary: false));

        using var validationWindow = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        validationWindow.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await SubmitAsync(() => addCommand, validationWindow.Token).ConfigureAwait(false);
            while (true)
            {
                validationWindow.Token.ThrowIfCancellationRequested();
                if (_closing || _closed || GetSnapshot().Phase != ProtocolSessionPhase.Authenticated)
                    throw new IOException("Session left Authenticated before candidate path reached verified state");
                if (IsPathVerified(entry))
                {
                    return new ProtocolVerifiedPathSnapshot(
                        checked((int)entry.Alias),
                        entry.ConnectionId,
                        entry.ProviderId,
                        entry.ConnectionGeneration);
                }
                if (entry.Detaching)
                    throw new IOException("Candidate path closed before native reachability validation completed");
                await SubmitAsync(() => [], validationWindow.Token).ConfigureAwait(false);
                await Task.Delay(20, validationWindow.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            await DetachPathEntryAsync(entry, releaseDirectlyIfUnaccepted: true, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> DetachPathAsync(ConnectionId connectionId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        AttachedPath? target;
        lock (_pathGate)
        {
            target = _pathsByAlias.Values.FirstOrDefault(item => !item.Detaching && item.ConnectionId == connectionId);
            if (target is null) return false;
            target.Detaching = true;
        }
        await DetachPathEntryAsync(target, releaseDirectlyIfUnaccepted: false, token).ConfigureAwait(false);
        return true;
    }

    public async Task RequestRekeyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_closing || _closed || GetSnapshot().Phase != ProtocolSessionPhase.Authenticated)
            throw new InvalidOperationException("Authenticated Session is required for key epoch rotation");
        byte[] body = new byte[17];
        body[0] = _incoming ? (byte)1 : (byte)0;
        RandomNumberGenerator.Fill(body.AsSpan(1, 16));
        await SubmitAsync(() => _io.Command(13, body), token).ConfigureAwait(false);
    }

    private bool IsPathVerified(AttachedPath entry) =>
        _state.GetActivePathScopes().Any(active =>
            active.Alias == entry.Alias &&
            active.Generation == entry.IoGeneration &&
            active.UsageId.AsSpan().SequenceEqual(entry.UsageId));

    private async Task DetachPathEntryAsync(AttachedPath entry, bool releaseDirectlyIfUnaccepted, CancellationToken token)
    {
        entry.Detaching = true;
        await entry.Stop.CancelAsync().ConfigureAwait(false);
        bool revokedOnNative = false;
        if (!_closing && !_closed)
        {
            revokedOnNative = await TryRevokePathOnNativeAsync(entry.Alias, entry.Io, reason: 0, token).ConfigureAwait(false);
        }
        if (entry.ReaderTask is not null)
        {
            try { await entry.ReaderTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }
        if (!revokedOnNative && releaseDirectlyIfUnaccepted)
        {
            try { await entry.ReleaseUsage(CancellationToken.None).ConfigureAwait(false); }
            catch { }
            lock (_pathGate)
            {
                if (_state.TryGetPathBindingNonce(entry.Alias) is null)
                    _pathsByAlias.Remove(entry.Alias);
            }
        }
        entry.Stop.Dispose();
    }

    private async Task<bool> TryRevokePathOnNativeAsync(uint alias, ProtocolHostIo pathIo, ushort reason, CancellationToken token)
    {
        if (_state.TryGetPathBindingNonce(alias) is not { Length: 16 } nonce) return false;
        byte[] body = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(body, alias);
        nonce.CopyTo(body, 4);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(20), reason);
        await SubmitAsync(() => pathIo.Command(3, body), token).ConfigureAwait(false);
        return true;
    }

    internal sealed class RecordCursor : IAsyncDisposable
    {
        private readonly object _readGate = new();
        private readonly SemaphoreSlim _cursorGate = new(1, 1);
        private readonly CancellationTokenSource _stop;
        private readonly IAsyncEnumerator<byte[]> _records;
        private readonly bool _provisional;
        private Task<byte[]?>? _read;
        private volatile bool _stopped;
        private bool _disposed;

        internal RecordCursor(ProtocolRecordReader reader,
            Func<CancellationToken, IAsyncEnumerable<ReadOnlyMemory<byte>>> receive, CancellationToken token, bool provisional)
        {
            _provisional = provisional;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            _records = reader.ReadAsync(receive(_stop.Token), _stop.Token, endsConnection: !provisional).GetAsyncEnumerator();
        }

        internal bool IsStopped => _stopped;

        private async Task<byte[]?> MoveNextRecordAsync()
        {
            if (_stopped) throw new OperationCanceledException();
            try { await _cursorGate.WaitAsync(_stop.Token).ConfigureAwait(false); }
            catch (ObjectDisposedException) { throw new OperationCanceledException(); }
            try
            {
                if (_disposed || _stopped) throw new OperationCanceledException();
                if (!await _records.MoveNextAsync().ConfigureAwait(false))
                    return null;
                return _records.Current;
            }
            finally { _cursorGate.Release(); }
        }

        internal Task<byte[]?> StartRead()
        {
            lock (_readGate) return _read ??= MoveNextRecordAsync();
        }

        internal async Task<byte[]> TakeAsync()
        {
            var pending = StartRead();
            try
            {
                return await pending.ConfigureAwait(false)
                    ?? throw new EndOfStreamException("Physical protocol input ended");
            }
            finally
            {
                lock (_readGate)
                {
                    if (ReferenceEquals(_read, pending)) _read = null;
                }
            }
        }

        internal async Task<byte[]?> StopAsync()
        {
            _stopped = true;
            try { await _stop.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            await _cursorGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return null;
                _disposed = true;
                Task<byte[]?>? pending;
                lock (_readGate) { pending = _read; _read = null; }
                byte[]? buffered = null;
                try
                {
                    if (pending is not null)
                    {
                        try { buffered = await pending.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (_stop.IsCancellationRequested || _stopped) { }
                        catch when (!_provisional) { }
                    }
                }
                finally
                {
                    try { await _records.DisposeAsync().ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested || _stopped) { }
                    catch when (!_provisional) { }
                }
                return buffered;
            }
            finally
            {
                _cursorGate.Release();
                try { _stop.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        public ValueTask DisposeAsync() => new(StopAsync());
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
            if (attempt == 0) token.ThrowIfCancellationRequested();
            var ioToken = _closing ? token : (_binding is not null ? _stop.Token : token);
            ioToken.ThrowIfCancellationRequested();
            var result = await _native.DriveAsync(command, _now(), 32, ioToken).ConfigureAwait(false);
            if (result.Status is not (NativeStatus.Ok or NativeStatus.Backpressure))
                throw new ProtocolException(result.Status);
            _releasedClosingDelivery = false;
            bool more = await _driver.DrainAsync(64, ioToken).ConfigureAwait(false);
            CompleteClosingChannelsIfNoActivePaths();
            if (result.Status == NativeStatus.Ok && !more && !_releasedClosingDelivery &&
                !_native.GetSnapshot().WorkRemaining) return true;
            if (result.Status == NativeStatus.Backpressure && command.Length > 0)
            {
                if (!yieldOnBackpressure || !flushedBackpressure)
                {
                    flushedBackpressure = true;
                    var flush = await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, _now(), 32, ioToken).ConfigureAwait(false);
                    if (flush.Status is not (NativeStatus.Ok or NativeStatus.Backpressure))
                        throw new ProtocolException(flush.Status);
                    await _driver.DrainAsync(64, ioToken).ConfigureAwait(false);
                    CompleteClosingChannelsIfNoActivePaths();
                    continue;
                }
                if (yieldOnBackpressure) return false;
            }
            if (result.Status == NativeStatus.Ok) command = [];
            if (command.Length == 0 && more && !_releasedClosingDelivery && !_native.GetSnapshot().WorkRemaining)
            {
                if (yieldOnBackpressure && attempt >= 1) return input.Length > 0;
                if (attempt >= 1) await Task.Delay(5, ioToken).ConfigureAwait(false);
            }
        }
        throw new IOException("Native protocol work could not be drained");
    }

    public ProtocolSessionSnapshot GetSnapshot()
    {
        var binding = _binding ?? throw new InvalidOperationException("Session usage has not been bound");
        var phase = _closed ? ProtocolSessionPhase.Closed : _failure is not null ? ProtocolSessionPhase.Failed :
            _closing ? ProtocolSessionPhase.Closing : _state.Phase;
        var activePaths = phase == ProtocolSessionPhase.Authenticated ? ReadActivePathSnapshots() : [];
        return new(binding, phase, phase == ProtocolSessionPhase.Authenticated ? _state.PeerCapabilities : [], _failure, activePaths);
    }

    private IReadOnlyList<ProtocolVerifiedPathSnapshot> ReadActivePathSnapshots()
    {
        var scopes = _state.GetActivePathScopes();
        if (scopes.Count == 0) return [];
        lock (_pathGate)
        {
            var list = new List<ProtocolVerifiedPathSnapshot>(scopes.Count);
            foreach (var scope in scopes)
            {
                if (_pathsByAlias.TryGetValue(scope.Alias, out var registered) &&
                    registered.IoGeneration == scope.Generation &&
                    registered.UsageId.AsSpan().SequenceEqual(scope.UsageId))
                {
                    list.Add(new ProtocolVerifiedPathSnapshot(
                        checked((int)scope.Alias),
                        registered.ConnectionId,
                        registered.ProviderId,
                        registered.ConnectionGeneration));
                }
            }
            if (list.Count == 0) return [];
            string sig = string.Join('|', list.Select(p => $"{p.PathAlias}:{p.ConnectionId.Value}:{p.ProviderId.Value}:{p.ConnectionGeneration.Value}"));
            if (sig != _cachedPathSignature)
            {
                _cachedPathSignature = sig;
                _cachedActivePaths = Array.AsReadOnly(list.ToArray());
            }
            return _cachedActivePaths;
        }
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

    public long? GetTemporaryDeadlineMonotonicUs(ProtocolSessionBinding binding) =>
        IsCurrent(binding) ? _state.TemporaryDeadlineMonotonicUs : null;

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
        AttachedPath[] attached;
        lock (_pathGate) attached = _pathsByAlias.Values.ToArray();
        foreach (var path in attached)
        {
            try { await path.Stop.CancelAsync().ConfigureAwait(false); } catch { }
        }
        if (_receiver is not null) await _receiver.ConfigureAwait(false);
        foreach (var path in attached)
        {
            if (path.ReaderTask is not null && !ReferenceEquals(path.ReaderTask, _receiver))
            {
                try { await path.ReaderTask.ConfigureAwait(false); } catch { }
            }
        }
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseAllChannelsBeforeStopAsync().ConfigureAwait(false);
            try
            {
                await StopNativeAsync().ConfigureAwait(false);
            }
            finally
            {
                ClearAllChannelsAfterStop();
            }
        }
        finally { _commands.Release(); }
        foreach (var path in attached)
        {
            try { path.Stop.Dispose(); } catch { }
        }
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
            if (ReleaseClosingChannelMessage(out ulong releaseLease) is { } release)
            {
                _inFlightReleaseLease = releaseLease;
                try
                {
                    await DriveAsync(release.Command, default).ConfigureAwait(false);
                    release.Accepted?.Invoke();
                }
                finally { _inFlightReleaseLease = null; }
                continue;
            }
            if (_native.GetSnapshot().Phase == 10)
            {
                await _native.DisposeAsync().ConfigureAwait(false);
                await _driver.DisposeAsync().ConfigureAwait(false);
                _closed = true;
                _unregister(this);
                _primaryStop.Dispose();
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
