using System.Security.Cryptography;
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
    [property: JsonRequired] string LocalPeer, [property: JsonRequired] IReadOnlyList<StoredPeer> Peers, [property: JsonRequired] IReadOnlyList<StoredRecovery> Recoveries,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StoredAdmission>? Admissions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StoredTrustDomain? TrustDomain = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PendingTrustConfigurationImport? PendingTrustImport = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StoredRecoveryAuthority? RecoveryAuthority = null);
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
    private readonly Dictionary<string, AdmissionJournalEntry> _liveAdmissions = new(StringComparer.Ordinal);
    private readonly BoundIdentity? _identity;
    private NextCoreStateSnapshot _state;
    private bool _closed, _poisoned;
    internal event Action? Changed;
    private const int MaximumBytes = 262144;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };
    public static NextCoreStateStore Open(string profileRoot) => new(profileRoot);

    public static NextCoreStateStore OpenBound(string profileRoot, ProtectedLocalIdentity identity, Func<byte[], byte[]> initialPeerId,
        ProtectedLocalIdentity? trustRoot = null, Func<byte[], byte[], byte[], bool>? verifyTrustSignature = null)
    {
        if (!identity.OwnsProfile(profileRoot)) throw new ArgumentException("Identity belongs to another profile", nameof(identity));
        if (trustRoot is not null && !trustRoot.OwnsProfile(profileRoot, trustDomainRoot: true))
            throw new ArgumentException("Trust authority requires a separate key in the same profile", nameof(trustRoot));
        ArgumentNullException.ThrowIfNull(initialPeerId);
        return new(profileRoot, new(identity, initialPeerId, trustRoot, verifyTrustSignature));
    }

    private NextCoreStateStore(string profileRoot, BoundIdentity? identity = null)
    {
        if (!Path.IsPathFullyQualified(profileRoot)) throw new ArgumentException("An absolute owned profile root is required");
        var fullProfile = Path.GetFullPath(profileRoot);
        var root = Path.Combine(fullProfile, "nextcore2"); CheckNoLinks(root);
        if (TryShouldQuarantineAbandonedRoot(root, identity is not null))
            QuarantineAbandonedRoot(fullProfile, root);
        var existed = Directory.Exists(root); Directory.CreateDirectory(root); CheckNoLinks(root);
        _path = Path.Combine(root, "state.json"); CheckNoLinks(_path + ".lock");
        _identity = identity;
        _writer = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            CheckNoLinks(_path); CheckNoLinks(_path + ".new");
            if (File.Exists(_path))
            {
                _state = ReadOwnedDocument(_path, identity);
                // Only an uncommitted, exact owned staging file is discarded. Never restore older trust/retry data.
                if (File.Exists(_path + ".new")) File.Delete(_path + ".new");
            }
            else if (File.Exists(_path + ".new"))
            {
                _state = ReadOwnedDocument(_path + ".new", identity); File.Move(_path + ".new", _path);
            }
            else if (!existed)
            {
                _state = new(1, 1, identity?.ReadLocal(initialize: true) ?? Guid.NewGuid().ToString("D"), [], []); WriteDocument(_state);
            }
            else throw new InvalidDataException("Existing NextCore identity is missing; explicit recovery is required");
            if (_state.Recoveries.Any(item => item.Phase == RecoveryPhase.Attempting))
                Commit(_state with { Recoveries = _state.Recoveries.Select(item => item.Phase == RecoveryPhase.Attempting
                    ? item with { Phase = item.Attempts >= 5 ? RecoveryPhase.Exhausted : RecoveryPhase.Allowed } : item).ToArray() });
        }
        catch { _writer.Dispose(); throw; }
    }

    private static bool TryShouldQuarantineAbandonedRoot(string root, bool openingBoundIdentity)
    {
        if (!Directory.Exists(root)) return false;
        string statePath = Path.Combine(root, "state.json");
        string stagingPath = statePath + ".new";
        string lockPath = statePath + ".lock";
        string identityPath = Path.Combine(root, "identity.bin");
        string identityStaging = identityPath + ".new";
        string identityMarker = identityPath + ".created";
        if (!File.Exists(statePath) && !File.Exists(stagingPath) && !File.Exists(identityPath) &&
            (File.Exists(identityMarker) || File.Exists(identityStaging) || !File.Exists(lockPath)))
            return true;
        if (openingBoundIdentity && !File.Exists(identityPath) && !File.Exists(identityStaging) && File.Exists(statePath))
        {
            try
            {
                var snapshot = ReadDocument(statePath);
                return snapshot.Admissions is null && snapshot.TrustDomain is null &&
                    Guid.TryParseExact(snapshot.LocalPeer, "D", out _);
            }
            catch (Exception) { return false; }
        }
        return false;
    }

    private static void QuarantineAbandonedRoot(string fullProfile, string root)
    {
        string lockPath = Path.Combine(root, "state.json.lock");
        CheckNoLinks(lockPath);
        if (File.Exists(lockPath))
            using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        string suffix = $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid().ToString("N")[..8]}";
        string abandoned = Path.Combine(fullProfile, $"nextcore2.abandoned-{suffix}");
        CheckNoLinks(abandoned);
        Directory.Move(root, abandoned);
    }

    private static NextCoreStateSnapshot ReadOwnedDocument(string path, BoundIdentity? identity)
    {
        var snapshot = ReadDocument(path);
        if (identity is not null)
        {
            if (snapshot.LocalPeer != identity.ReadLocal(initialize: false) ||
                snapshot.Admissions?.Any(entry => !identity.Matches(entry, snapshot.LocalPeer)) == true ||
                snapshot.TrustDomain is { } domain && (!identity.Matches(domain) ||
                    snapshot.RecoveryAuthority is { } recovery && !identity.VerifySignature(Convert.FromHexString(domain.PublicKey),
                        StoredRecoveryAuthority.Message(domain, snapshot.LocalPeer, recovery.Revision, recovery.PublicKey),
                        Convert.FromHexString(recovery.RootSignature))))
                throw new InvalidDataException("Stored authority belongs to another identity");
        }
        else if (snapshot.LocalPeer.Length == 64 && snapshot.LocalPeer.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidDataException("Protected identity must be opened by its owner");
        return snapshot;
    }

    private sealed class BoundIdentity(ProtectedLocalIdentity store, Func<byte[], byte[]> initialPeerId,
        ProtectedLocalIdentity? trustRoot, Func<byte[], byte[], byte[], bool>? verifyTrustSignature)
    {
        internal string ReadLocal(bool initialize) => DerivePeer(initialize ? store.Initialize() : store.ReadPublicKey());

        internal bool Matches(StoredAdmission admission, string localPeer) =>
            admission.LocalPeer == localPeer && admission.IdentityAlgorithm == 1 && admission.PublicKey.Length == 64 &&
            DerivePeer(Convert.FromHexString(admission.PublicKey)) == admission.RemotePeer;

        internal StoredTrustDomain InitializeTrustDomain()
        {
            var root = trustRoot ?? throw new InvalidOperationException("No protected trust authority for this profile");
            byte[] publicKey = root.Initialize();
            return new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), DerivePeer(publicKey),
                Convert.ToHexStringLower(publicKey), 1);
        }

        internal StoredTrustDomain StageReplacementTrustDomain(string previousDomainId)
        {
            var root = trustRoot ?? throw new InvalidOperationException("No protected trust authority for this profile");
            byte[] publicKey = root.StageReplacementDomainRoot();
            string domainId;
            do
            {
                domainId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            } while (string.Equals(domainId, previousDomainId, StringComparison.Ordinal));
            return new(domainId, DerivePeer(publicKey), Convert.ToHexStringLower(publicKey), 1);
        }

        internal void CommitReplacementTrustDomain() =>
            (trustRoot ?? throw new InvalidOperationException("No protected trust authority for this profile")).CommitReplacementDomainRoot();

        internal void DiscardReplacementTrustDomain() => trustRoot?.DiscardReplacementDomainRoot();

        internal bool Matches(StoredTrustDomain domain)
        {
            if (trustRoot is null) return false;
            byte[] publicKey = trustRoot.ReadPublicKey();
            return Convert.ToHexStringLower(publicKey) == domain.PublicKey && DerivePeer(publicKey) == domain.AuthorityPeer;
        }

        internal bool VerifySignature(byte[] key, byte[] message, ReadOnlySpan<byte> signature) =>
            signature.Length == 64 && verifyTrustSignature?.Invoke(key, message, signature.ToArray()) == true;

        internal byte[] SignTrustRecord(StoredTrustDomain domain, byte[] message) =>
            (trustRoot ?? throw new InvalidOperationException("Protected domain authority is unavailable"))
                .Sign(Convert.FromHexString(domain.PublicKey), message);

        internal string DerivePeer(byte[] key)
        {
            byte[] peer = initialPeerId(key);
            if (peer.Length != 32 || peer.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                throw new InvalidDataException("Invalid cryptographic peer identity");
            return Convert.ToHexStringLower(peer);
        }
    }

    /// <summary>Explicit local initialization for a fresh profile, after platform owner consent.</summary>
    public StoredTrustDomain CreateFirstTrustDomain()
    {
        lock (_gate)
        {
            EnsureActive();
            if (_identity is not { } identity || _state.TrustDomain is not null || _state.Peers.Count != 0 ||
                _state.Recoveries.Count != 0 || _state.Admissions is { Count: > 0 })
                throw new InvalidOperationException("A first domain requires a fresh protected profile");
            var domain = identity.InitializeTrustDomain();
            Commit(_state with { SchemaVersion = 3, Admissions = [], TrustDomain = domain });
            WriteBackupReminderCore(new(domain.Id, MoDi.App.Contracts.Trust.TrustBackupReminderState.PendingFirstBackup, _state.Revision, null));
            Changed?.Invoke();
            return domain;
        }
    }
    public NextCoreStateSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            EnsureActive();
            return _state with {
                Peers = Array.AsReadOnly(_state.Peers.ToArray()),
                Recoveries = Array.AsReadOnly(_state.Recoveries.ToArray()),
                Admissions = _state.Admissions is { } admissions ? Array.AsReadOnly(admissions.ToArray()) : null,
                PendingTrustImport = _state.PendingTrustImport is { } pending
                    ? pending with { PendingPeers = Array.AsReadOnly(pending.PendingPeers.ToArray()) } : null
            };
        }
    }

    public TrustBackupAvailability GetTrustBackupAvailability()
    {
        lock (_gate)
        {
            EnsureActive();
            return _state.TrustDomain is null ? TrustBackupAvailability.Unavailable : TrustBackupAvailability.ConfigurationOnly;
        }
    }

    public MoDi.App.Contracts.Trust.TrustRecoverabilitySnapshot GetTrustRecoverability()
    {
        lock (_gate)
        {
            EnsureActive();
            if (_state.TrustDomain is not { } domain)
            {
                return new(
                    MoDi.App.Contracts.Trust.TrustRecoverabilityKind.Unavailable,
                    HasTrustDomain: false,
                    LocalIsDomainAdmin: false,
                    CanExportConfiguration: false,
                    HasActiveRecoveryAuthority: false,
                    ActiveRecoveryRevision: null,
                    CanRecoverExistingDomain: false,
                    AllCredentialsLostRequiresNewDomain: false);
            }
            bool isAdmin = _identity?.Matches(domain) == true;
            bool hasRecovery = _state.RecoveryAuthority?.PublicKey is not null;
            long? recoveryRev = hasRecovery ? _state.RecoveryAuthority!.Revision : null;
            var kind = !isAdmin && !hasRecovery
                ? MoDi.App.Contracts.Trust.TrustRecoverabilityKind.Unavailable
                : hasRecovery
                    ? MoDi.App.Contracts.Trust.TrustRecoverabilityKind.ConfigurationAndIdentityRecovery
                    : MoDi.App.Contracts.Trust.TrustRecoverabilityKind.ConfigurationOnly;
            bool canRecover = isAdmin || hasRecovery;
            return new(
                kind,
                HasTrustDomain: true,
                LocalIsDomainAdmin: isAdmin,
                CanExportConfiguration: isAdmin,
                HasActiveRecoveryAuthority: hasRecovery,
                ActiveRecoveryRevision: recoveryRev,
                CanRecoverExistingDomain: canRecover,
                AllCredentialsLostRequiresNewDomain: !canRecover);
        }
    }

    public bool LocalMatchesDomainRoot()
    {
        lock (_gate)
        {
            EnsureActive();
            return _state.TrustDomain is { } domain && _identity?.Matches(domain) == true;
        }
    }

    private sealed record StoredBackupReminder(
        [property: JsonRequired] string DomainId,
        [property: JsonRequired] MoDi.App.Contracts.Trust.TrustBackupReminderState State,
        [property: JsonRequired] long PendingSinceRevision,
        long? LastCompletedRevision = null);

    private string BackupReminderPath => Path.Combine(Path.GetDirectoryName(_path)!, "trust-backup-reminder.json");

    public MoDi.App.Contracts.Trust.TrustBackupReminderSnapshot GetBackupReminderSnapshot()
    {
        lock (_gate)
        {
            EnsureActive();
            if (_state.TrustDomain is not { } domain || _identity?.Matches(domain) != true)
                return new(MoDi.App.Contracts.Trust.TrustBackupReminderState.NotApplicable);
            var stored = ReadBackupReminderCore(domain.Id);
            return stored is null
                ? new(MoDi.App.Contracts.Trust.TrustBackupReminderState.PendingFirstBackup, domain.Id, _state.Revision, null)
                : new(stored.State, stored.DomainId, stored.PendingSinceRevision, stored.LastCompletedRevision);
        }
    }

    public MoDi.App.Contracts.Trust.TrustBackupReminderSnapshot DismissBackupReminder()
    {
        lock (_gate)
        {
            EnsureActive();
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain");
            if (_identity?.Matches(domain) != true)
                throw new InvalidOperationException("Protected domain authority is unavailable");
            var existing = ReadBackupReminderCore(domain.Id);
            var nextState = existing?.State == MoDi.App.Contracts.Trust.TrustBackupReminderState.Completed
                ? MoDi.App.Contracts.Trust.TrustBackupReminderState.Completed
                : MoDi.App.Contracts.Trust.TrustBackupReminderState.Dismissed;
            var next = new StoredBackupReminder(
                domain.Id,
                nextState,
                existing?.PendingSinceRevision ?? _state.Revision,
                existing?.LastCompletedRevision);
            WriteBackupReminderCore(next);
            Changed?.Invoke();
            return new(next.State, next.DomainId, next.PendingSinceRevision, next.LastCompletedRevision);
        }
    }

    public MoDi.App.Contracts.Trust.TrustBackupReminderSnapshot MarkBackupCompleted()
    {
        lock (_gate)
        {
            EnsureActive();
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain");
            if (_identity?.Matches(domain) != true)
                throw new InvalidOperationException("Protected domain authority is unavailable");
            var existing = ReadBackupReminderCore(domain.Id);
            var next = new StoredBackupReminder(
                domain.Id,
                MoDi.App.Contracts.Trust.TrustBackupReminderState.Completed,
                existing?.PendingSinceRevision ?? _state.Revision,
                _state.Revision);
            WriteBackupReminderCore(next);
            Changed?.Invoke();
            return new(next.State, next.DomainId, next.PendingSinceRevision, next.LastCompletedRevision);
        }
    }

    private StoredBackupReminder? ReadBackupReminderCore(string expectedDomainId)
    {
        string reminderPath = BackupReminderPath;
        CheckNoLinks(reminderPath);
        if (!File.Exists(reminderPath)) return null;
        using var stream = new FileStream(reminderPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 4096) throw new InvalidDataException("Backup reminder metadata budget exceeded");
        var stored = JsonSerializer.Deserialize<StoredBackupReminder>(stream, Json)
            ?? throw new InvalidDataException("Invalid backup reminder metadata");
        return string.Equals(stored.DomainId, expectedDomainId, StringComparison.Ordinal) ? stored : null;
    }

    private void WriteBackupReminderCore(StoredBackupReminder reminder)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(reminder, Json);
        WriteOwnedDocument(BackupReminderPath, bytes);
    }

    /// <summary>Explicit local domain exit and new-domain creation when credentials are permanently lost.
    /// Atomically stages both the replacement root and clean state before committing; old domain A rights are never inherited.</summary>
    public StoredTrustDomain LeaveOldDomainAndInitializeNewDomain(string expectedOldDomainId)
    {
        if (!StoredTrustDomain.IsFingerprint(expectedOldDomainId))
            throw new ArgumentException("Valid expected old domain identifier is required.", nameof(expectedOldDomainId));
        lock (_gate)
        {
            EnsureActive();
            if (_state.TrustDomain is not { } oldDomain || !string.Equals(oldDomain.Id, expectedOldDomainId, StringComparison.Ordinal))
                throw new InvalidOperationException("Current trust domain does not match the confirmed domain to leave.");
            var identity = _identity ?? throw new InvalidOperationException("Protected domain authority is unavailable.");
            var newDomain = identity.StageReplacementTrustDomain(oldDomain.Id);
            var nextState = new NextCoreStateSnapshot(
                SchemaVersion: 3,
                Revision: checked(_state.Revision + 1),
                LocalPeer: _state.LocalPeer,
                Peers: [],
                Recoveries: [],
                Admissions: [],
                TrustDomain: newDomain,
                PendingTrustImport: null,
                RecoveryAuthority: null);
            Validate(nextState);
            byte[] stateBytes = JsonSerializer.SerializeToUtf8Bytes(nextState, Json);
            if (stateBytes.Length > MaximumBytes)
            {
                identity.DiscardReplacementTrustDomain();
                throw new InvalidDataException("State budget exceeded");
            }
            string stagingState = _path + ".new";
            try
            {
                CheckNoLinks(_path);
                CheckNoLinks(stagingState);
                using (var output = new FileStream(stagingState, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    output.Write(stateBytes);
                    output.Flush(flushToDisk: true);
                }
            }
            catch
            {
                identity.DiscardReplacementTrustDomain();
                throw;
            }

            try
            {
                identity.CommitReplacementTrustDomain();
                File.Move(stagingState, _path, overwrite: true);
                _state = nextState;
                _liveAdmissions.Clear();
                WriteBackupReminderCore(new(newDomain.Id, MoDi.App.Contracts.Trust.TrustBackupReminderState.PendingFirstBackup, _state.Revision, null));
                Changed?.Invoke();
                return newDomain;
            }
            catch
            {
                _poisoned = true;
                throw;
            }
        }
    }

    /// <summary>Called by the trusted QR responder after verifying the native request and current local consent.</summary>
    public bool TryConsumeQrInvitation(QrInvitationUse use, long nowUnixSeconds)
    {
        ArgumentNullException.ThrowIfNull(use);
        lock (_gate)
        {
            EnsureActive();
            if (use.VerifiedPeer == _state.LocalPeer ||
                _state.Peers.Any(peer => peer.Id == use.VerifiedPeer && peer.Policy == RememberedPeerPolicy.Revoked))
                return false;
            return QrInvitationJournal.TryConsume(Path.Combine(Path.GetDirectoryName(_path)!, "qr-consumption.bin"), use, nowUnixSeconds);
        }
    }

    /// <summary>Trusted local enrollment owner only, after verifying the configured registration and obtaining consent.</summary>
    public string BeginPakeVerification(string registration, long nowUnixSeconds, long expiresUnixSeconds, int allowance)
    {
        lock (_gate)
        {
            EnsureActive();
            return PakeVerificationBudget.Begin(Path.GetDirectoryName(_path)!, registration, nowUnixSeconds, expiresUnixSeconds, allowance);
        }
    }

    /// <summary>Reserves one attempt before making verifier material available to the exact native attempt.</summary>
    public bool TryReservePakeAttempt(string registration, string window, string attempt, long nowUnixSeconds)
    {
        lock (_gate)
        {
            EnsureActive();
            return PakeVerificationBudget.TryReserve(Path.GetDirectoryName(_path)!, registration, window, attempt, nowUnixSeconds);
        }
    }

    /// <summary>Trusted provisioning only. The verifier comes from the approved PAKE registration provider.</summary>
    public void StorePakeVerifierRecord(string registration, string parametersDigest, ReadOnlySpan<byte> record, Func<byte[], byte[]> protect)
    {
        ArgumentNullException.ThrowIfNull(protect);
        if (!PakeVerificationBudget.IsId(registration) || !StoredTrustDomain.IsFingerprint(parametersDigest))
            throw new ArgumentException("Invalid PAKE registration scope");
        lock (_gate)
        {
            EnsureActive();
            ProtectedPakeVerifier.Store(PakeVerifierPath(registration), registration, _state.LocalPeer, parametersDigest, record, protect);
        }
    }

    /// <summary>Exposes a borrowed verifier to the trusted native setup caller only after consuming its exact reservation.</summary>
    public bool WithPakeVerifierRecord(string registration, string parametersDigest, string window, string attempt, long nowUnixSeconds,
        Func<byte[], byte[]> unprotect, Action<ReadOnlyMemory<byte>> use)
    {
        ArgumentNullException.ThrowIfNull(unprotect);
        ArgumentNullException.ThrowIfNull(use);
        lock (_gate)
        {
            EnsureActive();
            if (!PakeVerificationBudget.IsId(registration) || !StoredTrustDomain.IsFingerprint(parametersDigest)) return false;
            string path = PakeVerifierPath(registration);
            CheckNoLinks(path);
            if (!File.Exists(path) || !TryReservePakeAttempt(registration, window, attempt, nowUnixSeconds)) return false;
            ProtectedPakeVerifier.Read(path, registration, _state.LocalPeer, parametersDigest, unprotect, use);
            return true;
        }
    }

    private string PakeVerifierPath(string registration) =>
        Path.Combine(Path.GetDirectoryName(_path)!, $"verifier-{registration}.bin");

    /// <summary>Trusted host only, after authorizing the user's request. A distribution container must protect this snapshot.</summary>
    public TrustConfigurationSnapshot CaptureTrustConfiguration()
    {
        lock (_gate)
        {
            EnsureActive();
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain to capture");
            if (_identity?.Matches(domain) != true)
                throw new InvalidOperationException("Protected domain authority is unavailable");
            var confirmed = _state.Admissions!.Where(item => item.Confirmed).ToArray();
            var aliases = _state.Peers.ToDictionary(item => item.Id, item => item.Alias, StringComparer.Ordinal);
            var peers = confirmed.Select(item => new TrustConfigurationPeer(item.RemotePeer, item.IdentityAlgorithm, item.PublicKey,
                    aliases.GetValueOrDefault(item.RemotePeer)))
                .Distinct().OrderBy(item => item.PeerId, StringComparer.Ordinal).ToArray();
            var grants = confirmed.Select(item => new TrustConfigurationGrant(item.RemotePeer, item.IssuerPeer ?? domain.AuthorityPeer,
                    item.GrantRevision, item.PermissionDigest))
                .Distinct().OrderBy(item => item.PeerId, StringComparer.Ordinal).ThenBy(item => item.IssuerPeer, StringComparer.Ordinal)
                .ThenBy(item => item.Revision).ThenBy(item => item.PermissionDigest, StringComparer.Ordinal).ToArray();
            string[] revocations = _state.Peers.Where(item => item.Policy == RememberedPeerPolicy.Revoked)
                .Select(item => item.Id).Order(StringComparer.Ordinal).ToArray();
            return new(1, _state.LocalPeer, _state.Revision, domain, Array.AsReadOnly(peers), Array.AsReadOnly(grants), Array.AsReadOnly(revocations));
        }
    }

    public byte[] SealTrustConfigurationBackup(ReadOnlySpan<byte> backupKey)
    {
        lock (_gate)
        {
            var snapshot = CaptureTrustConfiguration();
            return TrustConfigurationBackup.Seal(snapshot, backupKey, message => _identity!.SignTrustRecord(snapshot.Domain, message));
        }
    }

    public TrustConfigurationSnapshot OpenTrustConfigurationBackup(ReadOnlySpan<byte> file, ReadOnlySpan<byte> backupKey)
    {
        lock (_gate)
        {
            EnsureActive();
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain to verify");
            return TrustConfigurationBackup.Open(file, backupKey, domain,
                (key, message, proof) => _identity?.VerifySignature(key, message, proof) == true);
        }
    }

    /// <summary>Shows a possible configuration import without granting authority or modifying the profile.</summary>
    public TrustImportPreview PreviewTrustConfiguration(TrustConfigurationSnapshot candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        lock (_gate)
        {
            EnsureActive();
            if (candidate.SchemaVersion != 1 || candidate.SourceRevision <= 0 || !StoredTrustDomain.IsFingerprint(candidate.SourcePeer) ||
                candidate.Peers is not { Count: <= 128 } || candidate.Grants is not { Count: <= 128 } ||
                candidate.RevokedPeers is not { Count: <= 256 } || candidate.Peers.Any(item => item is null || !StoredTrustDomain.IsFingerprint(item.PeerId)))
                throw new InvalidDataException("Invalid trust configuration scope");

            if (_state.TrustDomain is not { } current || current != candidate.Domain)
                return new(TrustImportDisposition.ForeignDomain, [], []);
            var presented = candidate.Peers.Select(item => item.PeerId).ToHashSet(StringComparer.Ordinal);
            var revoked = _state.Peers.Where(item => item.Policy == RememberedPeerPolicy.Revoked).Select(item => item.Id);
            var blocked = presented.Intersect(revoked, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            bool olderThanLocal = candidate.SourcePeer == _state.LocalPeer && candidate.SourceRevision < _state.Revision;
            bool olderThanPending = _state.PendingTrustImport is { } pendingReview &&
                candidate.SourcePeer == pendingReview.SourcePeer && candidate.SourceRevision < pendingReview.SourceRevision;
            if (olderThanLocal || olderThanPending)
                return new(TrustImportDisposition.StaleSource, [], Array.AsReadOnly(blocked));
            var pending = presented.Except(blocked, StringComparer.Ordinal).Except(candidate.RevokedPeers, StringComparer.Ordinal)
                .Where(peer => peer != _state.LocalPeer).Order(StringComparer.Ordinal).ToArray();
            return new(TrustImportDisposition.PendingVerification, Array.AsReadOnly(pending), Array.AsReadOnly(blocked));
        }
    }

    /// <summary>Trusted host only. Stage the authenticated file for an explicit confirmation without retaining its key.</summary>
    public StagedTrustConfigurationImport StageTrustConfigurationImport(ReadOnlySpan<byte> file, ReadOnlySpan<byte> backupKey)
    {
        lock (_gate)
        {
            EnsureActive();
            if (file.Length > TrustConfigurationBackup.MaxFileBytes) throw new InvalidDataException("Backup exceeds its file budget");
            byte[] document = file.ToArray();
            var candidate = OpenTrustConfigurationBackup(document, backupKey);
            var preview = PreviewTrustConfiguration(candidate);
            if (preview.Disposition != TrustImportDisposition.PendingVerification)
                throw new InvalidOperationException("Trust configuration cannot be staged in this profile");
            var receipt = new PendingTrustConfigurationImport(Convert.ToHexStringLower(SHA256.HashData(document)),
                candidate.SourcePeer, candidate.SourceRevision, preview.PendingPeers);
            return new(this, _state.Revision, receipt, preview);
        }
    }

    /// <summary>Commits review metadata only. Active trust remains under the enrollment and revocation owner.</summary>
    public PendingTrustConfigurationImport CommitTrustConfigurationImport(StagedTrustConfigurationImport staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        lock (_gate)
        {
            EnsureActive();
            if (!ReferenceEquals(staged.Owner, this) || staged.Revision != _state.Revision)
                throw new InvalidOperationException("Trust configuration preview no longer matches this owner and revision");
            Commit(_state with { SchemaVersion = Math.Max(4, _state.SchemaVersion), PendingTrustImport = staged.Receipt });
            return staged.Receipt;
        }
    }

    /// <summary>Trusted host only, after explicit local consent to enroll a distinct recovery credential.</summary>
    public byte[] GetRecoveryKeyRegistrationMessage(ReadOnlySpan<byte> publicKey)
    {
        lock (_gate) return PrepareRecoveryRegistration(publicKey).Message;
    }

    public StoredRecoveryAuthority RegisterRecoveryKey(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> proof)
    {
        lock (_gate)
        {
            var registration = PrepareRecoveryRegistration(publicKey);
            if (!registration.Identity.VerifySignature(Convert.FromHexString(registration.Key), registration.Message, proof))
                throw new InvalidOperationException("Recovery credential possession was not verified");
            return CommitRecoveryAuthority(registration.Domain, registration.Identity, registration.Revision, registration.Key);
        }
    }

    public void RevokeRecoveryKey(long expectedRevision)
    {
        lock (_gate)
        {
            var (domain, identity) = GetRecoveryOwner();
            if (_state.RecoveryAuthority is not { PublicKey: not null } current || current.Revision != expectedRevision)
                throw new InvalidOperationException("Recovery authority has changed or was already revoked");
            CommitRecoveryAuthority(domain, identity, checked(current.Revision + 1), null);
        }
    }

    private (StoredTrustDomain Domain, BoundIdentity Identity, long Revision, string Key, byte[] Message)
        PrepareRecoveryRegistration(ReadOnlySpan<byte> publicKey)
    {
        var (domain, identity) = GetRecoveryOwner();
        if (publicKey.Length != 32) throw new ArgumentException("A distinct recovery public key is required", nameof(publicKey));
        string key = Convert.ToHexStringLower(publicKey);
        if (!StoredTrustDomain.IsFingerprint(key) || key == domain.PublicKey || identity.DerivePeer(Convert.FromHexString(key)) == _state.LocalPeer)
            throw new ArgumentException("A distinct recovery public key is required", nameof(publicKey));
        long revision = checked((_state.RecoveryAuthority?.Revision ?? 0) + 1);
        return (domain, identity, revision, key,
            StoredRecoveryAuthority.Message(domain, _state.LocalPeer, revision, key, _state.Revision));
    }

    private (StoredTrustDomain Domain, BoundIdentity Identity) GetRecoveryOwner()
    {
        EnsureActive();
        if (_state.TrustDomain is not { } domain || _identity is not { } identity || !identity.Matches(domain))
            throw new InvalidOperationException("Protected recovery authority is unavailable");
        return (domain, identity);
    }

    private StoredRecoveryAuthority CommitRecoveryAuthority(StoredTrustDomain domain, BoundIdentity identity, long revision, string? key)
    {
        string signature = Convert.ToHexStringLower(identity.SignTrustRecord(domain,
            StoredRecoveryAuthority.Message(domain, _state.LocalPeer, revision, key)));
        var recovery = new StoredRecoveryAuthority(revision, key, signature);
        Commit(_state with
        {
            SchemaVersion = 5, RecoveryAuthority = recovery,
            Admissions = _state.Admissions!.Where(item => item.RecoveryRevision is null || item.Confirmed).ToArray()
        });
        foreach (var instance in _liveAdmissions.Values.Where(entry => entry.Admission.RecoveryRevision is not null && !entry.Confirmed)
            .Select(entry => entry.Admission.Instance).ToArray())
            _liveAdmissions.Remove(instance);
        if (key is not null)
        {
            var existing = ReadBackupReminderCore(domain.Id);
            WriteBackupReminderCore(new(domain.Id, MoDi.App.Contracts.Trust.TrustBackupReminderState.PendingFirstBackup, _state.Revision, existing?.LastCompletedRevision));
        }
        Changed?.Invoke();
        return recovery;
    }

    /// <summary>Trusted host only, for an exact prepared native admission after explicit recovery consent.</summary>
    public byte[] GetRecoveryEnrollmentMessage(StoredAdmission admission)
    {
        lock (_gate)
        {
            var (domain, _, recovery) = GetActiveRecoveryAuthority(admission);
            return StoredRecoveryAuthority.EnrollmentMessage(domain, admission, recovery.Revision);
        }
    }

    public AdmissionJournalEntry StageRecoveredDomainAdmission(StoredAdmission admission, ReadOnlySpan<byte> proof)
    {
        lock (_gate)
        {
            var (domain, identity, recovery) = GetActiveRecoveryAuthority(admission);
            if (!identity.VerifySignature(Convert.FromHexString(recovery.PublicKey!),
                StoredRecoveryAuthority.EnrollmentMessage(domain, admission, recovery.Revision), proof))
                throw new InvalidOperationException("Current recovery proof was not accepted");
            return StageAdmission(admission with { RecoveryRevision = recovery.Revision });
        }
    }

    /// <summary>Trusted host only, after separate consent to export the registered recovery credential.</summary>
    public byte[] SealRecoveryKeyBackup(ReadOnlySpan<byte> backupKey, ReadOnlySpan<byte> recoverySeed,
        Func<byte[], byte[]> derivePublicKey)
    {
        lock (_gate)
        {
            var (domain, identity) = GetRecoveryOwner();
            if (_state.RecoveryAuthority is not { PublicKey: not null } recovery)
                throw new InvalidOperationException("No current registered recovery credential");
            return TrustRecoveryBackup.Seal(domain, recovery, backupKey, recoverySeed, derivePublicKey,
                message => identity.SignTrustRecord(domain, message));
        }
    }

    /// <summary>Produces only the proof for an exact prepared admission under current recovery authority.</summary>
    public byte[] UseRecoveryKeyBackupForAdmission(ReadOnlySpan<byte> file, ReadOnlySpan<byte> backupKey, StoredAdmission admission,
        Func<byte[], byte[]> derivePublicKey, Func<byte[], ReadOnlyMemory<byte>, byte[]> signRecovery)
    {
        lock (_gate)
        {
            var (domain, identity, recovery) = GetActiveRecoveryAuthority(admission);
            return TrustRecoveryBackup.SignAdmission(domain, recovery, file, backupKey,
                StoredRecoveryAuthority.EnrollmentMessage(domain, admission, recovery.Revision),
                (key, message, proof) => identity.VerifySignature(key, message, proof), derivePublicKey, signRecovery);
        }
    }

    private (StoredTrustDomain Domain, BoundIdentity Identity, StoredRecoveryAuthority Recovery)
        GetActiveRecoveryAuthority(StoredAdmission admission)
    {
        var (domain, identity) = GetRecoveryOwner();
        ValidatePreparedAdmission(admission);
        var recovery = _state.RecoveryAuthority;
        if (recovery?.PublicKey is not { } key || key == admission.PublicKey)
            throw new InvalidOperationException("Recovery requires an active credential separate from the new identity");
        return (domain, identity, recovery);
    }


    /// <summary>Called by trusted local policy only after consent and an exact prepared admission.</summary>
    public AdmissionJournalEntry StageLongTermAdmission(StoredAdmission admission)
    {
        lock (_gate)
        {
            EnsureActive();
            if (_state.TrustDomain is not null)
                throw new InvalidOperationException("This device requires its current domain's enrollment authority");
            ValidatePreparedAdmission(admission);
            return StageAdmission(admission);
        }
    }

    /// <summary>Produces the exact bytes for the current domain's authorized local signer.</summary>
    public byte[] GetDomainEnrollmentMessage(StoredAdmission admission)
    {
        lock (_gate)
        {
            EnsureActive();
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain");
            ValidatePreparedAdmission(admission);
            return domain.EnrollmentMessage(admission);
        }
    }

    public AdmissionJournalEntry StageDomainAdmission(StoredAdmission admission, ReadOnlySpan<byte> signature)
    {
        lock (_gate)
        {
            EnsureActive();
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain");
            ValidatePreparedAdmission(admission);
            if (_identity?.VerifySignature(Convert.FromHexString(domain.PublicKey), domain.EnrollmentMessage(admission), signature) != true)
                throw new InvalidOperationException("Current domain enrollment proof was not accepted");
            return StageAdmission(admission);
        }
    }

    public byte[] GetDomainDelegationMessage(StoredAdmission admission, ReadOnlySpan<byte> issuerPublicKey)
    {
        lock (_gate)
        {
            EnsureActive();
            ValidatePreparedAdmission(admission);
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain");
            if (issuerPublicKey.Length != 32) throw new ArgumentException("Invalid domain issuer key", nameof(issuerPublicKey));
            byte[] issuerKey = issuerPublicKey.ToArray();
            RequireDomainIssuer(admission, issuerKey);
            return domain.DelegationMessage(admission, issuerKey);
        }
    }

    public AdmissionJournalEntry StageDelegatedDomainAdmission(StoredAdmission admission, ReadOnlySpan<byte> issuerPublicKey,
        ReadOnlySpan<byte> rootProof, ReadOnlySpan<byte> issuerProof)
    {
        lock (_gate)
        {
            EnsureActive();
            ValidatePreparedAdmission(admission);
            var domain = _state.TrustDomain ?? throw new InvalidOperationException("No active trust domain");
            if (issuerPublicKey.Length != 32) throw new ArgumentException("Invalid domain issuer key", nameof(issuerPublicKey));
            byte[] issuerKey = issuerPublicKey.ToArray();
            var issuer = RequireDomainIssuer(admission, issuerKey);
            if (_identity is not { } identity ||
                !identity.VerifySignature(Convert.FromHexString(domain.PublicKey), domain.DelegationMessage(admission, issuerKey), rootProof) ||
                !identity.VerifySignature(issuerKey, domain.EnrollmentMessage(admission), issuerProof))
                throw new InvalidOperationException("Scoped domain delegation proof was not accepted");
            return StageAdmission(admission with { IssuerPeer = issuer.Admission.RemotePeer }, issuer);
        }
    }

    private AdmissionJournalEntry RequireDomainIssuer(StoredAdmission admission, byte[] issuerKey)
    {
        if (issuerKey.Length != 32 || issuerKey.AsSpan().IndexOfAnyExcept((byte)0) < 0 || _identity is not { } identity)
            throw new ArgumentException("Invalid domain issuer key");
        string peer = identity.DerivePeer(issuerKey);
        string publicKey = Convert.ToHexStringLower(issuerKey);
        if (peer == admission.RemotePeer || peer == _state.TrustDomain?.AuthorityPeer)
            throw new InvalidOperationException("Delegation requires a separate directly authorized issuer");
        return _liveAdmissions.Values.FirstOrDefault(entry => entry.Confirmed && entry.Issuer is null && entry.Admission.RecoveryRevision is null &&
            entry.Admission.RemotePeer == peer && entry.Admission.PublicKey == publicKey) ??
            throw new InvalidOperationException("Domain issuer has no current directly authorized admission");
    }

    private void ValidatePreparedAdmission(StoredAdmission admission)
    {
        if (admission.Confirmed || admission.IssuerPeer is not null || admission.RecoveryRevision is not null || !admission.IsValid() ||
            _identity?.Matches(admission, _state.LocalPeer) == false)
            throw new ArgumentException("Invalid prepared admission");
        if (_state.Peers.Any(peer => peer.Id == admission.RemotePeer && peer.Policy == RememberedPeerPolicy.Revoked))
            throw new InvalidOperationException("Peer authorization was withdrawn");
    }

    private AdmissionJournalEntry StageAdmission(StoredAdmission admission, AdmissionJournalEntry? issuer = null)
    {
        var existing = _state.Admissions ?? [];
        if (_liveAdmissions.TryGetValue(admission.Instance, out var live) && live.Admission == admission && live.Issuer == issuer)
            return live;
        if (existing.Any(item => item.Instance == admission.Instance || item.Authorization == admission.Authorization))
            throw new InvalidOperationException("Admission association was already used");
        if (existing.Any(item => item.LocalPeer == admission.LocalPeer && item.RemotePeer == admission.RemotePeer &&
            (item.IdentityAlgorithm != admission.IdentityAlgorithm || item.PublicKey != admission.PublicKey)))
            throw new InvalidOperationException("Identity rotation requires separate authority");
        Commit(_state with { SchemaVersion = Math.Max(2, _state.SchemaVersion), Admissions = existing.Append(admission).ToArray() });
        var entry = new AdmissionJournalEntry(this, admission, issuer);
        _liveAdmissions.Add(admission.Instance, entry);
        return entry;
    }

    /// <summary>Called after the exact native owner reports joint committed Ready.</summary>
    public void ConfirmLongTermAdmission(AdmissionJournalEntry entry)
    {
        lock (_gate)
        {
            EnsureActive();
            var admission = entry.Admission;
            if (entry.Owner != this || !_liveAdmissions.TryGetValue(admission.Instance, out var live) || live != entry ||
                _state.Admissions is not { } records || entry.Issuer is { } issuer && !IsLive(issuer))
                throw new InvalidOperationException("Admission confirmation has no live authority");
            var current = records.SingleOrDefault(item => item.Instance == admission.Instance);
            if (current is null || (current with { Confirmed = false }) != admission)
                throw new InvalidOperationException("Admission confirmation does not match the stored grant");
            if (!current.Confirmed)
                Commit(_state with { Admissions = records.Select(item => item == current ? item with { Confirmed = true } : item).ToArray() });
            entry.Confirmed = true;
        }
    }
    /// <summary>Checks the exact live commit. A reopened journal preserves evidence only.</summary>
    public bool IsCurrentConfirmedAdmission(AdmissionJournalEntry entry)
    {
        lock (_gate)
        {
            return !_closed && !_poisoned && IsLive(entry) && (entry.Issuer is not { } issuer || IsLive(issuer));
        }
    }

    private bool IsLive(AdmissionJournalEntry entry) => entry.Owner == this && entry.Confirmed &&
        _liveAdmissions.TryGetValue(entry.Admission.Instance, out var live) && live == entry;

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
                Recoveries = _state.Recoveries.Select(item => item.Peer == peer.Value && item.Phase != RecoveryPhase.CleanupBlocked ? item with { Phase = RecoveryPhase.Revoked } : item).ToArray(),
                Admissions = _state.Admissions?.Where(item => item.RemotePeer != peer.Value && item.IssuerPeer != peer.Value).ToArray(),
                PendingTrustImport = _state.PendingTrustImport?.WithoutPeer(peer.Value) });
            foreach (var instance in _liveAdmissions.Values.Where(entry => entry.Admission.RemotePeer == peer.Value || entry.Admission.IssuerPeer == peer.Value)
                .Select(entry => entry.Admission.Instance).ToArray())
                _liveAdmissions.Remove(instance);
        }
    }
    /// <summary>Only an independently authorized manual connection command may create/reset a cycle. Discovery must not call this.</summary>
    public Guid BeginManualRecovery(string scope, PeerId peer, TransportProviderId provider)
    {
        lock (_gate)
        {
            EnsureActive();
            if (_state.TrustDomain is not null)
                throw new InvalidOperationException("Recovery requires verified domain authorization");
            if (!_state.Peers.Any(item => item.Id == peer.Value && item.Policy == RememberedPeerPolicy.Remembered))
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
            EnsureActive();
            if (_state.TrustDomain is not null) return null;
            var current = Find(scope);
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
        Changed?.Invoke();
    }
    private void WriteDocument(NextCoreStateSnapshot state)
    {
        Validate(state); var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json); if (bytes.Length > MaximumBytes) throw new InvalidDataException("State budget exceeded");
        WriteOwnedDocument(_path, bytes);
    }

    internal static void WriteOwnedDocument(string path, byte[] bytes)
    {
        CheckNoLinks(path); CheckNoLinks(path + ".new");
        using (var output = new FileStream(path + ".new", FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { output.Write(bytes); output.Flush(flushToDisk: true); }
        File.Move(path + ".new", path, overwrite: true);
    }
    private static NextCoreStateSnapshot ReadDocument(string path)
    {
        CheckNoLinks(path);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > MaximumBytes) throw new InvalidDataException("State budget exceeded");
            using var document = JsonDocument.Parse(input, new() { MaxDepth = 8 }); RejectDuplicateProperties(document.RootElement);
            var state = document.RootElement.Deserialize<NextCoreStateSnapshot>(Json) ?? throw new InvalidDataException("Missing state");
            if (document.RootElement.TryGetProperty("admissions", out _) != (state.SchemaVersion >= 2) ||
                document.RootElement.TryGetProperty("trustDomain", out _) != (state.SchemaVersion >= 3) ||
                document.RootElement.TryGetProperty("pendingTrustImport", out _) != (state.PendingTrustImport is not null) ||
                document.RootElement.TryGetProperty("recoveryAuthority", out _) != (state.SchemaVersion == 5))
                throw new InvalidDataException("State sections do not match their schema");
            if (document.RootElement.TryGetProperty("admissions", out var admissions) && admissions.ValueKind == JsonValueKind.Array &&
                admissions.EnumerateArray().Any(entry => entry.ValueKind == JsonValueKind.Object &&
                    (entry.TryGetProperty("issuerPeer", out var issuer) && issuer.ValueKind != JsonValueKind.String ||
                     entry.TryGetProperty("recoveryRevision", out var recovery) && recovery.ValueKind != JsonValueKind.Number)))
                throw new InvalidDataException("Invalid admission issuer evidence");
            Validate(state); return state;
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
        if (state.SchemaVersion is < 1 or > 5 || (state.SchemaVersion >= 2) != (state.Admissions is not null) ||
            (state.SchemaVersion >= 3) != (state.TrustDomain is not null) || state.TrustDomain?.IsValid(state.LocalPeer) == false ||
            (state.SchemaVersion < 4 && state.PendingTrustImport is not null || state.SchemaVersion == 4 && state.PendingTrustImport is null) ||
            (state.SchemaVersion == 5) != (state.RecoveryAuthority is not null) || state.RecoveryAuthority?.IsValid() == false ||
            state.Revision <= 0 || state.Peers == null || state.Recoveries == null || state.Peers.Count > 256 || state.Recoveries.Count > 256 ||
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
        if (state.PendingTrustImport is { } pending &&
            (!StoredTrustDomain.IsFingerprint(pending.BackupDigest) || !StoredTrustDomain.IsFingerprint(pending.SourcePeer) ||
                pending.SourceRevision <= 0 || pending.PendingPeers is not { Count: <= 128 } ||
                pending.PendingPeers.Distinct(StringComparer.Ordinal).Count() != pending.PendingPeers.Count ||
                pending.PendingPeers.Any(peer => !StoredTrustDomain.IsFingerprint(peer) || peer == state.LocalPeer ||
                    state.Peers.Any(item => item.Id == peer && item.Policy == RememberedPeerPolicy.Revoked))))
            throw new InvalidDataException("Invalid pending trust configuration");
        foreach (var record in state.Recoveries)
        {
            if (!CapabilityId.TryParse(record.Scope, out _) || !TransportProviderId.TryParse(record.Provider, out _) || record.Cycle == Guid.Empty || record.Attempts is < 0 or > 5 ||
                !Enum.IsDefined(record.Phase) || !state.Peers.Any(peer => peer.Id == record.Peer) || record.Phase == RecoveryPhase.Exhausted && record.Attempts != 5 ||
                record.Phase == RecoveryPhase.Attempting && record.Attempts == 0 || record.Phase is RecoveryPhase.Allowed or RecoveryPhase.Attempting && state.Peers.Single(peer => peer.Id == record.Peer).Policy != RememberedPeerPolicy.Remembered)
                throw new InvalidDataException("Invalid recovery policy");
        }
        if (state.Admissions is { } admissions &&
            (admissions.Count > 128 || admissions.Any(item => item is null || !item.IsValid() ||
                item.IssuerPeer is { } issuer && (state.TrustDomain is null || !admissions.Any(parent =>
                    parent is { Confirmed: true, IssuerPeer: null, RecoveryRevision: null } && parent.RemotePeer == issuer)) ||
                item.RecoveryRevision is { } revision && (state.RecoveryAuthority is not { } authority || revision > authority.Revision ||
                    !item.Confirmed && (authority.PublicKey is null || revision != authority.Revision)) ||
                state.Peers.Any(peer => peer.Id == item.RemotePeer && peer.Policy == RememberedPeerPolicy.Revoked)) ||
                admissions.Select(item => item.Instance).Distinct(StringComparer.Ordinal).Count() != admissions.Count ||
                admissions.Select(item => item.Authorization).Distinct(StringComparer.Ordinal).Count() != admissions.Count ||
                admissions.GroupBy(item => (item.LocalPeer, item.RemotePeer)).Any(group =>
                    group.Select(item => (item.IdentityAlgorithm, item.PublicKey)).Distinct().Skip(1).Any())))
            throw new InvalidDataException("Invalid admission journal");
    }
    private static void ValidatePeer(string value)
    { if (!PeerId.TryParse(value, out _) || value.Any(char.IsControl)) throw new InvalidDataException("Invalid peer identity"); }
    internal static void CheckNoLinks(string path)
    {
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked state paths are not admitted");
    }
    private void EnsureActive() { ObjectDisposedException.ThrowIf(_closed, this); if (_poisoned) throw new InvalidOperationException("State write outcome requires reopening and validation"); }
    public void Dispose() { lock (_gate) { if (_closed) return; _closed = true; _writer.Dispose(); } }
}
