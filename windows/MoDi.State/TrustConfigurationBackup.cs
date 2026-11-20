using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MoDi.State;

/// <summary>Authenticated configuration-only files. Live grants and private keys are outside this format.</summary>
internal static class TrustConfigurationBackup
{
    private const int HeaderBytes = 54, SaltBytes = 32, NonceBytes = 12, TagBytes = 16;
    private const int MaxPayload = 131072, SignedHeaderBytes = 135, SignatureBytes = 64;
    private const int MaxSignedBytes = SignedHeaderBytes + MaxPayload + 2 + SignatureBytes;
    internal const int MaxFileBytes = HeaderBytes + MaxSignedBytes + TagBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Seal(TrustConfigurationSnapshot snapshot, ReadOnlySpan<byte> backupKey, Func<byte[], byte[]> sign)
    {
        CheckKey(backupKey);
        byte[] payload = EncodePayload(snapshot);
        byte[] signed = new byte[SignedHeaderBytes + payload.Length + 2 + SignatureBytes];
        Span<byte> derived = stackalloc byte[32];
        try
        {
            var header = signed.AsSpan(0, SignedHeaderBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(header, 1);
            RandomNumberGenerator.Fill(header.Slice(2, 16));
            header[18] = 1;
            Convert.FromHexString(snapshot.Domain.Id).CopyTo(header[19..]);
            BinaryPrimitives.WriteInt64LittleEndian(header[51..], snapshot.Domain.RootRevision);
            BinaryPrimitives.WriteUInt16LittleEndian(header[59..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header[61..], 32);
            Convert.FromHexString(snapshot.Domain.PublicKey).CopyTo(header[63..]);
            BinaryPrimitives.WriteInt32LittleEndian(header[95..], payload.Length);
            SHA256.HashData(payload, header.Slice(99, 32));
            BinaryPrimitives.WriteInt32LittleEndian(header[131..], payload.Length);
            payload.CopyTo(signed, SignedHeaderBytes);
            byte[] signature = sign(SignatureMessage(header));
            if (signature.Length != SignatureBytes) throw new CryptographicException("Invalid trust backup signature size");
            BinaryPrimitives.WriteUInt16LittleEndian(signed.AsSpan(SignedHeaderBytes + payload.Length), SignatureBytes);
            signature.CopyTo(signed, SignedHeaderBytes + payload.Length + 2);

            byte[] file = new byte[HeaderBytes + signed.Length + TagBytes];
            var fileHeader = file.AsSpan(0, HeaderBytes);
            "MTCB"u8.CopyTo(fileHeader);
            fileHeader[4] = 1;
            fileHeader[5] = 1;
            RandomNumberGenerator.Fill(fileHeader.Slice(6, SaltBytes + NonceBytes));
            BinaryPrimitives.WriteInt32LittleEndian(fileHeader[50..], signed.Length);
            Derive(backupKey, fileHeader.Slice(6, SaltBytes), derived);
            using var aes = new AesGcm(derived, TagBytes);
            aes.Encrypt(fileHeader.Slice(38, NonceBytes), signed, file.AsSpan(HeaderBytes, signed.Length), file.AsSpan(file.Length - TagBytes), fileHeader);
            return file;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(signed);
        }
    }

    internal static TrustConfigurationSnapshot Open(ReadOnlySpan<byte> file, ReadOnlySpan<byte> backupKey,
        StoredTrustDomain pinnedDomain, Func<byte[], byte[], byte[], bool> verify)
    {
        CheckKey(backupKey);
        if (file.Length < HeaderBytes + SignedHeaderBytes + 2 + SignatureBytes + TagBytes ||
            file.Length > MaxFileBytes || !file[..4].SequenceEqual("MTCB"u8) || file[4] != 1 || file[5] != 1)
            throw new InvalidDataException("Unsupported trust configuration backup");
        int length = BinaryPrimitives.ReadInt32LittleEndian(file[50..]);
        if (length != file.Length - HeaderBytes - TagBytes) throw new InvalidDataException("Trust backup length mismatch");
        byte[] signed = new byte[length];
        Span<byte> derived = stackalloc byte[32];
        try
        {
            Derive(backupKey, file.Slice(6, SaltBytes), derived);
            using var aes = new AesGcm(derived, TagBytes);
            aes.Decrypt(file.Slice(38, NonceBytes), file.Slice(HeaderBytes, length), file[^TagBytes..], signed, file[..HeaderBytes]);
            var header = signed.AsSpan(0, SignedHeaderBytes);
            byte[] publicKey = Convert.FromHexString(pinnedDomain.PublicKey);
            int payloadBytes = BinaryPrimitives.ReadInt32LittleEndian(header[95..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(header) != 1 || header.Slice(2, 16).IndexOfAnyExcept((byte)0) < 0 || header[18] != 1 ||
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
            return DecodePayload(signed, payloadBytes, pinnedDomain);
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

    private static void Derive(ReadOnlySpan<byte> backupKey, ReadOnlySpan<byte> salt, Span<byte> output) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, backupKey, output, salt, "MoDi/NextCore2/trust-backup/configuration/1"u8);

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

    private static byte[] EncodePayload(TrustConfigurationSnapshot snapshot)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write((ushort)1); writer.Write(Convert.FromHexString(snapshot.SourcePeer)); writer.Write(snapshot.SourceRevision);
        writer.Write((ushort)snapshot.Peers.Count);
        foreach (var peer in snapshot.Peers)
        {
            writer.Write(Convert.FromHexString(peer.PeerId)); writer.Write((ushort)peer.IdentityAlgorithm);
            writer.Write(Convert.FromHexString(peer.PublicKey));
            byte[]? alias = peer.Alias is null ? null : Utf8.GetBytes(peer.Alias);
            writer.Write(alias is null ? ushort.MaxValue : (ushort)alias.Length);
            if (alias is not null) writer.Write(alias);
        }
        writer.Write((ushort)snapshot.Grants.Count);
        foreach (var grant in snapshot.Grants)
        {
            writer.Write(Convert.FromHexString(grant.PeerId)); writer.Write(Convert.FromHexString(grant.IssuerPeer));
            writer.Write(grant.Revision); writer.Write(Convert.FromHexString(grant.PermissionDigest));
        }
        writer.Write((ushort)snapshot.RevokedPeers.Count);
        foreach (string revoked in snapshot.RevokedPeers)
        {
            if (!StoredTrustDomain.IsFingerprint(revoked)) throw new InvalidDataException("Invalid trust configuration revocation");
            writer.Write(Convert.FromHexString(revoked));
        }
        if (buffer.Length > MaxPayload) throw new InvalidDataException("Trust configuration exceeds the backup budget");
        return buffer.ToArray();
    }

    private static TrustConfigurationSnapshot DecodePayload(byte[] signed, int length, StoredTrustDomain domain)
    {
        using var input = new MemoryStream(signed, SignedHeaderBytes, length, writable: false);
        using var reader = new BinaryReader(input, Utf8);
        string Fingerprint(bool allowZero = false)
        {
            byte[] bytes = ReadExact(reader, 32);
            if (!allowZero && bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0) throw new InvalidDataException("Empty trust fingerprint");
            return Convert.ToHexStringLower(bytes);
        }
        try
        {
            if (reader.ReadUInt16() != 1) throw new InvalidDataException("Unsupported trust configuration schema");
            string source = Fingerprint(); long revision = reader.ReadInt64();
            if (revision <= 0 || source == domain.AuthorityPeer) throw new InvalidDataException("Invalid trust configuration source");
            var peers = new TrustConfigurationPeer[Count(reader, 128)];
            var peerIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < peers.Length; i++)
            {
                string peer = Fingerprint(); int algorithm = reader.ReadUInt16(); string key = Fingerprint();
                int aliasBytes = reader.ReadUInt16();
                if (aliasBytes != ushort.MaxValue && aliasBytes > 512) throw new InvalidDataException("Trust alias exceeds the backup budget");
                string? alias = aliasBytes == ushort.MaxValue ? null : Utf8.GetString(ReadExact(reader, aliasBytes));
                if (algorithm != 1 || peer == source || !peerIds.Add(peer) || alias is { } label && (label.Length > 128 || label.Any(char.IsControl)))
                    throw new InvalidDataException("Invalid trust configuration peer");
                peers[i] = new(peer, algorithm, key, alias);
            }
            var grants = new TrustConfigurationGrant[Count(reader, 128)];
            var seenGrants = new HashSet<TrustConfigurationGrant>();
            for (int i = 0; i < grants.Length; i++)
            {
                var grant = new TrustConfigurationGrant(Fingerprint(), Fingerprint(), reader.ReadInt64(), Fingerprint(allowZero: true));
                if (!peerIds.Contains(grant.PeerId) || (grant.IssuerPeer != domain.AuthorityPeer && !peerIds.Contains(grant.IssuerPeer)) ||
                    grant.PeerId == grant.IssuerPeer || grant.Revision <= 0 || !seenGrants.Add(grant))
                    throw new InvalidDataException("Invalid trust configuration grant");
                grants[i] = grant;
            }
            var revoked = new string[Count(reader, 256)];
            var seenRevoked = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < revoked.Length; i++)
            {
                revoked[i] = Fingerprint();
                if (revoked[i] == source || peerIds.Contains(revoked[i]) || !seenRevoked.Add(revoked[i]))
                    throw new InvalidDataException("Invalid trust configuration revocation");
            }
            if (input.Position != input.Length) throw new InvalidDataException("Trailing trust configuration data");
            return new(1, source, revision, domain, Array.AsReadOnly(peers), Array.AsReadOnly(grants), Array.AsReadOnly(revoked));
        }
        catch (Exception error) when (error is EndOfStreamException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed trust configuration payload", error);
        }
    }

    private static int Count(BinaryReader reader, int max)
    {
        int count = reader.ReadUInt16();
        return count <= max ? count : throw new InvalidDataException("Trust record count exceeds the backup budget");
    }

    private static byte[] ReadExact(BinaryReader reader, int count)
    {
        byte[] bytes = reader.ReadBytes(count);
        return bytes.Length == count ? bytes : throw new EndOfStreamException();
    }
}
