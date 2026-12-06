using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

/// <summary>Provisional single reader/serialized writer; no synthetic Peer or Session. Never closes the wire.</summary>
internal sealed class ProtocolAdmissionUsage(
    ITransportConnection wire,
    ProtocolAdmissionBinding binding,
    string? invitationPresentation = null,
    ProtocolAuthorizationMode? sasMode = null,
    ProtocolAuthorizationMode? pakeMode = null,
    byte[]? pakeParameters = null,
    byte[]? pakeSecret = null)
    : IProtocolInvitationAdmissionUsage, IProtocolSasAdmissionUsage, IProtocolPakeAdmissionUsage
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _writer = new(1);
    private int _inflight, _reader;
    private bool _stopped;
    private TaskCompletionSource? _drained;
    private byte[]? _pakeParameters = pakeParameters?.ToArray();
    private byte[]? _pakeSecret = pakeSecret?.ToArray();

    public ProtocolAdmissionBinding Binding => binding;
    public TransportProviderDescriptor Descriptor => wire.Descriptor;
    public bool IsActive { get { lock (_gate) return !_stopped && wire.State == TransportConnectionState.Connected; } }

    public string? GetInvitationPresentation() { lock (_gate) return IsActive ? invitationPresentation : null; }
    public ProtocolAuthorizationMode? GetSasAuthorizationMode() { lock (_gate) return IsActive ? sasMode : null; }
    public ProtocolAuthorizationMode? GetPakeAuthorizationMode() { lock (_gate) return IsActive ? pakeMode : null; }
    public ReadOnlyMemory<byte> GetPakeParameters()
    {
        lock (_gate) return IsActive && _pakeParameters is not null ? _pakeParameters.ToArray() : ReadOnlyMemory<byte>.Empty;
    }

    public bool UsePakeSecret(Func<ReadOnlySpan<byte>, bool> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            if (!IsActive || _pakeSecret is not { } secret) return false;
            return operation(secret);
        }
    }

    private void Enter()
    {
        lock (_gate)
        {
            if (!IsActive) throw new InvalidOperationException("Provisional protocol I/O has ended");
            if (_inflight++ == 0) _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void Exit() { lock (_gate) if (--_inflight == 0) _drained!.TrySetResult(); }

    public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        Enter();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            await _writer.WaitAsync(linked.Token).ConfigureAwait(false);
            try { linked.Token.ThrowIfCancellationRequested(); return await wire.SendAsync(bytes, linked.Token).ConfigureAwait(false); }
            finally { _writer.Release(); }
        }
        finally { Exit(); }
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
    {
        Enter();
        var ownsReader = false;
        try
        {
            if (Interlocked.CompareExchange(ref _reader, 1, 0) != 0) throw new InvalidOperationException("Provisional reader already owned");
            ownsReader = true;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            await foreach (var item in wire.ReceiveAsync(linked.Token).WithCancellation(linked.Token).ConfigureAwait(false))
            {
                linked.Token.ThrowIfCancellationRequested();
                yield return item;
            }
        }
        finally { if (ownsReader) Volatile.Write(ref _reader, 0); Exit(); }
    }

    internal async Task QuiesceAsync()
    {
        Task drain;
        lock (_gate)
        {
            _stopped = true;
            invitationPresentation = null;
            sasMode = null;
            pakeMode = null;
            _pakeParameters = null;
            if (_pakeSecret is { } secret)
            {
                CryptographicOperations.ZeroMemory(secret);
                _pakeSecret = null;
            }
            drain = _drained?.Task ?? Task.CompletedTask;
        }
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        finally { await drain.ConfigureAwait(false); }
    }
}
