using System.Security.Cryptography;
using System.Text;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Trust;

/// <summary>Redacted passphrase container. Never exposes a raw String property or logs secret characters.</summary>
public sealed class TrustSecretPassphrase : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly object _gate = new();
    private byte[]? _utf8Bytes;

    private TrustSecretPassphrase(byte[] normalizedUtf8) => _utf8Bytes = normalizedUtf8;

    public static TrustSecretPassphrase FromChars(ReadOnlySpan<char> passphrase)
    {
        if (passphrase.IsEmpty) throw new ArgumentException("Passphrase meets neither minimum length nor non-empty policy.");
        bool hasNonWhitespace = false;
        for (int i = 0; i < passphrase.Length; i++)
        {
            if (!char.IsWhiteSpace(passphrase[i])) { hasNonWhitespace = true; break; }
        }
        if (!hasNonWhitespace) throw new ArgumentException("Passphrase cannot be whitespace only.");
        char[] tempChars = passphrase.ToArray();
        try
        {
            string normalized = new string(tempChars).Normalize(NormalizationForm.FormC);
            byte[] utf8 = StrictUtf8.GetBytes(normalized);
            if (utf8.Length is < 8 or > 512)
            {
                CryptographicOperations.ZeroMemory(utf8);
                throw new ArgumentException("Passphrase UTF-8 byte length must be between 8 and 512 bytes.");
            }
            return new TrustSecretPassphrase(utf8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(tempChars.AsSpan()));
        }
    }

    public static TrustSecretPassphrase FromUtf8(ReadOnlySpan<byte> utf8Passphrase)
    {
        if (utf8Passphrase.IsEmpty) throw new ArgumentException("Passphrase cannot be empty.");
        string decoded = StrictUtf8.GetString(utf8Passphrase);
        return FromChars(decoded.AsSpan());
    }

    public T UseUtf8Bytes<T>(Func<ReadOnlySpan<byte>, T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            var bytes = _utf8Bytes ?? throw new ObjectDisposedException(nameof(TrustSecretPassphrase));
            return operation(bytes);
        }
    }

    public override string ToString() => "[REDACTED]";

    public void Dispose()
    {
        lock (_gate)
        {
            if (_utf8Bytes is { } bytes)
            {
                CryptographicOperations.ZeroMemory(bytes);
                _utf8Bytes = null;
            }
        }
    }
}

public sealed record TrustConfigurationPeerEntry(
    PeerId PeerId,
    int IdentityAlgorithm,
    string PublicKeyHex,
    string? Alias);

public sealed record TrustConfigurationGrantEntry(
    PeerId PeerId,
    PeerId IssuerPeer,
    long Revision,
    string PermissionDigest);

/// <summary>Portable configuration snapshot. Contains no private keys, temporary 24h grants or traffic keys;
/// importing it never grants domain admin authority.</summary>
public sealed record TrustConfigurationDocumentSnapshot(
    int SchemaVersion,
    PeerId SourcePeer,
    long SourceRevision,
    TrustedDomainAnchorSnapshot Domain,
    IReadOnlyList<TrustConfigurationPeerEntry> Peers,
    IReadOnlyList<TrustConfigurationGrantEntry> Grants,
    IReadOnlyList<PeerId> RevokedPeers);

/// <summary>Public metadata for an encrypted identity recovery bundle; never contains recovery seed bytes.</summary>
public sealed record IdentityRecoveryBundleDescriptor(
    string DomainId,
    long RootRevision,
    long RecoveryRevision,
    string RecoveryPublicKeyHex,
    string EnvelopeSha256);

public sealed record ExportedIdentityRecoveryBundle(
    IdentityRecoveryBundleDescriptor Descriptor,
    ReadOnlyMemory<byte> EncryptedEnvelope);

