using System.Security.Cryptography;
using System.Text;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.App.Contracts.Peers;

public enum PairingEntryKind
{
    QrInvitation,
    SasConfirmation,
    PakeCode,
    AuthorizedRecovery,
}

/// <summary>Redacted PAKE device/pairing code container. Never exposes a raw String property or logs secret characters.</summary>
public sealed class PakeSecretCode : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly object _gate = new();
    private byte[]? _bytes;

    private PakeSecretCode(byte[] secretBytes) => _bytes = secretBytes;

    public static PakeSecretCode FromChars(ReadOnlySpan<char> code)
    {
        if (code.IsEmpty) throw new ArgumentException("PAKE code cannot be empty.", nameof(code));
        bool hasNonWhitespace = false;
        for (int i = 0; i < code.Length; i++)
        {
            if (!char.IsWhiteSpace(code[i])) { hasNonWhitespace = true; break; }
        }
        if (!hasNonWhitespace) throw new ArgumentException("PAKE code cannot be whitespace only.", nameof(code));
        char[] tempChars = code.ToArray();
        try
        {
            string normalized = new string(tempChars).Normalize(NormalizationForm.FormC);
            byte[] utf8 = StrictUtf8.GetBytes(normalized);
            if (utf8.Length is < 1 or > 512)
            {
                CryptographicOperations.ZeroMemory(utf8);
                throw new ArgumentException("PAKE code UTF-8 byte length must be between 1 and 512 bytes.", nameof(code));
            }
            return new PakeSecretCode(utf8);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(tempChars.AsSpan()));
        }
    }

    public static PakeSecretCode FromBytes(ReadOnlySpan<byte> codeBytes)
    {
        if (codeBytes.Length is < 1 or > 512)
            throw new ArgumentException("PAKE code byte length must be between 1 and 512 bytes.", nameof(codeBytes));
        return new PakeSecretCode(codeBytes.ToArray());
    }

    public T UseBytes<T>(Func<ReadOnlySpan<byte>, T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            var bytes = _bytes ?? throw new ObjectDisposedException(nameof(PakeSecretCode));
            return operation(bytes);
        }
    }

    public override string ToString() => "[REDACTED]";

    public void Dispose()
    {
        lock (_gate)
        {
            if (_bytes is { } bytes)
            {
                CryptographicOperations.ZeroMemory(bytes);
                _bytes = null;
            }
        }
    }
}

/// <summary>Redacted 97-byte PAKE verifier record container. Never exposes raw verifier material in logs or strings.</summary>
public sealed class PakeVerifierSecret : IDisposable
{
    public const int VerifierRecordBytes = 97;
    private readonly object _gate = new();
    private byte[]? _record;

    private PakeVerifierSecret(byte[] record) => _record = record;

    public static PakeVerifierSecret FromRecordBytes(ReadOnlySpan<byte> verifierRecord)
    {
        if (verifierRecord.Length != VerifierRecordBytes || verifierRecord.IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("PAKE verifier record must be exactly 97 non-zero bytes.", nameof(verifierRecord));
        return new PakeVerifierSecret(verifierRecord.ToArray());
    }

    public T UseRecordBytes<T>(Func<ReadOnlySpan<byte>, T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            var record = _record ?? throw new ObjectDisposedException(nameof(PakeVerifierSecret));
            return operation(record);
        }
    }

    public override string ToString() => "[REDACTED]";

    public void Dispose()
    {
        lock (_gate)
        {
            if (_record is { } record)
            {
                CryptographicOperations.ZeroMemory(record);
                _record = null;
            }
        }
    }
}

public sealed record SasConfirmationPromptSnapshot(
    Guid PromptId,
    PeerId VerifiedPeer,
    string VerificationDigits,
    int FirstGroup,
    int SecondGroup,
    int ThirdGroup,
    ProtocolAuthorizationMode AuthorizationMode,
    bool Incoming,
    bool LocalConfirmed);

public sealed record PakeVerificationWindowSnapshot(
    string RegistrationId,
    string WindowId,
    ProtocolAuthorizationMode AllowedMode,
    long ExpiresUnixSeconds,
    int MaxAttempts);

public sealed record TemporaryPeerAuthorizationSnapshot(
    PeerId PeerId,
    SessionId LogicalSessionId,
    bool IsActive,
    bool ReconnectWindowStarted,
    long? DeadlineMonotonicUs,
    long? RemainingMicroseconds);

public sealed record SessionAuthorizationProjectionSnapshot(
    SessionId SessionId,
    PeerId PeerId,
    ProtocolSessionPhase Phase,
    ProtocolAuthorizationMode? AuthorizationMode,
    long? TemporaryDeadlineMonotonicUs,
    IReadOnlyList<ProtocolVerifiedPathSnapshot> ActivePaths);

public sealed record PairingAdmissionSnapshot(
    ProtocolAuthorizationMode SelectedMode,
    IReadOnlyList<SasConfirmationPromptSnapshot> PendingSasPrompts,
    IReadOnlyList<PakeVerificationWindowSnapshot> ActivePakeWindows,
    IReadOnlyList<TemporaryPeerAuthorizationSnapshot> TemporaryAuthorizations,
    IReadOnlyList<SessionAuthorizationProjectionSnapshot> SessionAuthorizations);

/// <summary>Public UI/consumer commands for three-entry pairing (QR / SAS / PAKE), LongTerm vs fixed-24h Temporary
/// authorization mode selection, and authenticated multi-Path attachment/correlation.</summary>
public interface IPairingAdmissionCommands : IHostControl
{
    PairingAdmissionSnapshot GetSnapshot();
    void SetSelectedMode(ProtocolAuthorizationMode mode);
    Task<IPeerInvitationLease> CreateInvitationWithModeAsync(IReadOnlyList<TransportProviderId> providers,
        ProtocolAuthorizationMode mode, CancellationToken cancellationToken);
    Task<ProtocolSessionSnapshot> ConnectSasObservationAsync(Guid observation, ProtocolAuthorizationMode mode,
        CancellationToken cancellationToken);
    Task<bool> ConfirmSasAsync(Guid promptId, CancellationToken cancellationToken);
    Task<bool> RejectSasAsync(Guid promptId, CancellationToken cancellationToken);
    void ProvisionPakeVerifier(ReadOnlyMemory<byte> parameters, PakeVerifierSecret verifierRecord);
    PakeVerificationWindowSnapshot OpenPakeWindow(string registrationId, ProtocolAuthorizationMode allowedMode,
        int durationSeconds, int maxAttempts);
    Task<ProtocolSessionSnapshot> ConnectPakeObservationAsync(Guid observation, ReadOnlyMemory<byte> parameters,
        PakeSecretCode code, ProtocolAuthorizationMode mode, CancellationToken cancellationToken);
    Task<ProtocolVerifiedPathSnapshot> AttachSessionPathAsync(SessionId session, Guid observation,
        CancellationToken cancellationToken);
    Task<ProtocolVerifiedPathSnapshot> AcceptSessionPathAsync(SessionId session, TransportProviderId provider,
        CancellationToken cancellationToken);
    Task<bool> DetachSessionPathAsync(SessionId session, ConnectionId connectionId,
        CancellationToken cancellationToken);
    Task<bool> DisconnectSessionAsync(SessionId session, CancellationToken cancellationToken = default);
}
