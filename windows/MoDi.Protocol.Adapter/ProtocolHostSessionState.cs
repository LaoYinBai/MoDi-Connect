using System.Buffers.Binary;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Projects current native state under the exact local grant and a schedulable Path.</summary>
internal sealed class ProtocolHostSessionState(ReadOnlySpan<byte> instance)
{
    private readonly byte[] _instance = instance.Length == 16 ? instance.ToArray() :
        throw new ArgumentException("Invalid native owner", nameof(instance));
    private readonly object _gate = new();
    private readonly Dictionary<uint, byte[]> _paths = [];
    private byte[]? _authorization;
    private PeerId? _peer;
    private ProtocolAuthorizationMode _mode;
    private ulong _revision;
    private ulong _lastEvent;
    private int _nativePhase;
    private bool _recovering;
    private bool _withdrawn;
    private ProtocolHostReceipt? _withdrawal;
    private Action? _confirmAdmission;
    private bool _confirmationFailed;

    internal ProtocolSessionPhase Phase
    {
        get
        {
            lock (_gate)
            {
                if (_nativePhase == 10) return ProtocolSessionPhase.Closed;
                if (_withdrawn) return ProtocolSessionPhase.Revoked;
                if (_nativePhase == 8) return ProtocolSessionPhase.Closing;
                if (_confirmationFailed || _nativePhase is 9 or 11) return ProtocolSessionPhase.Failed;
                if (_recovering && _authorization is not null) return ProtocolSessionPhase.Recovering;
                return _nativePhase == 6 && _authorization is not null && _paths.Count > 0 && _confirmAdmission is null
                    ? ProtocolSessionPhase.Authenticated : ProtocolSessionPhase.Authenticating;
            }
        }
    }

    internal void AcceptHostCommit(ProtocolHostAdmission.Request request, Action? confirm = null)
    {
        lock (_gate)
        {
            if (_withdrawn || _nativePhase is < 3 or > 5 || _authorization is not null)
                throw new InvalidOperationException("Session cannot accept a host commit");
            var grant = request.Prepared;
            if (!request.Owner.Owns(_instance) || grant is null)
                throw new ArgumentException("Commit belongs to another native instance or was never prepared");
            _peer = PeerId.Parse(Convert.ToHexStringLower(request.RemotePeer.Span));
            _mode = request.Mode == 1 ? ProtocolAuthorizationMode.LongTerm : ProtocolAuthorizationMode.Temporary;
            _authorization = grant.Authorization;
            _revision = grant.Revision;
            _confirmAdmission = confirm;
        }
    }

    internal PeerId? VerifiedPeer
    {
        get { lock (_gate) return Phase == ProtocolSessionPhase.Authenticated ? _peer : null; }
    }

    internal ProtocolAuthorizationMode? AuthorizationMode
    {
        get { lock (_gate) return Phase == ProtocolSessionPhase.Authenticated ? _mode : null; }
    }

    // Local authority is revoked before native cleanup; keep the exact command for backpressure.
    internal ProtocolHostReceipt? PrepareWithdrawal(ProtocolHostIo io)
    {
        if (!io.Owns(_instance)) throw new ArgumentException("Foreign native I/O owner", nameof(io));
        lock (_gate)
        {
            if (_withdrawal is not null) return _withdrawal;
            if (_authorization is not { } id || _withdrawn || _nativePhase >= 8) return null;
            Span<byte> body = stackalloc byte[26];
            body.Clear();
            id.CopyTo(body);
            BinaryPrimitives.WriteUInt64LittleEndian(body[16..], _revision);
            var pending = new ProtocolHostReceipt(io.Command(21, body), () =>
            {
                lock (_gate) _withdrawal = null;
            });
            _withdrawal = pending;
            Withdraw(id, _revision);
            return pending;
        }
    }

    internal bool Withdraw(ReadOnlySpan<byte> id, ulong revision)
    {
        lock (_gate)
        {
            if (_withdrawn || _authorization is null || !_authorization.AsSpan().SequenceEqual(id) || _revision != revision)
                return false;
            _withdrawn = true;
            _paths.Clear();
            _confirmAdmission = null;
            return true;
        }
    }

    internal void Observe(ReadOnlySpan<byte> output)
    {
        lock (_gate)
        {
            if (output.Length < 35 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
                !output.Slice(12, 16).SequenceEqual(_instance) ||
                BinaryPrimitives.ReadUInt32LittleEndian(output[28..]) != output.Length - 32)
                throw new InvalidDataException("Invalid native state output");
            ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(output[4..]);
            if (sequence <= _lastEvent) throw new InvalidDataException("Stale native state output");
            switch (BinaryPrimitives.ReadUInt16LittleEndian(output[2..]))
            {
                case 7 when output.Length == 35:
                    int value = output[32];
                    if (value > 11 || _nativePhase == 10 || (_nativePhase is 8 or 9 or 11 && value < 8))
                        throw new InvalidDataException("Invalid native Session phase");
                    if (value == 7 && _nativePhase != 7)
                    {
                        _paths.Clear();
                        _recovering = true;
                    }
                    _nativePhase = value;
                    if (value >= 8) _paths.Clear();
                    break;
                case 10 when output.Length == 44:
                    if (output[32] == 0 && BinaryPrimitives.ReadUInt64LittleEndian(output[33..]) == 0 &&
                        BinaryPrimitives.ReadUInt16LittleEndian(output[41..]) is 9 or 13 or 16 &&
                        _nativePhase != 10)
                    {
                        _nativePhase = 11;
                        _paths.Clear();
                    }
                    break;
                case 16 when output.Length == 77:
                    uint alias = BinaryPrimitives.ReadUInt32LittleEndian(output[32..]);
                    ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(output[68..]);
                    byte state = output[76];
                    ReadOnlySpan<byte> scope = output.Slice(36, 40); // Binding nonce, usage ID, generation.
                    if (alias == 0 || generation == 0 || state is < 1 or > 5 ||
                        scope[..16].IndexOfAnyExcept((byte)0) < 0 || scope.Slice(16, 16).IndexOfAnyExcept((byte)0) < 0)
                        throw new InvalidDataException("Invalid native Path scope");
                    _paths.TryGetValue(alias, out var current);
                    if (state == 4 && !_withdrawn && _nativePhase < 8)
                    {
                        if (current is null)
                        {
                            if (_paths.Count >= 256) throw new InvalidDataException("Path capacity exceeded");
                            _paths.Add(alias, scope.ToArray());
                        }
                        else if (!scope.SequenceEqual(current))
                            throw new InvalidDataException("Native Path alias is already bound");
                    }
                    else if (state == 5 && current is not null && scope.SequenceEqual(current))
                        _paths.Remove(alias);
                    break;
                default:
                    throw new InvalidDataException("Unexpected native state output");
            }
            _lastEvent = sequence;
            if (_nativePhase >= 8) _confirmAdmission = null;
            if (_nativePhase == 6 && _paths.Count > 0)
            {
                _recovering = false;
                if (_confirmAdmission is not { } confirm) return;
                try { confirm(); }
                catch
                {
                    _confirmationFailed = true;
                    _paths.Clear();
                    throw;
                }
                finally { _confirmAdmission = null; }
            }
        }
    }
}
