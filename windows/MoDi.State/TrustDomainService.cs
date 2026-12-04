using System.Buffers.Binary;
using System.Security.Cryptography;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Trust;

namespace MoDi.State;

/// <summary>Protected CoreService implementation backing ITrustDomainDirectory, ITrustUpdates and ITrustRecoveryCommands.
/// Keeps Active session facts, Observed discovery facts and Trusted domain/grant facts strictly separated.</summary>
public sealed class TrustDomainService : ITrustDomainDirectory, ITrustRecoveryCommands, IDisposable
{
    public static readonly CapabilityId TransferCapability = CapabilityId.Parse("trust.backup-transfer");
    public static readonly ChannelId TransferChannel = ChannelId.Parse("trust/backup-transfer");

    private readonly object _gate = new();
    private readonly NextCoreStateStore? _store;
    private readonly string? _diagnosticCode;
    private readonly Func<IReadOnlyList<ProtocolSessionSnapshot>> _protocolSessions;
    private readonly Func<SessionDirectorySnapshot> _sessionTopology;
    private readonly Func<PeerDirectorySnapshot> _peerDirectory;
    private readonly Func<byte[], byte[]>? _derivePublicKey;
    private readonly Func<byte[], ReadOnlyMemory<byte>, byte[]>? _signWithSeed;
    private readonly TrustUpdateHub _updates;
    private readonly Dictionary<Guid, (StagedTrustConfigurationImport Staged, TrustImportDiffSnapshot Diff)> _stagedImports = [];
    private readonly Dictionary<Guid, LeaveDomainConfirmationReceipt> _leaveConfirmations = [];
    private readonly Dictionary<Guid, TrustTransferConsentReceipt> _transferConsents = [];
    private bool _closed;

    public TrustDomainService(
        NextCoreStateStore store,
        Func<IReadOnlyList<ProtocolSessionSnapshot>>? protocolSessions = null,
        Func<SessionDirectorySnapshot>? sessionTopology = null,
        Func<PeerDirectorySnapshot>? peerDirectory = null,
        Func<byte[], byte[]>? derivePublicKey = null,
        Func<byte[], ReadOnlyMemory<byte>, byte[]>? signWithSeed = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _protocolSessions = protocolSessions ?? (() => []);
        _sessionTopology = sessionTopology ?? (() => new SessionDirectorySnapshot([]));
        _peerDirectory = peerDirectory ?? (() => new PeerDirectorySnapshot(0, [], [], []));
        _derivePublicKey = derivePublicKey;
        _signWithSeed = signWithSeed;
        _updates = new TrustUpdateHub(BuildSnapshot);
        _store.Changed += NotifyExternalStateChanged;
    }

    private TrustDomainService(
        string diagnosticCode,
        Func<IReadOnlyList<ProtocolSessionSnapshot>>? protocolSessions,
        Func<SessionDirectorySnapshot>? sessionTopology,
        Func<PeerDirectorySnapshot>? peerDirectory)
    {
        if (string.IsNullOrWhiteSpace(diagnosticCode))
            throw new ArgumentException("A non-empty diagnostic code is required.", nameof(diagnosticCode));
        _diagnosticCode = diagnosticCode;
        _protocolSessions = protocolSessions ?? (() => []);
        _sessionTopology = sessionTopology ?? (() => new SessionDirectorySnapshot([]));
        _peerDirectory = peerDirectory ?? (() => new PeerDirectorySnapshot(0, [], [], []));
        _updates = new TrustUpdateHub(BuildSnapshot);
    }

    /// <summary>Creates a safe read-only diagnostic service when local identity or state is corrupted on disk,
    /// without regenerating a default identity or erasing existing evidence.</summary>
    public static TrustDomainService ForCorruptedProfile(
        string diagnosticCode,
        Func<IReadOnlyList<ProtocolSessionSnapshot>>? protocolSessions = null,
        Func<SessionDirectorySnapshot>? sessionTopology = null,
        Func<PeerDirectorySnapshot>? peerDirectory = null) =>
        new(diagnosticCode, protocolSessions, sessionTopology, peerDirectory);

