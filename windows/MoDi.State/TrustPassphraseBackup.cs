using System.Buffers.Binary;
using System.Security.Cryptography;
using MoDi.App.Contracts.Trust;

namespace MoDi.State;

/// <summary>User passphrase-hardened outer KDF/context envelope wrapping authenticated MTCB/MTRB payloads.
/// Enforces bounded PBKDF2-HMAC-SHA256 iterations and header-bound HKDF domain separation; never logs passphrases.</summary>
internal static class TrustPassphraseBackup
{
    internal const int MinKdfIterations = 100_000;
    internal const int DefaultKdfIterations = 210_000;
    internal const int MaxKdfIterations = 600_000;
    private const int OuterHeaderBytes = 43; // 4 magic + 1 ver + 1 kind + 1 kdfId + 4 iterations + 32 salt
    private const int SaltBytes = 32;
    private const byte EnvelopeVersion = 1;
    private const byte KdfPbkdf2Sha256 = 1;
    internal const int MaxEnvelopeBytes = OuterHeaderBytes + TrustBackupEnvelope.MaxFileBytes;
    private static readonly byte[] Magic = "MTKP"u8.ToArray();

    internal static byte[] WrapWithPassphrase(
        TrustTransferPayloadKind kind,
        TrustSecretPassphrase passphrase,
        int iterations,
        Func<byte[], byte[]> sealInnerWithDerivedKey)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        ArgumentNullException.ThrowIfNull(sealInnerWithDerivedKey);
        ValidateIterations(iterations);

        Span<byte> outerHeader = stackalloc byte[OuterHeaderBytes];
        Magic.CopyTo(outerHeader);
        outerHeader[4] = EnvelopeVersion;
        outerHeader[5] = EncodeKind(kind);
        outerHeader[6] = KdfPbkdf2Sha256;
        BinaryPrimitives.WriteInt32LittleEndian(outerHeader[7..11], iterations);
        RandomNumberGenerator.Fill(outerHeader.Slice(11, SaltBytes));

        byte[] derivedKey = DeriveEnvelopeKey(passphrase, outerHeader, iterations);
        try
        {
            byte[] inner = sealInnerWithDerivedKey(derivedKey);
            byte[] result = new byte[OuterHeaderBytes + inner.Length];
            outerHeader.CopyTo(result);
            inner.CopyTo(result.AsSpan(OuterHeaderBytes));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    internal static T UnwrapWithPassphrase<T>(
        TrustTransferPayloadKind expectedKind,
        ReadOnlySpan<byte> envelope,
        TrustSecretPassphrase passphrase,
        Func<byte[], byte[], T> openInnerWithDerivedKey)
    {
        ArgumentNullException.ThrowIfNull(passphrase);
        ArgumentNullException.ThrowIfNull(openInnerWithDerivedKey);
        InspectEnvelopeHeader(expectedKind, envelope, out int iterations);
        var outerHeader = envelope[..OuterHeaderBytes];
        byte[] inner = envelope[OuterHeaderBytes..].ToArray();
        byte[] derivedKey = DeriveEnvelopeKey(passphrase, outerHeader, iterations);
        try
        {
            return openInnerWithDerivedKey(inner, derivedKey);
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("Backup passphrase or integrity verification failed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    internal static void InspectEnvelopeHeader(TrustTransferPayloadKind expectedKind, ReadOnlySpan<byte> envelope, out int iterations)
    {
        if (envelope.Length <= OuterHeaderBytes + 64 || envelope.Length > MaxEnvelopeBytes ||
            !envelope[..4].SequenceEqual(Magic) || envelope[4] != EnvelopeVersion || envelope[6] != KdfPbkdf2Sha256)
            throw new InvalidDataException("Unsupported passphrase backup envelope format.");
        if (envelope[5] != EncodeKind(expectedKind))
            throw new InvalidDataException("Passphrase backup payload kind mismatch.");
        iterations = BinaryPrimitives.ReadInt32LittleEndian(envelope.Slice(7, 4));
        ValidateIterations(iterations);
        var salt = envelope.Slice(11, SaltBytes);
        if (salt.IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid passphrase backup KDF salt.");
        var innerMagic = envelope.Slice(OuterHeaderBytes, 4);
        var expectedInner = expectedKind == TrustTransferPayloadKind.ConfigurationBackup ? "MTCB"u8 : "MTRB"u8;
        if (!innerMagic.SequenceEqual(expectedInner))
            throw new InvalidDataException("Inner backup container kind does not match outer envelope.");
    }

    private static void ValidateIterations(int iterations)
    {
        if (iterations is < MinKdfIterations or > MaxKdfIterations)
            throw new InvalidDataException("Backup KDF iteration count is outside the approved safety budget.");
    }

    private static byte EncodeKind(TrustTransferPayloadKind kind) => kind switch
    {
        TrustTransferPayloadKind.ConfigurationBackup => (byte)TrustBackupKind.Configuration,
        TrustTransferPayloadKind.IdentityRecoveryBundle => (byte)TrustBackupKind.Recovery,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static byte[] DeriveEnvelopeKey(TrustSecretPassphrase passphrase, ReadOnlySpan<byte> outerHeader, int iterations)
    {
        byte[] headerCopy = outerHeader.ToArray();
        byte[] stretched = new byte[32];
        byte[] output = new byte[32];
        try
        {
            passphrase.UseUtf8Bytes(utf8 =>
            {
                Rfc2898DeriveBytes.Pbkdf2(
                    utf8,
                    headerCopy.AsSpan(11, SaltBytes),
                    stretched,
                    iterations,
                    HashAlgorithmName.SHA256);
                return 0;
            });
            Span<byte> info = stackalloc byte[35 + OuterHeaderBytes];
            "MoDi/NextCore2/passphrase-backup/v1"u8.CopyTo(info);
            headerCopy.CopyTo(info[35..]);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, stretched, output, headerCopy.AsSpan(11, SaltBytes), info);
            if (output.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                throw new CryptographicException("Derived backup key failed non-zero check.");
            return output;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(output);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stretched);
        }
    }
}
