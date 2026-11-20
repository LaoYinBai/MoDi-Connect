using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MoDi.State;

/// <summary>Portable recovery credential. The enrolled device and domain signing keys stay in their protected stores.</summary>
internal static class TrustRecoveryBackup
{
    private const int KeyBytes = 32, SeedOffset = 42, PayloadBytes = SeedOffset + KeyBytes;
    private const int FileBytes = TrustBackupEnvelope.MaxFileBytes - TrustBackupEnvelope.MaxPayload + PayloadBytes;

    internal static byte[] Seal(StoredTrustDomain domain, StoredRecoveryAuthority recovery, ReadOnlySpan<byte> backupKey,
        ReadOnlySpan<byte> recoverySeed, Func<byte[], byte[]> derivePublicKey, Func<byte[], byte[]> signRoot)
    {
        if (recoverySeed.Length != KeyBytes || recoverySeed.SequenceEqual(backupKey))
            throw new ArgumentException("A separate 32-byte recovery credential is required", nameof(recoverySeed));
        byte[] seed = recoverySeed.ToArray();
        Span<byte> payload = stackalloc byte[PayloadBytes];
        try
        {
            byte[] publicKey = Convert.FromHexString(recovery.PublicKey!);
            RequireRegisteredSeed(seed, publicKey, derivePublicKey);
            BinaryPrimitives.WriteUInt16LittleEndian(payload, 1);
            BinaryPrimitives.WriteInt64LittleEndian(payload[2..], recovery.Revision);
            publicKey.CopyTo(payload[10..]);
            seed.CopyTo(payload[SeedOffset..]);
            return TrustBackupEnvelope.Seal(TrustBackupKind.Recovery, domain, payload, backupKey, signRoot);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    internal static byte[] SignAdmission(StoredTrustDomain domain, StoredRecoveryAuthority recovery, ReadOnlySpan<byte> file,
        ReadOnlySpan<byte> backupKey, byte[] message, Func<byte[], byte[], byte[], bool> verify,
        Func<byte[], byte[]> derivePublicKey, Func<byte[], ReadOnlyMemory<byte>, byte[]> signRecovery)
    {
        if (file.Length != FileBytes) throw new InvalidDataException("Invalid identity recovery backup size");
        byte[] publicKey = Convert.FromHexString(recovery.PublicKey!);
        return TrustBackupEnvelope.Open(TrustBackupKind.Recovery, file, backupKey, domain, verify, (content, length) =>
        {
            var payload = content.AsSpan(TrustBackupEnvelope.SignedHeaderBytes, length);
            if (payload.Length != PayloadBytes || BinaryPrimitives.ReadUInt16LittleEndian(payload) != 1 ||
                BinaryPrimitives.ReadInt64LittleEndian(payload[2..]) != recovery.Revision ||
                !payload.Slice(10, KeyBytes).SequenceEqual(publicKey))
                throw new InvalidDataException("Identity recovery backup belongs to another credential generation");
            byte[] seed = payload[SeedOffset..].ToArray();
            try
            {
                RequireRegisteredSeed(seed, publicKey, derivePublicKey);
                byte[] proof = signRecovery(seed, message);
                if (proof.Length != 64 || !verify(publicKey, message, proof))
                    throw new CryptographicException("Identity recovery signing failed");
                return proof;
            }
            finally { CryptographicOperations.ZeroMemory(seed); }
        });
    }

    private static void RequireRegisteredSeed(byte[] seed, byte[] publicKey, Func<byte[], byte[]> derive)
    {
        if (!derive(seed).AsSpan().SequenceEqual(publicKey))
            throw new InvalidOperationException("Recovery credential does not match its current registration");
    }
}
