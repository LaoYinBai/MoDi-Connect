using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MoDi.State;

internal enum TrustBackupKind : byte { Configuration = 1, Recovery = 2 }

/// <summary>Purpose-separated encrypted and signed portable trust objects.</summary>
internal static class TrustBackupEnvelope
{
    private const int HeaderBytes = 54, SaltBytes = 32, NonceBytes = 12, TagBytes = 16;
    internal const int MaxPayload = 131072, SignedHeaderBytes = 135;
    private const int SignatureBytes = 64;
    private const int MaxSignedBytes = SignedHeaderBytes + MaxPayload + 2 + SignatureBytes;
    internal const int MaxFileBytes = HeaderBytes + MaxSignedBytes + TagBytes;

    internal static byte[] Seal(TrustBackupKind kind, StoredTrustDomain domain, ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> backupKey, Func<byte[], byte[]> sign)
    {
        CheckKey(backupKey);
        if (payload.Length > MaxPayload) throw new InvalidDataException("Trust backup exceeds its payload budget");
        byte[] signed = new byte[SignedHeaderBytes + payload.Length + 2 + SignatureBytes];
        Span<byte> derived = stackalloc byte[32];
        try
        {
            var header = signed.AsSpan(0, SignedHeaderBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(header, 1);
            RandomNumberGenerator.Fill(header.Slice(2, 16));
            header[18] = (byte)kind;
            Convert.FromHexString(domain.Id).CopyTo(header[19..]);
            BinaryPrimitives.WriteInt64LittleEndian(header[51..], domain.RootRevision);
            BinaryPrimitives.WriteUInt16LittleEndian(header[59..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header[61..], 32);
            Convert.FromHexString(domain.PublicKey).CopyTo(header[63..]);
            BinaryPrimitives.WriteInt32LittleEndian(header[95..], payload.Length);
            SHA256.HashData(payload, header.Slice(99, 32));
            BinaryPrimitives.WriteInt32LittleEndian(header[131..], payload.Length);
            payload.CopyTo(signed.AsSpan(SignedHeaderBytes));
            byte[] signature = sign(SignatureMessage(header));
            if (signature.Length != SignatureBytes) throw new CryptographicException("Invalid trust backup signature size");
            BinaryPrimitives.WriteUInt16LittleEndian(signed.AsSpan(SignedHeaderBytes + payload.Length), SignatureBytes);
            signature.CopyTo(signed, SignedHeaderBytes + payload.Length + 2);

            byte[] file = new byte[HeaderBytes + signed.Length + TagBytes];
            var fileHeader = file.AsSpan(0, HeaderBytes);
            Magic(kind).CopyTo(fileHeader);
            fileHeader[4] = 1;
            fileHeader[5] = 1;
            RandomNumberGenerator.Fill(fileHeader.Slice(6, SaltBytes + NonceBytes));
            BinaryPrimitives.WriteInt32LittleEndian(fileHeader[50..], signed.Length);
            Derive(kind, backupKey, fileHeader.Slice(6, SaltBytes), derived);
            using var aes = new AesGcm(derived, TagBytes);
            aes.Encrypt(fileHeader.Slice(38, NonceBytes), signed, file.AsSpan(HeaderBytes, signed.Length), file.AsSpan(file.Length - TagBytes), fileHeader);
            return file;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(signed);
        }
    }

    internal static T Open<T>(TrustBackupKind kind, ReadOnlySpan<byte> file, ReadOnlySpan<byte> backupKey,
        StoredTrustDomain pinnedDomain, Func<byte[], byte[], byte[], bool> verify, Func<byte[], int, T> decode)
    {
        CheckKey(backupKey);
        if (file.Length < HeaderBytes + SignedHeaderBytes + 2 + SignatureBytes + TagBytes ||
            file.Length > MaxFileBytes || !file[..4].SequenceEqual(Magic(kind)) || file[4] != 1 || file[5] != 1)
            throw new InvalidDataException("Unsupported trust backup purpose or format");
        int length = BinaryPrimitives.ReadInt32LittleEndian(file[50..]);
        if (length != file.Length - HeaderBytes - TagBytes) throw new InvalidDataException("Trust backup length mismatch");
        byte[] signed = new byte[length];
        Span<byte> derived = stackalloc byte[32];
        try
        {
            Derive(kind, backupKey, file.Slice(6, SaltBytes), derived);
            using var aes = new AesGcm(derived, TagBytes);
            aes.Decrypt(file.Slice(38, NonceBytes), file.Slice(HeaderBytes, length), file[^TagBytes..], signed, file[..HeaderBytes]);
            var header = signed.AsSpan(0, SignedHeaderBytes);
            byte[] publicKey = Convert.FromHexString(pinnedDomain.PublicKey);
            int payloadBytes = BinaryPrimitives.ReadInt32LittleEndian(header[95..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(header) != 1 || header.Slice(2, 16).IndexOfAnyExcept((byte)0) < 0 || header[18] != (byte)kind ||
                !header.Slice(19, 32).SequenceEqual(Convert.FromHexString(pinnedDomain.Id)) ||
                BinaryPrimitives.ReadInt64LittleEndian(header[51..]) != pinnedDomain.RootRevision ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[59..]) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(header[61..]) != 32 ||
                !header.Slice(63, 32).SequenceEqual(publicKey) || payloadBytes != length - SignedHeaderBytes - 2 - SignatureBytes ||
                BinaryPrimitives.ReadInt32LittleEndian(header[131..]) != payloadBytes ||
                BinaryPrimitives.ReadUInt16LittleEndian(signed.AsSpan(length - SignatureBytes - 2)) != SignatureBytes)
                throw new InvalidDataException("Trust backup authority, kind or length mismatch");
            var payload = signed.AsSpan(SignedHeaderBytes, payloadBytes);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), header.Slice(99, 32)) ||
                !verify(publicKey, SignatureMessage(header), signed.AsSpan(length - SignatureBytes).ToArray()))
                throw new InvalidDataException("Trust backup signature or digest verification failed");
            return decode(signed, payloadBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(signed);
        }
    }

    private static void CheckKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32 || key.IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("A 32-byte backup key is required", nameof(key));
    }

    private static ReadOnlySpan<byte> Magic(TrustBackupKind kind) =>
        kind == TrustBackupKind.Configuration ? "MTCB"u8 : "MTRB"u8;

    private static void Derive(TrustBackupKind kind, ReadOnlySpan<byte> backupKey, ReadOnlySpan<byte> salt, Span<byte> output)
    {
        var label = kind == TrustBackupKind.Configuration
            ? "MoDi/NextCore2/trust-backup/configuration/1"u8 : "MoDi/NextCore2/trust-backup/identity-recovery/1"u8;
        HKDF.DeriveKey(HashAlgorithmName.SHA256, backupKey, output, salt, label);
    }

    private static byte[] SignatureMessage(ReadOnlySpan<byte> header)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        WriteField(writer, "MoDi/NextCore2/trust-transfer/1"u8);
        WriteField(writer, header[..2]); WriteField(writer, header.Slice(2, 16)); WriteField(writer, header.Slice(18, 1));
        WriteField(writer, header.Slice(19, 32)); WriteField(writer, header.Slice(51, 8)); WriteField(writer, header.Slice(59, 2));
        WriteField(writer, header.Slice(63, 32)); WriteField(writer, header.Slice(95, 4)); WriteField(writer, header.Slice(99, 32));
        return buffer.ToArray();
    }

    private static void WriteField(BinaryWriter writer, ReadOnlySpan<byte> value)
    {
        writer.Write(value.Length);
        writer.Write(value);
    }
}
