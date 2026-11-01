using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

public sealed partial class ConnectionLeasePool
{
    public sealed partial class ConnectionOwner
    {
        private ProtocolUsage? _protocolUse;
        private bool _protocolIssued;
        /// <summary>Native protocol owner only. One byte reader/serialized writer per physical connection;
        /// business instances keep separate usage leases and receive only protocol-granted Channels.</summary>
        public async Task<IProtocolConnectionUsage> AcquireProtocolUsageAsync(IResourceScope resources,
            SessionRegistry.SessionHandle session, PluginInstanceId owner)
        {
            ProtocolUsage use;
            lock (_pool._gate)
            {
                var snapshot = session.GetSnapshot();
                if (_pool._shutdown != null || _phase != ConnectionOwnerPhase.Active || _wire.State != TransportConnectionState.Connected ||
                    !_pool._sessions.Owns(session) || !_pool._owners.TryGetValue(_id, out var current) || current != this ||
                    snapshot.RemotePeer != _peer || snapshot.Phase is not PeerSessionPhase.Created and not PeerSessionPhase.TransportBound ||
                    owner.Value == Guid.Empty || _protocolIssued || _scheduler != null)
                    throw new InvalidOperationException("Unavailable or already assigned protocol byte owner");
                if (!_bindings.TryGetValue(session, out var binding)) _bindings.Add(session, binding = session.BindConnection(_peer, _id, _descriptor.Id));
                use = new(this, session, owner, new(snapshot.LocalPeer, snapshot.RemotePeer, snapshot.Id, _id, binding.Snapshot.BindingGeneration));
                _protocolUse = use; _protocolIssued = true;
            }
            try { resources.Defer(() => new ValueTask(use.ReleaseAsync(CancellationToken.None))); return use; }
            catch (Exception registration)
            {
                try { await use.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(registration, cleanup); }
                throw;
            }
        }
        private Task ReleaseProtocol(ProtocolUsage use)
        {
            lock (_pool._gate)
            {
                use.Closing = true;
                return use.Release ??= Task.Run(async () =>
                {
                    await use.CancelAsync().ConfigureAwait(false);
                    Task? close;
                    lock (_pool._gate) close = _close ?? (_active.Count == 0 ? BeginClose() : null);
                    // Closing the last physical connection may be necessary to unblock native I/O.
                    if (close != null) await close.ConfigureAwait(false);
                    await use.DrainAsync().ConfigureAwait(false);
                    lock (_pool._gate)
                    {
                        if (_protocolUse == use)
                        {
                            _protocolUse = null;
                            if (!_active.Any(other => other.Session == use.Session) && _bindings.Remove(use.Session, out var binding))
                                use.Session.UnbindConnection(binding);
                        }
                        close = _close ?? (_active.Count == 0 ? BeginClose() : null);
                    }
                    if (close != null) await close.ConfigureAwait(false);
                });
            }
        }
        private sealed class ProtocolUsage(ConnectionOwner connection, SessionRegistry.SessionHandle session,
            PluginInstanceId owner, ProtocolSessionBinding binding) : IProtocolConnectionUsage
        {
            internal SessionRegistry.SessionHandle Session { get; } = session;
            public PluginInstanceId OwnerId { get; } = owner;
            public ProtocolSessionBinding Binding { get; } = binding;
            public TransportProviderDescriptor Descriptor => connection._descriptor;
            internal bool Closing;
            internal Task? Release;
            private readonly CancellationTokenSource _lifetime = new();
            private readonly SemaphoreSlim _writer = new(1, 1);
            private int _inflight, _reader;
            private TaskCompletionSource? _drain;
            public bool IsActive
            {
                get { lock (connection._pool._gate) return !Closing && connection._protocolUse == this &&
                    connection._phase == ConnectionOwnerPhase.Active && connection._wire.State == TransportConnectionState.Connected &&
                    connection._pool._sessions.Owns(Session) && Session.GetSnapshot().Phase == PeerSessionPhase.TransportBound; }
            }
            private void Enter()
            {
                lock (connection._pool._gate)
                {
                    if (!IsActive) throw new InvalidOperationException("Protocol byte usage is no longer current");
                    if (_inflight++ == 0) _drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            private void Exit()
            {
                TaskCompletionSource? signal = null;
                lock (connection._pool._gate) { if (--_inflight == 0) signal = _drain; }
                signal?.TrySetResult();
            }
            public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
            {
                Enter();
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                    await _writer.WaitAsync(linked.Token).ConfigureAwait(false);
                    try { linked.Token.ThrowIfCancellationRequested(); return await connection._wire.SendAsync(bytes, linked.Token).ConfigureAwait(false); }
                    finally { _writer.Release(); }
                }
                finally { Exit(); }
            }
            public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
            {
                Enter(); var ownsReader = false;
                try
                {
                    if (Interlocked.CompareExchange(ref _reader, 1, 0) != 0) throw new InvalidOperationException("Protocol usage already has a reader");
                    ownsReader = true;
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
                    await foreach (var bytes in connection._wire.ReceiveAsync(linked.Token).WithCancellation(linked.Token).ConfigureAwait(false))
                    { linked.Token.ThrowIfCancellationRequested(); yield return bytes; }
                }
                finally { if (ownsReader) Volatile.Write(ref _reader, 0); Exit(); }
            }
            internal Task CancelAsync() => _lifetime.CancelAsync();
            internal Task DrainAsync() { lock (connection._pool._gate) return _drain?.Task ?? Task.CompletedTask; }
            public Task ReleaseAsync(CancellationToken cancellationToken)
            {
                var operation = connection.ReleaseProtocol(this);
                return cancellationToken.CanBeCanceled ? operation.WaitAsync(cancellationToken) : operation;
            }
        }
    }
}
