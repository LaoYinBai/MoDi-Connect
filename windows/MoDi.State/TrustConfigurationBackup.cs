using System.Security.Cryptography;
using System.Text;

namespace MoDi.State;

/// <summary>Configuration-only backup payload. Live grants and private keys are outside this format.</summary>
internal static class TrustConfigurationBackup
{
    internal const int MaxFileBytes = TrustBackupEnvelope.MaxFileBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Seal(TrustConfigurationSnapshot snapshot, ReadOnlySpan<byte> backupKey, Func<byte[], byte[]> sign)
    {
        byte[] payload = EncodePayload(snapshot);
        try { return TrustBackupEnvelope.Seal(TrustBackupKind.Configuration, snapshot.Domain, payload, backupKey, sign); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    internal static TrustConfigurationSnapshot Open(ReadOnlySpan<byte> file, ReadOnlySpan<byte> backupKey,
        StoredTrustDomain pinnedDomain, Func<byte[], byte[], byte[], bool> verify) =>
        TrustBackupEnvelope.Open(TrustBackupKind.Configuration, file, backupKey, pinnedDomain, verify,
            (content, length) => DecodePayload(content, length, pinnedDomain));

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
        if (buffer.Length > TrustBackupEnvelope.MaxPayload) throw new InvalidDataException("Trust configuration exceeds the backup budget");
        return buffer.ToArray();
    }

    private static TrustConfigurationSnapshot DecodePayload(byte[] signed, int length, StoredTrustDomain domain)
    {
        using var input = new MemoryStream(signed, TrustBackupEnvelope.SignedHeaderBytes, length, writable: false);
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
