using System.Text.Json;
using System.Text.Json.Serialization;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.State;

public enum RememberedPeerPolicy { Remembered, Revoked }
public enum RecoveryPhase { Allowed, Attempting, Exhausted, Stopped, Revoked, Succeeded, CleanupBlocked }
public sealed record StoredPeer([property: JsonRequired] string Id, [property: JsonRequired] string? Alias, [property: JsonRequired] RememberedPeerPolicy Policy);
public sealed record StoredRecovery([property: JsonRequired] string Scope, [property: JsonRequired] string Peer, [property: JsonRequired] string Provider,
    [property: JsonRequired] Guid Cycle, [property: JsonRequired] int Attempts, [property: JsonRequired] RecoveryPhase Phase, [property: JsonRequired] bool NotificationClaimed);
public sealed record NextCoreStateSnapshot([property: JsonRequired] int SchemaVersion, [property: JsonRequired] long Revision,
    [property: JsonRequired] string LocalPeer, [property: JsonRequired] IReadOnlyList<StoredPeer> Peers, [property: JsonRequired] IReadOnlyList<StoredRecovery> Recoveries);
public sealed class RecoveryAttempt
{
    internal RecoveryAttempt(NextCoreStateStore owner, StoredRecovery record) { Owner = owner; Record = record; }
    internal NextCoreStateStore Owner { get; }
    internal StoredRecovery Record { get; }
}