    /// <summary>Attempts to open a bound store; if existing identity or state is corrupted, preserves all files untouched
    /// on disk and returns a diagnostic-mode TrustDomainService.</summary>
    public static (TrustDomainService Service, NextCoreStateStore? Store) OpenBoundOrDiagnostic(
        string profileRoot,
        ProtectedLocalIdentity identity,
        Func<byte[], byte[]> initialPeerId,
        ProtectedLocalIdentity? trustRoot = null,
        Func<byte[], byte[], byte[], bool>? verifyTrustSignature = null,
        Func<byte[], byte[]>? derivePublicKey = null,
        Func<byte[], ReadOnlyMemory<byte>, byte[]>? signWithSeed = null,
        Func<IReadOnlyList<ProtocolSessionSnapshot>>? protocolSessions = null,
        Func<SessionDirectorySnapshot>? sessionTopology = null,
        Func<PeerDirectorySnapshot>? peerDirectory = null)
    {
        try
        {
            var store = NextCoreStateStore.OpenBound(profileRoot, identity, initialPeerId, trustRoot, verifyTrustSignature);
            var service = new TrustDomainService(store, protocolSessions, sessionTopology, peerDirectory, derivePublicKey, signWithSeed);
            return (service, store);
        }
        catch (Exception error) when (error is InvalidDataException or CryptographicException or IOException)
        {
            string code = error is CryptographicException ? "IDENTITY_CRYPTO_CORRUPT" : "IDENTITY_OR_STATE_CORRUPT";
            return (ForCorruptedProfile(code, protocolSessions, sessionTopology, peerDirectory), null);
        }
    }

    public void NotifyExternalStateChanged() => _updates.Publish();

    public ITrustDomainDirectory CreateDirectoryView() => new ReadOnlyDirectoryView(this);

    public ITrustRecoveryCommands CreateBorrowedRecoveryCommands() => new BorrowedRecoveryCommands(this);

    internal ITrustUpdates CreateUpdatesView(IResourceScope resources) => _updates.CreateScopedView(resources);

    public TrustDomainViewSnapshot GetSnapshot() => BuildSnapshot();

    public TrustRecoverabilitySnapshot GetRecoverability()
    {
        var store = TryGetHealthyStore();
        return store is null
            ? new TrustRecoverabilitySnapshot(
                TrustRecoverabilityKind.Unavailable,
                HasTrustDomain: false,
                LocalIsDomainAdmin: false,
                CanExportConfiguration: false,
                HasActiveRecoveryAuthority: false,
                ActiveRecoveryRevision: null,
                CanRecoverExistingDomain: false,
                AllCredentialsLostRequiresNewDomain: false)
            : store.GetTrustRecoverability();
    }

    public IDisposable Subscribe(ITrustSnapshotObserver observer) => _updates.SubscribeDirect(observer);

    public TrustedDomainAnchorSnapshot InitializeFirstTrustDomain()
    {
        var store = RequireHealthyStore();
        var domain = store.CreateFirstTrustDomain();
        return ToAnchor(domain, store.LocalMatchesDomainRoot());
    }

    public TrustBackupReminderSnapshot DismissBackupReminder() => RequireHealthyStore().DismissBackupReminder();

    public TrustConfigurationDocumentSnapshot CaptureConfigurationSnapshot()
    {
        var store = RequireHealthyStore();
        return ToDocumentSnapshot(store.CaptureTrustConfiguration(), store.LocalMatchesDomainRoot());
    }