/// <summary>Diff and conflict inspection result before atomic commit. Known local revocations are preserved.</summary>
public sealed record TrustImportDiffSnapshot(
    TrustImportDispositionKind Disposition,
    string? BackupDigest,
    PeerId SourcePeer,
    long SourceRevision,
    IReadOnlyList<PeerId> PendingReviewPeers,
    IReadOnlyList<PeerId> PreservedLocalRevocations,
    IReadOnlyList<PeerId> NewlyObservedRevocations,
    IReadOnlyList<PeerId> ConflictingPeers);

public sealed record StagedTrustBackupReceipt(
    Guid StageId,
    long ExpectedLocalRevision,
    TrustImportDiffSnapshot Diff);

public sealed record TrustPreparedRecoveryClaim(
    string InstanceHex,
    string LogicalSessionHex,
    PeerId LocalPeer,
    PeerId RemotePeer,
    int IdentityAlgorithm,
    string NewBoundPublicKeyHex,
    string BindingDigestHex,
    string MechanismDigestHex,
    string AuthorizationHex,
    long GrantRevision,
    string GrantDeadlineHex,
    string PermissionDigestHex);

public sealed record LeaveDomainConfirmationReceipt(
    Guid ConfirmationId,
    string ExpectedOldDomainId,
    long ExpectedLocalRevision);

public sealed record TrustTransferConsentReceipt(
    Guid ConsentId,
    SessionId SessionId,
    TrustTransferPayloadKind Kind,
    DateTimeOffset ExpiresAt);

/// <summary>Protected host/trusted-UI trust and recovery commands. Denied to ordinary plugin service publication/acquisition.</summary>
public interface ITrustRecoveryCommands : IHostControl
{
    TrustDomainViewSnapshot GetSnapshot();
    IDisposable Subscribe(ITrustSnapshotObserver observer);
    TrustedDomainAnchorSnapshot InitializeFirstTrustDomain();
    TrustBackupReminderSnapshot DismissBackupReminder();
    TrustConfigurationDocumentSnapshot CaptureConfigurationSnapshot();
    byte[] ExportConfigurationBackup(TrustSecretPassphrase passphrase, int kdfIterations = 210_000);
    TrustConfigurationDocumentSnapshot VerifyConfigurationBackup(ReadOnlyMemory<byte> encryptedEnvelope, TrustSecretPassphrase passphrase);
    StagedTrustBackupReceipt StageConfigurationBackupImport(ReadOnlyMemory<byte> encryptedEnvelope, TrustSecretPassphrase passphrase);
    TrustPendingReviewSnapshot CommitConfigurationBackupImport(StagedTrustBackupReceipt staged);
    ExportedIdentityRecoveryBundle RegisterOrRotateRecoveryBundle(TrustSecretPassphrase passphrase, int kdfIterations = 210_000);
    void RevokeRecoveryCredentials(long expectedRecoveryRevision);
    TrustedPeerGrantSnapshot AuthorizeNewBoundKeyWithRecoveryBundle(
        ReadOnlyMemory<byte> encryptedRecoveryBundle,
        TrustSecretPassphrase passphrase,
        TrustPreparedRecoveryClaim newBoundDeviceClaim);
    LeaveDomainConfirmationReceipt PrepareLeaveOldDomainConfirmation(string expectedOldDomainId);
    TrustedDomainAnchorSnapshot LeaveOldDomainAndInitializeNewDomain(LeaveDomainConfirmationReceipt confirmation);
    TrustTransferConsentReceipt AuthorizeCrossDeviceTransfer(SessionId sessionId, TrustTransferPayloadKind kind);
    Task SendEncryptedBackupAsync(
        IChannelFactory channelFactory,
        TrustTransferConsentReceipt consent,
        ReadOnlyMemory<byte> encryptedEnvelope,
        CancellationToken cancellationToken);
    Task<byte[]> ReceiveEncryptedBackupAsync(
        IChannelFactory channelFactory,
        TrustTransferPayloadKind expectedKind,
        bool userAcceptedReceive,
        CancellationToken cancellationToken);
}