/// <summary>Host-only metadata. No credentials, endpoints, live sessions or automatic connection authority.
/// Single owner and single document, not a malicious-code sandbox or a power-loss durability guarantee.</summary>
public sealed class NextCoreStateStore : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly FileStream _writer;
    private NextCoreStateSnapshot _state;
    private bool _closed, _poisoned;
    private const int MaximumBytes = 262144;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };
    public static NextCoreStateStore Open(string profileRoot) => new(profileRoot);
    private NextCoreStateStore(string profileRoot)
    {
        if (!Path.IsPathFullyQualified(profileRoot)) throw new ArgumentException("An absolute owned profile root is required");
        var root = Path.Combine(Path.GetFullPath(profileRoot), "nextcore2"); CheckNoLinks(root);
        var existed = Directory.Exists(root); Directory.CreateDirectory(root); CheckNoLinks(root);
        _path = Path.Combine(root, "state.json"); CheckNoLinks(_path + ".lock");
        _writer = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            CheckNoLinks(_path); CheckNoLinks(_path + ".new");
            if (File.Exists(_path))
            {
                _state = ReadDocument(_path);
                // Only an uncommitted, exact owned staging file is discarded. Never restore older trust/retry data.
                if (File.Exists(_path + ".new")) File.Delete(_path + ".new");
            }
            else if (File.Exists(_path + ".new"))
            {
                _state = ReadDocument(_path + ".new"); File.Move(_path + ".new", _path);
            }
            else if (!existed)
            {
                _state = new(1, 1, Guid.NewGuid().ToString("D"), [], []); WriteDocument(_state);
            }
            else throw new InvalidDataException("Existing NextCore identity is missing; explicit recovery is required");
            if (_state.Recoveries.Any(item => item.Phase == RecoveryPhase.Attempting))
                Commit(_state with { Recoveries = _state.Recoveries.Select(item => item.Phase == RecoveryPhase.Attempting
                    ? item with { Phase = item.Attempts >= 5 ? RecoveryPhase.Exhausted : RecoveryPhase.Allowed } : item).ToArray() });
        }
        catch { _writer.Dispose(); throw; }
    }
    public NextCoreStateSnapshot GetSnapshot()
    {
        lock (_gate) { EnsureActive(); return _state with { Peers = Array.AsReadOnly(_state.Peers.ToArray()), Recoveries = Array.AsReadOnly(_state.Recoveries.ToArray()) }; }
    }
    public void Remember(PeerId peer, string? alias)
    {
        lock (_gate)
        {
            EnsureActive(); ValidatePeer(peer.Value); if (peer.Value == _state.LocalPeer) throw new ArgumentException("Local peer is not a remote");
            // Updating the directory must not undo a prior authorization withdrawal.
            if (_state.Peers.Any(item => item.Id == peer.Value && item.Policy == RememberedPeerPolicy.Revoked)) return;
            var peers = _state.Peers.Where(item => item.Id != peer.Value).Append(new(peer.Value, alias, RememberedPeerPolicy.Remembered)).ToArray();
            Commit(_state with { Peers = peers });
        }
    }
    public void Revoke(PeerId peer)
    {
        lock (_gate)
        {
            EnsureActive(); ValidatePeer(peer.Value); if (peer.Value == _state.LocalPeer) throw new ArgumentException("Local peer is not a remote");
            Commit(_state with {
                Peers = _state.Peers.Where(item => item.Id != peer.Value).Append(new(peer.Value,
                    _state.Peers.SingleOrDefault(item => item.Id == peer.Value)?.Alias, RememberedPeerPolicy.Revoked)).ToArray(),
                Recoveries = _state.Recoveries.Select(item => item.Peer == peer.Value && item.Phase != RecoveryPhase.CleanupBlocked ? item with { Phase = RecoveryPhase.Revoked } : item).ToArray() });
        }
    }
    /// <summary>Only an independently authorized manual connection command may create/reset a cycle. Discovery must not call this.</summary>
    public Guid BeginManualRecovery(string scope, PeerId peer, TransportProviderId provider)
    {
        lock (_gate)
        {
            EnsureActive(); if (!_state.Peers.Any(item => item.Id == peer.Value && item.Policy == RememberedPeerPolicy.Remembered))
                throw new InvalidOperationException("No remembered peer policy for this recovery");
            if (_state.Recoveries.Any(item => item.Scope == scope && item.Phase == RecoveryPhase.CleanupBlocked))
                throw new InvalidOperationException("Manual retry cannot bypass incomplete cleanup");
            var record = new StoredRecovery(scope, peer.Value, provider.Value, Guid.NewGuid(), 0, RecoveryPhase.Allowed, false);
            Commit(_state with { Recoveries = _state.Recoveries.Where(item => item.Scope != scope).Append(record).ToArray() }); return record.Cycle;
        }
    }
    public RecoveryAttempt? TryReserveAttempt(string scope, Guid? expectedCycle = null)
    {
        lock (_gate)
        {
            EnsureActive(); var current = Find(scope);
            if (expectedCycle.HasValue && current.Cycle != expectedCycle.Value || current.Phase != RecoveryPhase.Allowed || current.Attempts >= 5) return null;
            if (!_state.Peers.Any(item => item.Id == current.Peer && item.Policy == RememberedPeerPolicy.Remembered)) return null;
            var next = current with { Attempts = current.Attempts + 1, Phase = RecoveryPhase.Attempting };
            Replace(next); return new(this, next);
        }
    }
    public void CompleteAttempt(RecoveryAttempt attempt, bool succeeded)
    {
        lock (_gate)
        {
            EnsureActive(); var current = Find(attempt.Record.Scope);
            if (attempt.Owner != this || current.Cycle != attempt.Record.Cycle || current.Attempts != attempt.Record.Attempts || current.Phase != RecoveryPhase.Attempting)
                throw new InvalidOperationException("Late or foreign recovery result");
            Replace(current with { Phase = succeeded ? RecoveryPhase.Succeeded : current.Attempts >= 5 ? RecoveryPhase.Exhausted : RecoveryPhase.Allowed });
        }
    }
    /// <summary>Only the live owner of the just-completed authenticated result may open the next outage cycle.
    /// A restarted process, observer or old result cannot refresh the budget.</summary>
    public void RenewAuthenticatedCycle(RecoveryAttempt proof)
    {
        lock (_gate) {
            EnsureActive(); var current = Find(proof.Record.Scope);
            if (proof.Owner != this || current.Cycle != proof.Record.Cycle || current.Attempts != proof.Record.Attempts || current.Phase != RecoveryPhase.Succeeded ||
                !_state.Peers.Any(item => item.Id == current.Peer && item.Policy == RememberedPeerPolicy.Remembered)) throw new InvalidOperationException("Current authenticated recovery proof required");
            Replace(current with { Cycle = Guid.NewGuid(), Attempts = 0, Phase = RecoveryPhase.Allowed, NotificationClaimed = false });
        }
    }
    public bool StopRecovery(string scope, Guid expectedCycle)
    { lock (_gate) { EnsureActive(); var current = Find(scope); if (current.Cycle != expectedCycle) return false; Replace(current with { Phase = current.Phase == RecoveryPhase.CleanupBlocked ? RecoveryPhase.CleanupBlocked : RecoveryPhase.Stopped }); return true; } }
    public bool BlockRecoveryForCleanup(string scope, Guid expectedCycle)
    { lock (_gate) { EnsureActive(); var current = Find(scope); if (current.Cycle != expectedCycle) return false; Replace(current with { Phase = RecoveryPhase.CleanupBlocked }); return true; } }
    public void StopRecovery(string scope)
    {
        lock (_gate) { EnsureActive(); var current = Find(scope); Replace(current with { Phase = current.Phase == RecoveryPhase.CleanupBlocked ? RecoveryPhase.CleanupBlocked : RecoveryPhase.Stopped }); }
    }
    public void BlockRecoveryForCleanup(string scope) { lock (_gate) { EnsureActive(); Replace(Find(scope) with { Phase = RecoveryPhase.CleanupBlocked }); } }
    public bool TryClaimExhaustedNotification(string scope, Guid? expectedCycle = null)
    {
        lock (_gate)
        {
            EnsureActive(); var current = Find(scope);
            if (expectedCycle.HasValue && current.Cycle != expectedCycle.Value || current.Phase != RecoveryPhase.Exhausted || current.NotificationClaimed) return false;
            Replace(current with { NotificationClaimed = true }); return true;
        }
    }
    private StoredRecovery Find(string scope) => _state.Recoveries.SingleOrDefault(item => item.Scope == scope) ?? throw new InvalidOperationException("Unknown recovery scope");
    private void Replace(StoredRecovery record) => Commit(_state with { Recoveries = _state.Recoveries.Select(item => item.Scope == record.Scope ? record : item).ToArray() });
    private void Commit(NextCoreStateSnapshot state)
    {
        var next = state with { Revision = checked(_state.Revision + 1) }; Validate(next);
        try { WriteDocument(next); _state = next; } catch { _poisoned = true; throw; }
    }
    private void WriteDocument(NextCoreStateSnapshot state)
    {
        Validate(state); var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json); if (bytes.Length > MaximumBytes) throw new InvalidDataException("State budget exceeded");
        CheckNoLinks(_path); CheckNoLinks(_path + ".new");
        using (var output = new FileStream(_path + ".new", FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { output.Write(bytes); output.Flush(flushToDisk: true); }
        File.Move(_path + ".new", _path, overwrite: true);
    }
    private static NextCoreStateSnapshot ReadDocument(string path)
    {
        CheckNoLinks(path);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaximumBytes) throw new InvalidDataException("State budget exceeded");
            using var document = JsonDocument.Parse(input, new() { MaxDepth = 8 }); RejectDuplicateProperties(document.RootElement);
            var state = document.RootElement.Deserialize<NextCoreStateSnapshot>(Json) ?? throw new InvalidDataException("Missing state"); Validate(state); return state;
        }
        catch (JsonException error) { throw new InvalidDataException("NextCore state is corrupt; data retained", error); }
    }
    private static void RejectDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject()) { if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate state property"); RejectDuplicateProperties(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) RejectDuplicateProperties(item);
    }
    private static void Validate(NextCoreStateSnapshot state)
    {
        if (state.SchemaVersion != 1 || state.Revision <= 0 || state.Peers == null || state.Recoveries == null || state.Peers.Count > 256 || state.Recoveries.Count > 256 ||
            state.Peers.Any(item => item == null) || state.Recoveries.Any(item => item == null))
            throw new InvalidDataException("Unknown schema or invalid state budget");
        ValidatePeer(state.LocalPeer);
        if (state.Peers.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != state.Peers.Count || state.Recoveries.Select(item => item.Scope).Distinct(StringComparer.Ordinal).Count() != state.Recoveries.Count)
            throw new InvalidDataException("Duplicate peer or recovery identity");
        foreach (var peer in state.Peers)
        {
            ValidatePeer(peer.Id);
            if (peer.Id == state.LocalPeer || !Enum.IsDefined(peer.Policy) || peer.Alias is { } alias && (alias.Length > 128 || alias.Any(char.IsControl))) throw new InvalidDataException("Invalid peer policy");
        }
        foreach (var record in state.Recoveries)
        {
            if (!CapabilityId.TryParse(record.Scope, out _) || !TransportProviderId.TryParse(record.Provider, out _) || record.Cycle == Guid.Empty || record.Attempts is < 0 or > 5 ||
                !Enum.IsDefined(record.Phase) || !state.Peers.Any(peer => peer.Id == record.Peer) || record.Phase == RecoveryPhase.Exhausted && record.Attempts != 5 ||
                record.Phase == RecoveryPhase.Attempting && record.Attempts == 0 || record.Phase is RecoveryPhase.Allowed or RecoveryPhase.Attempting && state.Peers.Single(peer => peer.Id == record.Peer).Policy != RememberedPeerPolicy.Remembered)
                throw new InvalidDataException("Invalid recovery policy");
        }
    }
    private static void ValidatePeer(string value)
    { if (!PeerId.TryParse(value, out _) || value.Any(char.IsControl)) throw new InvalidDataException("Invalid peer identity"); }
    private static void CheckNoLinks(string path)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked state paths are not admitted");
    }
    private void EnsureActive() { ObjectDisposedException.ThrowIf(_closed, this); if (_poisoned) throw new InvalidOperationException("State write outcome requires reopening and validation"); }
    public void Dispose() { lock (_gate) { if (_closed) return; _closed = true; _writer.Dispose(); } }
}
