using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Projects current native state under the exact local grant and a schedulable Path.</summary>
internal sealed class ProtocolHostSessionState(ReadOnlySpan<byte> instance)
{
    private sealed record Recovery(byte Mode, byte[] Cycle, ulong SubmittedAt, Action<ulong, ulong> Complete);
    private readonly byte[] _instance = instance.Length == 16 ? instance.ToArray() :
        throw new ArgumentException("Invalid native owner", nameof(instance));
    private readonly object _gate = new();
    private readonly Dictionary<uint, byte[]> _paths = [];
    private readonly Dictionary<uint, byte[]> _knownPathNonces = [];
    private byte[]? _authorization;
    private byte[]? _peerKeyPin;
    private ushort _peerKeyAlgorithm;
    private PeerId? _peer;
    private ProtocolAuthorizationMode _mode;
    private ulong _revision;
    private ulong _grantDeadline;
    private ulong _lastEvent;
    private ulong _peerCapabilityRevision;
    private IReadOnlyList<ProvidedService> _peerCapabilities = [];
    private int _nativePhase;
    private bool _recovering;
    private bool _withdrawn;
    private ProtocolHostReceipt? _withdrawal;
    private Action? _confirmAdmission;
    private bool _confirmationFailed;
    private Recovery? _expectedRecovery;
    private ulong _lastRecoveryGeneration;
    private Func<bool>? _temporaryActive;
    private Func<ulong?>? _temporaryDeadline;
    private ulong? _nativeTemporaryDeadline;
    private Func<bool>? _longTermActive;