    public byte[] ExportConfigurationBackup(TrustSecretPassphrase passphrase, int kdfIterations = TrustPassphraseBackup.DefaultKdfIterations)
    {
        var store = RequireHealthyStore();
        byte[] envelope = TrustPassphraseBackup.WrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            passphrase,
            kdfIterations,
            derivedKey => store.SealTrustConfigurationBackup(derivedKey));
        store.MarkBackupCompleted();
        return envelope;
    }

    public TrustConfigurationDocumentSnapshot VerifyConfigurationBackup(
        ReadOnlyMemory<byte> encryptedEnvelope,
        TrustSecretPassphrase passphrase)
    {
        var store = RequireHealthyStore();
        var opened = TrustPassphraseBackup.UnwrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            encryptedEnvelope.Span,
            passphrase,
            (inner, derivedKey) => store.OpenTrustConfigurationBackup(inner, derivedKey));
        return ToDocumentSnapshot(opened, store.LocalMatchesDomainRoot());
    }

    public StagedTrustBackupReceipt StageConfigurationBackupImport(
        ReadOnlyMemory<byte> encryptedEnvelope,
        TrustSecretPassphrase passphrase)
    {
        var store = RequireHealthyStore();
        return TrustPassphraseBackup.UnwrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            encryptedEnvelope.Span,
            passphrase,
            (inner, derivedKey) =>
            {
                var candidate = store.OpenTrustConfigurationBackup(inner, derivedKey);
                var current = store.GetSnapshot();
                var preview = store.PreviewTrustConfiguration(candidate);
                string digest = Convert.ToHexStringLower(SHA256.HashData(inner));
                var diff = BuildImportDiff(current, candidate, preview, digest);
                if (preview.Disposition != TrustImportDisposition.PendingVerification)
                    throw new InvalidOperationException($"Trust configuration import rejected with disposition {diff.Disposition}.");
                var staged = store.StageTrustConfigurationImport(inner, derivedKey);
                var stageId = Guid.NewGuid();
                var receipt = new StagedTrustBackupReceipt(stageId, staged.Revision, diff);
                lock (_gate)
                {
                    if (_stagedImports.Count >= 32) _stagedImports.Clear();
                    _stagedImports[stageId] = (staged, diff);
                }
                return receipt;
            });
    }

    public TrustPendingReviewSnapshot CommitConfigurationBackupImport(StagedTrustBackupReceipt staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        var store = RequireHealthyStore();
        StagedTrustConfigurationImport handle;
        lock (_gate)
        {
            if (!_stagedImports.Remove(staged.StageId, out var entry))
                throw new InvalidOperationException("Unknown or already consumed staged trust configuration import.");
            handle = entry.Staged;
        }
        var committed = store.CommitTrustConfigurationImport(handle);
        return ToPendingReview(committed);
    }

    public ExportedIdentityRecoveryBundle RegisterOrRotateRecoveryBundle(
        TrustSecretPassphrase passphrase,
        int kdfIterations = TrustPassphraseBackup.DefaultKdfIterations)
    {
        var store = RequireHealthyStore();
        var derive = _derivePublicKey ?? throw new InvalidOperationException("Recovery key derivation provider is unavailable.");
        var sign = _signWithSeed ?? throw new InvalidOperationException("Recovery key signing provider is unavailable.");

        byte[] recoverySeed = RandomNumberGenerator.GetBytes(32);
        try
        {
            byte[] recoveryPublicKey = derive(recoverySeed);
            if (recoveryPublicKey.Length != 32)
                throw new InvalidDataException("Invalid derived recovery public key size.");
            byte[] registrationMessage = store.GetRecoveryKeyRegistrationMessage(recoveryPublicKey);
            byte[] possessionProof = sign(recoverySeed, registrationMessage);
            var authority = store.RegisterRecoveryKey(recoveryPublicKey, possessionProof);
            var domain = store.GetSnapshot().TrustDomain!;
            byte[] envelope = TrustPassphraseBackup.WrapWithPassphrase(
                TrustTransferPayloadKind.IdentityRecoveryBundle,
                passphrase,
                kdfIterations,
                derivedKey => store.SealRecoveryKeyBackup(derivedKey, recoverySeed, derive));
            store.MarkBackupCompleted();
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(envelope));
            var descriptor = new IdentityRecoveryBundleDescriptor(
                domain.Id,
                domain.RootRevision,
                authority.Revision,
                authority.PublicKey!,
                sha256);
            return new ExportedIdentityRecoveryBundle(descriptor, envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recoverySeed);
        }
    }

    public void RevokeRecoveryCredentials(long expectedRecoveryRevision) =>
        RequireHealthyStore().RevokeRecoveryKey(expectedRecoveryRevision);

    public TrustedPeerGrantSnapshot AuthorizeNewBoundKeyWithRecoveryBundle(
        ReadOnlyMemory<byte> encryptedRecoveryBundle,
        TrustSecretPassphrase passphrase,
        TrustPreparedRecoveryClaim newBoundDeviceClaim)
    {
        ArgumentNullException.ThrowIfNull(newBoundDeviceClaim);
        var store = RequireHealthyStore();
        var derive = _derivePublicKey ?? throw new InvalidOperationException("Recovery key derivation provider is unavailable.");
        var sign = _signWithSeed ?? throw new InvalidOperationException("Recovery key signing provider is unavailable.");

        var current = store.GetSnapshot();
        var domain = current.TrustDomain ?? throw new InvalidOperationException("No active trust domain.");
        if (string.Equals(newBoundDeviceClaim.NewBoundPublicKeyHex, domain.PublicKey, StringComparison.OrdinalIgnoreCase) ||
            (current.RecoveryAuthority?.PublicKey is { } recoveryPub &&
             string.Equals(newBoundDeviceClaim.NewBoundPublicKeyHex, recoveryPub, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("New bound device key must be distinct from domain and recovery keys; private keys are never cloned.");
        }

        var prepared = new StoredAdmission(
            newBoundDeviceClaim.InstanceHex,
            newBoundDeviceClaim.LogicalSessionHex,
            newBoundDeviceClaim.LocalPeer.Value,
            newBoundDeviceClaim.RemotePeer.Value,
            newBoundDeviceClaim.IdentityAlgorithm,
            newBoundDeviceClaim.NewBoundPublicKeyHex,
            newBoundDeviceClaim.BindingDigestHex,
            newBoundDeviceClaim.MechanismDigestHex,
            newBoundDeviceClaim.AuthorizationHex,
            newBoundDeviceClaim.GrantRevision,
            newBoundDeviceClaim.GrantDeadlineHex,
            newBoundDeviceClaim.PermissionDigestHex,
            Confirmed: false);

        byte[] proof = TrustPassphraseBackup.UnwrapWithPassphrase(
            TrustTransferPayloadKind.IdentityRecoveryBundle,
            encryptedRecoveryBundle.Span,
            passphrase,
            (inner, derivedKey) => store.UseRecoveryKeyBackupForAdmission(inner, derivedKey, prepared, derive, sign));

        var journal = store.StageRecoveredDomainAdmission(prepared, proof);
        store.ConfirmLongTermAdmission(journal);
        var updated = store.GetSnapshot();
        var confirmed = updated.Admissions!.Single(item => item.Instance == prepared.Instance && item.Confirmed);
        string? alias = updated.Peers.SingleOrDefault(p => p.Id == confirmed.RemotePeer)?.Alias;
        return ToGrantSnapshot(confirmed, domain, alias);
    }

    public LeaveDomainConfirmationReceipt PrepareLeaveOldDomainConfirmation(string expectedOldDomainId)
    {
        var store = RequireHealthyStore();
        var current = store.GetSnapshot();
        if (current.TrustDomain is not { } domain || !string.Equals(domain.Id, expectedOldDomainId, StringComparison.Ordinal))
            throw new InvalidOperationException("Expected old domain ID does not match the active trust domain.");
        var receipt = new LeaveDomainConfirmationReceipt(Guid.NewGuid(), domain.Id, current.Revision);
        lock (_gate)
        {
            if (_leaveConfirmations.Count >= 16) _leaveConfirmations.Clear();
            _leaveConfirmations[receipt.ConfirmationId] = receipt;
        }
        return receipt;
    }

    public TrustedDomainAnchorSnapshot LeaveOldDomainAndInitializeNewDomain(LeaveDomainConfirmationReceipt confirmation)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        var store = RequireHealthyStore();
        lock (_gate)
        {
            if (!_leaveConfirmations.Remove(confirmation.ConfirmationId, out var issued) || issued != confirmation)
                throw new InvalidOperationException("Explicit single-use local domain-exit confirmation is required.");
        }
        var current = store.GetSnapshot();
        if (current.Revision != confirmation.ExpectedLocalRevision)
            throw new InvalidOperationException("Local trust state changed after preparing domain-exit confirmation.");
        if (_protocolSessions().Any(s => s.Phase is ProtocolSessionPhase.Authenticated or ProtocolSessionPhase.Recovering))
            throw new InvalidOperationException("Close active protocol sessions before leaving the current trust domain.");
        var created = store.LeaveOldDomainAndInitializeNewDomain(confirmation.ExpectedOldDomainId);
        return ToAnchor(created, store.LocalMatchesDomainRoot());
    }

    public TrustTransferConsentReceipt AuthorizeCrossDeviceTransfer(SessionId sessionId, TrustTransferPayloadKind kind)
    {
        RequireHealthyStore();
        if (string.IsNullOrWhiteSpace(sessionId.Value))
            throw new ArgumentException("Valid authenticated session ID is required.", nameof(sessionId));
        var receipt = new TrustTransferConsentReceipt(
            Guid.NewGuid(),
            sessionId,
            kind,
            DateTimeOffset.UtcNow.AddMinutes(5));
        lock (_gate)
        {
            if (_transferConsents.Count >= 32) _transferConsents.Clear();
            _transferConsents[receipt.ConsentId] = receipt;
        }
        return receipt;
    }

    public async Task SendEncryptedBackupAsync(
        IChannelFactory channelFactory,
        TrustTransferConsentReceipt consent,
        ReadOnlyMemory<byte> encryptedEnvelope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channelFactory);
        ArgumentNullException.ThrowIfNull(consent);
        RequireHealthyStore();
        lock (_gate)
        {
            if (!_transferConsents.Remove(consent.ConsentId, out var issued) || issued != consent)
                throw new InvalidOperationException("Explicit single-use user transfer consent is required.");
        }
        if (DateTimeOffset.UtcNow >= consent.ExpiresAt)
            throw new InvalidOperationException("Cross-device backup transfer consent expired.");

        // Validate encrypted MTKP header + inner MTCB/MTRB container before opening any wire channel:
        // plaintext snapshots, passphrases and raw seeds never traverse CO17 channels.
        TrustPassphraseBackup.InspectEnvelopeHeader(consent.Kind, encryptedEnvelope.Span, out _);

        byte[] frame = new byte[5 + encryptedEnvelope.Length];
        frame[0] = (byte)(consent.Kind == TrustTransferPayloadKind.ConfigurationBackup ? 1 : 2);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1, 4), encryptedEnvelope.Length);
        encryptedEnvelope.Span.CopyTo(frame.AsSpan(5));

        var lease = await channelFactory.OpenAsync(TransferChannel, TransferCapability, ChannelFlowDirection.SendOnly, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (lease.SessionId != consent.SessionId)
                throw new InvalidOperationException("Channel factory session does not match consented transfer session.");
            await lease.SendAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<byte[]> ReceiveEncryptedBackupAsync(
        IChannelFactory channelFactory,
        TrustTransferPayloadKind expectedKind,
        bool userAcceptedReceive,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channelFactory);
        RequireHealthyStore();
        if (!userAcceptedReceive)
            throw new InvalidOperationException("Receiving a cross-device trust backup requires explicit local user consent.");

        var lease = await channelFactory.OpenAsync(TransferChannel, TransferCapability, ChannelFlowDirection.ReceiveOnly, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await foreach (var payload in lease.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                if (payload.Length < 5 || payload.Length > 5 + TrustPassphraseBackup.MaxEnvelopeBytes)
                    throw new InvalidDataException("Received backup transfer frame is outside bounded envelope limits.");
                byte expectedTag = (byte)(expectedKind == TrustTransferPayloadKind.ConfigurationBackup ? 1 : 2);
                if (payload.Span[0] != expectedTag)
                    throw new InvalidDataException("Received backup transfer payload kind does not match user expectation.");
                int declaredLength = BinaryPrimitives.ReadInt32LittleEndian(payload.Span.Slice(1, 4));
                if (declaredLength != payload.Length - 5)
                    throw new InvalidDataException("Received backup transfer frame length mismatch.");
                byte[] envelope = payload.Slice(5).ToArray();
                TrustPassphraseBackup.InspectEnvelopeHeader(expectedKind, envelope, out _);
                return envelope;
            }
            throw new InvalidDataException("Cross-device backup transfer channel closed before delivering an envelope.");
        }
        finally
        {
            await lease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private TrustDomainViewSnapshot BuildSnapshot()
    {
        var observed = BuildObservedCandidates();
        var active = BuildActiveSessions();

        if (_diagnosticCode is not null || _store is null)
        {
            return new TrustDomainViewSnapshot(
                Revision: 0,
                Health: TrustProfileHealthState.DiagnosticCorrupted,
                DiagnosticCode: _diagnosticCode ?? "STATE_UNAVAILABLE",
                LocalPeer: null,
                Domain: null,
                TrustedGrants: [],
                RememberedPeers: [],
                RevokedPeers: [],
                ActiveSessions: active,
                ObservedCandidates: observed,
                Recoverability: new TrustRecoverabilitySnapshot(
                    TrustRecoverabilityKind.Unavailable,
                    HasTrustDomain: false,
                    LocalIsDomainAdmin: false,
                    CanExportConfiguration: false,
                    HasActiveRecoveryAuthority: false,
                    ActiveRecoveryRevision: null,
                    CanRecoverExistingDomain: false,
                    AllCredentialsLostRequiresNewDomain: false),
                BackupReminder: new TrustBackupReminderSnapshot(TrustBackupReminderState.NotApplicable),
                PendingConfigurationReview: null);
        }

        NextCoreStateSnapshot state;
        bool isAdmin;
        TrustRecoverabilitySnapshot recoverability;
        TrustBackupReminderSnapshot reminder;
        try
        {
            state = _store.GetSnapshot();
            isAdmin = _store.LocalMatchesDomainRoot();
            recoverability = _store.GetTrustRecoverability();
            reminder = _store.GetBackupReminderSnapshot();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            return new TrustDomainViewSnapshot(
                Revision: 0,
                Health: TrustProfileHealthState.DiagnosticCorrupted,
                DiagnosticCode: "STATE_POISONED_OR_CLOSED",
                LocalPeer: null,
                Domain: null,
                TrustedGrants: [],
                RememberedPeers: [],
                RevokedPeers: [],
                ActiveSessions: active,
                ObservedCandidates: observed,
                Recoverability: new TrustRecoverabilitySnapshot(
                    TrustRecoverabilityKind.Unavailable,
                    HasTrustDomain: false,
                    LocalIsDomainAdmin: false,
                    CanExportConfiguration: false,
                    HasActiveRecoveryAuthority: false,
                    ActiveRecoveryRevision: null,
                    CanRecoverExistingDomain: false,
                    AllCredentialsLostRequiresNewDomain: false),
                BackupReminder: new TrustBackupReminderSnapshot(TrustBackupReminderState.NotApplicable),
                PendingConfigurationReview: null);
        }

        var aliases = state.Peers.ToDictionary(p => p.Id, p => p.Alias, StringComparer.Ordinal);
        var domainAnchor = state.TrustDomain is { } dom ? ToAnchor(dom, isAdmin) : null;
        var grants = (state.Admissions ?? [])
            .Where(a => a.Confirmed)
            .Select(a => ToGrantSnapshot(a, state.TrustDomain, aliases.GetValueOrDefault(a.RemotePeer)))
            .OrderBy(g => g.PeerId.Value, StringComparer.Ordinal)
            .ThenBy(g => g.GrantRevision)
            .ToArray();
        var remembered = state.Peers
            .Where(p => p.Policy == RememberedPeerPolicy.Remembered)
            .Select(p => PeerId.Parse(p.Id))
            .OrderBy(p => p.Value, StringComparer.Ordinal)
            .ToArray();
        var revoked = state.Peers
            .Where(p => p.Policy == RememberedPeerPolicy.Revoked)
            .Select(p => PeerId.Parse(p.Id))
            .OrderBy(p => p.Value, StringComparer.Ordinal)
            .ToArray();
        var health = state.TrustDomain is null && (state.Admissions is null || state.Admissions.Count == 0) && state.Peers.Count == 0
            ? TrustProfileHealthState.Uninitialized
            : TrustProfileHealthState.Healthy;

        return new TrustDomainViewSnapshot(
            Revision: state.Revision,
            Health: health,
            DiagnosticCode: null,
            LocalPeer: PeerId.Parse(state.LocalPeer),
            Domain: domainAnchor,
            TrustedGrants: Array.AsReadOnly(grants),
            RememberedPeers: Array.AsReadOnly(remembered),
            RevokedPeers: Array.AsReadOnly(revoked),
            ActiveSessions: active,
            ObservedCandidates: observed,
            Recoverability: recoverability,
            BackupReminder: reminder,
            PendingConfigurationReview: state.PendingTrustImport is { } pending ? ToPendingReview(pending) : null);
    }

    private IReadOnlyList<TrustObservedCandidateProjection> BuildObservedCandidates()
    {
        var directory = _peerDirectory();
        return Array.AsReadOnly(directory.Observations
            .Select(o => new TrustObservedCandidateProjection(o.Id, o.Provider, o.Endpoint, o.AdvertisedName, o.ClaimedPeer))
            .ToArray());
    }

    private IReadOnlyList<TrustActiveSessionProjection> BuildActiveSessions()
    {
        var protocol = _protocolSessions();
        var topology = _sessionTopology().Sessions.ToDictionary(s => s.Id, s => s.Businesses.Count);
        var active = protocol
            .Where(s => s.Phase is ProtocolSessionPhase.Authenticated or ProtocolSessionPhase.Recovering)
            .Select(s => new TrustActiveSessionProjection(
                s.Binding.SessionId,
                s.Binding.ExpectedPeer,
                IsAuthenticated: s.Phase == ProtocolSessionPhase.Authenticated,
                IsRecovering: s.Phase == ProtocolSessionPhase.Recovering,
                ActiveChannelCount: topology.GetValueOrDefault(s.Binding.SessionId, 0)))
            .OrderBy(s => s.SessionId.Value, StringComparer.Ordinal)
            .ToArray();
        return Array.AsReadOnly(active);
    }

    private static TrustImportDiffSnapshot BuildImportDiff(
        NextCoreStateSnapshot local,
        TrustConfigurationSnapshot candidate,
        TrustImportPreview preview,
        string? digest)
    {
        var disposition = preview.Disposition switch
        {
            TrustImportDisposition.ForeignDomain => TrustImportDispositionKind.ForeignDomain,
            TrustImportDisposition.StaleSource => TrustImportDispositionKind.StaleSource,
            TrustImportDisposition.PendingVerification => TrustImportDispositionKind.PendingReview,
            _ => TrustImportDispositionKind.ForeignDomain
        };
        var localRevoked = local.Peers.Where(p => p.Policy == RememberedPeerPolicy.Revoked).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var localConfirmedKeys = (local.Admissions ?? [])
            .Where(a => a.Confirmed)
            .GroupBy(a => a.RemotePeer, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last().PublicKey, StringComparer.Ordinal);

        var newlyObservedRevocations = candidate.RevokedPeers
            .Where(id => !localRevoked.Contains(id) && id != local.LocalPeer)
            .Order(StringComparer.Ordinal)
            .Select(PeerId.Parse)
            .ToArray();

        var conflicts = candidate.Peers
            .Where(p => localRevoked.Contains(p.PeerId) ||
                        (localConfirmedKeys.TryGetValue(p.PeerId, out string? existingKey) && !string.Equals(existingKey, p.PublicKey, StringComparison.Ordinal)))
            .Select(p => PeerId.Parse(p.PeerId))
            .Distinct()
            .OrderBy(p => p.Value, StringComparer.Ordinal)
            .ToArray();

        return new TrustImportDiffSnapshot(
            disposition,
            digest,
            PeerId.Parse(candidate.SourcePeer),
            candidate.SourceRevision,
            Array.AsReadOnly(preview.PendingPeers.Select(PeerId.Parse).ToArray()),
            Array.AsReadOnly(preview.BlockedRevokedPeers.Select(PeerId.Parse).ToArray()),
            Array.AsReadOnly(newlyObservedRevocations),
            Array.AsReadOnly(conflicts));
    }

    private static TrustedDomainAnchorSnapshot ToAnchor(StoredTrustDomain domain, bool localIsAdmin) =>
        new(domain.Id, PeerId.Parse(domain.AuthorityPeer), domain.PublicKey, domain.RootRevision, localIsAdmin);

    private static TrustedPeerGrantSnapshot ToGrantSnapshot(StoredAdmission admission, StoredTrustDomain? domain, string? alias)
    {
        string issuer = admission.IssuerPeer ?? domain?.AuthorityPeer ?? admission.LocalPeer;
        return new TrustedPeerGrantSnapshot(
            PeerId.Parse(admission.RemotePeer),
            admission.IdentityAlgorithm,
            admission.PublicKey,
            alias,
            PeerId.Parse(issuer),
            admission.GrantRevision,
            admission.PermissionDigest,
            IsDelegated: admission.IssuerPeer is not null,
            RecoveryRevision: admission.RecoveryRevision);
    }

    private static TrustPendingReviewSnapshot ToPendingReview(PendingTrustConfigurationImport pending) =>
        new(
            pending.BackupDigest,
            PeerId.Parse(pending.SourcePeer),
            pending.SourceRevision,
            Array.AsReadOnly(pending.PendingPeers.Select(PeerId.Parse).ToArray()));

    private static TrustConfigurationDocumentSnapshot ToDocumentSnapshot(TrustConfigurationSnapshot snapshot, bool localIsAdmin) =>
        new(
            snapshot.SchemaVersion,
            PeerId.Parse(snapshot.SourcePeer),
            snapshot.SourceRevision,
            ToAnchor(snapshot.Domain, localIsAdmin),
            Array.AsReadOnly(snapshot.Peers.Select(p => new TrustConfigurationPeerEntry(PeerId.Parse(p.PeerId), p.IdentityAlgorithm, p.PublicKey, p.Alias)).ToArray()),
            Array.AsReadOnly(snapshot.Grants.Select(g => new TrustConfigurationGrantEntry(PeerId.Parse(g.PeerId), PeerId.Parse(g.IssuerPeer), g.Revision, g.PermissionDigest)).ToArray()),
            Array.AsReadOnly(snapshot.RevokedPeers.Select(PeerId.Parse).ToArray()));

    private NextCoreStateStore? TryGetHealthyStore()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        return _diagnosticCode is null ? _store : null;
    }

    private NextCoreStateStore RequireHealthyStore()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_diagnosticCode is not null || _store is null)
            throw new InvalidOperationException($"Trust store is in diagnostic read-only state ({_diagnosticCode ?? "STATE_UNAVAILABLE"}); silent regeneration is forbidden.");
        return _store;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _stagedImports.Clear();
            _leaveConfirmations.Clear();
            _transferConsents.Clear();
        }
        if (_store is not null) _store.Changed -= NotifyExternalStateChanged;
        _updates.Close();
    }

    private sealed class ReadOnlyDirectoryView(TrustDomainService owner) : ITrustDomainDirectory
    {
        public TrustDomainViewSnapshot GetSnapshot() => owner.GetSnapshot();
        public TrustRecoverabilitySnapshot GetRecoverability() => owner.GetRecoverability();
    }

    private sealed class BorrowedRecoveryCommands(TrustDomainService owner) : ITrustRecoveryCommands
    {
        public TrustDomainViewSnapshot GetSnapshot() => owner.GetSnapshot();
        public IDisposable Subscribe(ITrustSnapshotObserver observer) => owner.Subscribe(observer);
        public TrustedDomainAnchorSnapshot InitializeFirstTrustDomain() => owner.InitializeFirstTrustDomain();
        public TrustBackupReminderSnapshot DismissBackupReminder() => owner.DismissBackupReminder();
        public TrustConfigurationDocumentSnapshot CaptureConfigurationSnapshot() => owner.CaptureConfigurationSnapshot();
        public byte[] ExportConfigurationBackup(TrustSecretPassphrase passphrase, int kdfIterations = TrustPassphraseBackup.DefaultKdfIterations) =>
            owner.ExportConfigurationBackup(passphrase, kdfIterations);
        public TrustConfigurationDocumentSnapshot VerifyConfigurationBackup(ReadOnlyMemory<byte> encryptedEnvelope, TrustSecretPassphrase passphrase) =>
            owner.VerifyConfigurationBackup(encryptedEnvelope, passphrase);
        public StagedTrustBackupReceipt StageConfigurationBackupImport(ReadOnlyMemory<byte> encryptedEnvelope, TrustSecretPassphrase passphrase) =>
            owner.StageConfigurationBackupImport(encryptedEnvelope, passphrase);
        public TrustPendingReviewSnapshot CommitConfigurationBackupImport(StagedTrustBackupReceipt staged) =>
            owner.CommitConfigurationBackupImport(staged);
        public ExportedIdentityRecoveryBundle RegisterOrRotateRecoveryBundle(TrustSecretPassphrase passphrase, int kdfIterations = TrustPassphraseBackup.DefaultKdfIterations) =>
            owner.RegisterOrRotateRecoveryBundle(passphrase, kdfIterations);
        public void RevokeRecoveryCredentials(long expectedRecoveryRevision) => owner.RevokeRecoveryCredentials(expectedRecoveryRevision);
        public TrustedPeerGrantSnapshot AuthorizeNewBoundKeyWithRecoveryBundle(
            ReadOnlyMemory<byte> encryptedRecoveryBundle, TrustSecretPassphrase passphrase, TrustPreparedRecoveryClaim newBoundDeviceClaim) =>
            owner.AuthorizeNewBoundKeyWithRecoveryBundle(encryptedRecoveryBundle, passphrase, newBoundDeviceClaim);
        public LeaveDomainConfirmationReceipt PrepareLeaveOldDomainConfirmation(string expectedOldDomainId) =>
            owner.PrepareLeaveOldDomainConfirmation(expectedOldDomainId);
        public TrustedDomainAnchorSnapshot LeaveOldDomainAndInitializeNewDomain(LeaveDomainConfirmationReceipt confirmation) =>
            owner.LeaveOldDomainAndInitializeNewDomain(confirmation);
        public TrustTransferConsentReceipt AuthorizeCrossDeviceTransfer(SessionId sessionId, TrustTransferPayloadKind kind) =>
            owner.AuthorizeCrossDeviceTransfer(sessionId, kind);
        public Task SendEncryptedBackupAsync(
            IChannelFactory channelFactory, TrustTransferConsentReceipt consent, ReadOnlyMemory<byte> encryptedEnvelope, CancellationToken cancellationToken) =>
            owner.SendEncryptedBackupAsync(channelFactory, consent, encryptedEnvelope, cancellationToken);
        public Task<byte[]> ReceiveEncryptedBackupAsync(
            IChannelFactory channelFactory, TrustTransferPayloadKind expectedKind, bool userAcceptedReceive, CancellationToken cancellationToken) =>
            owner.ReceiveEncryptedBackupAsync(channelFactory, expectedKind, userAcceptedReceive, cancellationToken);
    }
}