    internal ProtocolSessionPhase Phase
    {
        get
        {
            lock (_gate)
            {
                if (_nativePhase == 10) return ProtocolSessionPhase.Closed;
                if (_nativePhase is 9 or 11) return ProtocolSessionPhase.Failed;
                if (!PolicyAllowsUse()) return ProtocolSessionPhase.Revoked;
                if (_nativePhase == 8) return ProtocolSessionPhase.Closing;
                if (_confirmationFailed) return ProtocolSessionPhase.Failed;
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
            _peerKeyPin = request.PublicKey.ToArray();
            _peerKeyAlgorithm = request.Algorithm;
            _mode = request.Mode == 1 ? ProtocolAuthorizationMode.LongTerm : ProtocolAuthorizationMode.Temporary;
            _authorization = grant.Authorization;
            _revision = grant.Revision;
            _grantDeadline = grant.DeadlineUs;
            _confirmAdmission = confirm;
        }
    }

    internal PeerId? VerifiedPeer
    {
        get { lock (_gate) return Phase == ProtocolSessionPhase.Authenticated ? _peer : null; }
    }

    internal IReadOnlyList<ProvidedService> PeerCapabilities
    {
        get { lock (_gate) return Phase == ProtocolSessionPhase.Authenticated ? _peerCapabilities : []; }
    }

    internal ProtocolAuthorizationMode? AuthorizationMode
    {
        get { lock (_gate) return Phase == ProtocolSessionPhase.Authenticated ? _mode : null; }
    }

    internal long? TemporaryDeadlineMonotonicUs
    {
        get
        {
            lock (_gate)
            {
                return Phase == ProtocolSessionPhase.Authenticated &&
                    _mode == ProtocolAuthorizationMode.Temporary &&
                    _temporaryDeadline?.Invoke() is ulong deadline
                        ? checked((long)deadline)
                        : null;
            }
        }
    }

    internal int ActivePathCount
    {
        get { lock (_gate) return _paths.Count; }
    }

    internal byte[]? TryGetPathBindingNonce(uint alias)
    {
        lock (_gate)
        {
            if (_paths.TryGetValue(alias, out var scope)) return scope[..16].ToArray();
            return _knownPathNonces.TryGetValue(alias, out var candidateNonce) ? candidateNonce.ToArray() : null;
        }
    }

    internal IReadOnlyList<(uint Alias, byte[] UsageId, ulong Generation)> GetActivePathScopes()
    {
        lock (_gate)
        {
            if (Phase != ProtocolSessionPhase.Authenticated || _paths.Count == 0) return [];
            return _paths.OrderBy(item => item.Key)
                .Select(item => (
                    Alias: item.Key,
                    UsageId: item.Value[16..32].ToArray(),
                    Generation: BinaryPrimitives.ReadUInt64LittleEndian(item.Value.AsSpan(32, 8))))
                .ToArray();
        }
    }

    internal void TrackAcceptedRecovery(byte mode, ReadOnlySpan<byte> cycle, ulong submittedAt,
        Action<ulong, ulong> complete)
    {
        if (mode is not (1 or 2) || cycle.Length != 16 || cycle.IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("Invalid recovery operation");
        ArgumentNullException.ThrowIfNull(complete);
        lock (_gate)
        {
            if (_nativePhase != 7 || Phase != ProtocolSessionPhase.Recovering || _expectedRecovery is not null)
                throw new InvalidOperationException("Session cannot track this recovery operation");
            _expectedRecovery = new(mode, cycle.ToArray(), submittedAt, complete);
        }
    }

    // Only the identity already verified by this Session can authenticate retained recovery.
    internal ProtocolHostReceipt PrepareFreshRecovery(ProtocolHostIo io, ReadOnlySpan<byte> cycle, ulong submittedAt,
        IReadOnlyList<(Guid Id, ulong Generation)> budgets, Action<ulong, ulong> complete)
    {
        if (!io.Owns(_instance) || cycle.Length != 16 || cycle.IndexOfAnyExcept((byte)0) < 0 || budgets.Count > 256)
            throw new ArgumentException("Invalid retained Session recovery association");
        ArgumentNullException.ThrowIfNull(complete);
        lock (_gate)
        {
            if (_nativePhase != 7 || Phase != ProtocolSessionPhase.Recovering || _expectedRecovery is not null ||
                _authorization is not { } id)
                throw new InvalidOperationException("Session cannot start retained recovery");
            if (_peerKeyAlgorithm != 1 || _peerKeyPin is not { Length: 32 } peerKey ||
                peerKey.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                throw new InvalidOperationException("No admitted initial identity pin for retained recovery");
            byte[] operation = cycle.ToArray();
            using var body = new MemoryStream(123 + 24 * budgets.Count);
            using var writer = new BinaryWriter(body);
            writer.Write((byte)2);
            writer.Write(operation);
            writer.Write(id);
            writer.Write(_revision);
            writer.Write(RandomNumberGenerator.GetBytes(16));
            writer.Write(RandomNumberGenerator.GetBytes(16));
            writer.Write(1UL); // The admitted initial identity has no verified rotation history.
            writer.Write(peerKey);
            ulong deadline = _nativeTemporaryDeadline ?? _grantDeadline;
            writer.Write(deadline == ulong.MaxValue ? 0 : deadline);
            writer.Write(checked((ushort)budgets.Count));
            var seen = new HashSet<(Guid, ulong)>();
            foreach (var budget in budgets)
            {
                if (budget.Id == Guid.Empty || budget.Generation == 0 || !seen.Add(budget))
                    throw new ArgumentException("Invalid retained Channel budget", nameof(budgets));
                writer.Write(budget.Id.ToByteArray(bigEndian: true));
                writer.Write(budget.Generation);
            }
            return new(io.Command(14, body.ToArray()), () => TrackAcceptedRecovery(2, operation, submittedAt, complete));
        }
    }

    internal void BindTemporaryLifetime(Func<bool> isActive, Func<ulong?> deadline)
    {
        ArgumentNullException.ThrowIfNull(isActive);
        ArgumentNullException.ThrowIfNull(deadline);
        lock (_gate)
        {
            if (_authorization is null || _mode != ProtocolAuthorizationMode.Temporary || _withdrawn ||
                _nativePhase >= 8 || _temporaryActive is not null)
                throw new InvalidOperationException("Session cannot replace its temporary authority");
            _temporaryActive = isActive;
            _temporaryDeadline = deadline;
        }
    }

    internal void BindLongTermAuthority(Func<bool> isActive)
    {
        ArgumentNullException.ThrowIfNull(isActive);
        lock (_gate)
        {
            if (_authorization is null || _mode != ProtocolAuthorizationMode.LongTerm || _withdrawn ||
                _nativePhase != 6 || _longTermActive is not null)
                throw new InvalidOperationException("Session cannot replace its long-term authority");
            _longTermActive = isActive;
        }
    }

    private bool PolicyAllowsUse() => !_withdrawn && _temporaryActive?.Invoke() != false && _longTermActive?.Invoke() != false;

    internal ProtocolHostReceipt? MaintainAuthority(ProtocolHostIo io, ulong now)
    {
        if (!io.Owns(_instance)) throw new ArgumentException("Foreign native I/O owner", nameof(io));
        lock (_gate)
        {
            if (_longTermActive?.Invoke() == false) return PrepareWithdrawal(io);
            if (_temporaryActive is null || _authorization is not { } id || _nativePhase >= 8) return null;
            if (!_temporaryActive())
                return _nativeTemporaryDeadline is ulong applied && now >= applied ? null : PrepareWithdrawal(io);
            if (_withdrawn || _temporaryDeadline?.Invoke() is not ulong deadline || _nativeTemporaryDeadline == deadline)
                return null;
            if (_nativeTemporaryDeadline is ulong previous && deadline > previous)
                throw new InvalidOperationException("Temporary authority deadline cannot move later");
            Span<byte> body = stackalloc byte[32];
            id.CopyTo(body);
            BinaryPrimitives.WriteUInt64LittleEndian(body[16..], _revision);
            BinaryPrimitives.WriteUInt64LittleEndian(body[24..], deadline);
            return new(io.Command(22, body), () =>
            {
                lock (_gate) _nativeTemporaryDeadline = deadline;
            });
        }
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
            _expectedRecovery = null;
            return true;
        }
    }

    internal void Observe(ReadOnlySpan<byte> output, ulong? now = null)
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
                        _knownPathNonces.Clear();
                        _recovering = true;
                    }
                    _nativePhase = value;
                    if (value >= 8)
                    {
                        _paths.Clear();
                        _knownPathNonces.Clear();
                    }
                    break;
                case 10 when output.Length == 44:
                    if (output[32] == 0 && BinaryPrimitives.ReadUInt64LittleEndian(output[33..]) == 0 &&
                        BinaryPrimitives.ReadUInt16LittleEndian(output[41..]) is 9 or 13 or 16 &&
                        _nativePhase != 10)
                    {
                        _nativePhase = 11;
                        _paths.Clear();
                        _knownPathNonces.Clear();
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
                    if (state is >= 1 and <= 4 && !_withdrawn && _nativePhase < 8 && _knownPathNonces.Count < 256)
                        _knownPathNonces[alias] = scope[..16].ToArray();
                    else if (state == 5)
                        _knownPathNonces.Remove(alias);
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
                case 17 when output.Length == 65 && now is ulong observedAt:
                    if (_nativePhase < 8 && PolicyAllowsUse())
                        CompleteRecovery(output[32..], observedAt);
                    break;
                case 18 when output.Length >= 44:
                    ObservePeerCapabilities(output[32..]);
                    break;
                default:
                    throw new InvalidDataException("Unexpected native state output");
            }
            _lastEvent = sequence;
            if (_nativePhase >= 8)
            {
                _confirmAdmission = null;
                _expectedRecovery = null;
            }
            if (_nativePhase == 6 && _paths.Count > 0 && _expectedRecovery is null)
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

    private void ObservePeerCapabilities(ReadOnlySpan<byte> body)
    {
        ulong revision = BinaryPrimitives.ReadUInt64LittleEndian(body);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body[10..]);
        if (revision <= _peerCapabilityRevision || length != body.Length - 10 || count > 64 ||
            _authorization is null || _nativePhase is not (6 or 7))
            throw new InvalidDataException("Invalid native peer capability snapshot");

        var capabilities = new List<ProvidedService>(count);
        var remaining = body[12..];
        for (int i = 0; i < count; i++)
        {
            string service = ReadCapabilityField(ref remaining);
            string version = ReadCapabilityField(ref remaining);
            if (remaining.Length < 6 || remaining[0] is < 1 or > 3 || remaining[1] is < 1 or > 7 ||
                BinaryPrimitives.ReadUInt32LittleEndian(remaining[2..]) == 0)
                throw new InvalidDataException("Invalid native peer capability flags");
            remaining = remaining[6..];
            if (service != ProtocolHostCapabilities.AudioService && CapabilityId.TryParse(service, out var id))
                capabilities.Add(new(id, version));
        }
        if (!remaining.IsEmpty) throw new InvalidDataException("Trailing native peer capability data");
        _peerCapabilityRevision = revision;
        _peerCapabilities = capabilities.AsReadOnly();
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static string ReadCapabilityField(ref ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) throw new InvalidDataException("Truncated native peer capability field");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        if (length is < 1 or > 128 || bytes.Length - 2 < length)
            throw new InvalidDataException("Invalid native peer capability field length");
        try
        {
            string value = StrictUtf8.GetString(bytes.Slice(2, length));
            if (value.Any(char.IsControl)) throw new InvalidDataException("Invalid native peer capability text");
            bytes = bytes[(2 + length)..];
            return value;
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid native peer capability text", error); }
    }

    private void CompleteRecovery(ReadOnlySpan<byte> body, ulong now)
    {
        ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(body[17..]);
        ulong completedAt = BinaryPrimitives.ReadUInt64LittleEndian(body[25..]);
        if (!_recovering || _expectedRecovery is not { } expected || body[0] != expected.Mode ||
            !body.Slice(1, 16).SequenceEqual(expected.Cycle) || generation <= _lastRecoveryGeneration ||
            completedAt < expected.SubmittedAt || completedAt > now)
            throw new InvalidDataException("Native recovery does not match the current operation");
        _lastRecoveryGeneration = generation;
        _expectedRecovery = null;
        try { expected.Complete(generation, completedAt); }
        catch
        {
            _confirmationFailed = true;
            _paths.Clear();
            throw;
        }
    }
}
