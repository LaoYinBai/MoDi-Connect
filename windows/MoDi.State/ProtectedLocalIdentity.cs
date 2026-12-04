using System.Security.Cryptography;

namespace MoDi.State;

/// <summary>One host-owned, platform-protected software identity. An existing identity is never regenerated here.</summary>
public sealed class ProtectedLocalIdentity(
    string profileRoot,
    Func<byte[], byte[]> protect,
    Func<byte[], byte[]> unprotect,
    Func<byte[], byte[]> derivePublicKey,
    Func<byte[], ReadOnlyMemory<byte>, byte[]> sign,
    bool trustDomainRoot = false)
{
    private static readonly byte[] Header = "MDI1"u8.ToArray();
    private const int KeySize = 32;
    private const int MaxRecordSize = 4096;
    private readonly bool _trustDomainRoot = trustDomainRoot;
    private readonly string _path = Path.IsPathFullyQualified(profileRoot)
        ? Path.Combine(Path.GetFullPath(profileRoot), "nextcore2", FileName(trustDomainRoot))
        : throw new ArgumentException("An absolute owned profile root is required", nameof(profileRoot));

    internal byte[] StageReplacementDomainRoot()
    {
        if (!_trustDomainRoot)
            throw new InvalidOperationException("Device local identity is never overwritten by domain reset");
        string staging = _path + ".domain-reset";
        NextCoreStateStore.CheckNoLinks(_path);
        NextCoreStateStore.CheckNoLinks(staging);
        if (File.Exists(staging)) File.Delete(staging);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        byte[] seed = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            byte[] publicKey = derivePublicKey(seed);
            byte[] protectedSeed = protect(seed);
            if (publicKey.Length != KeySize || protectedSeed.Length is < 1 or > MaxRecordSize - KeySize - 4)
                throw new InvalidDataException("Invalid protected identity result");
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(Header);
                output.Write(publicKey);
                output.Write(protectedSeed);
                output.Flush(flushToDisk: true);
            }
            return publicKey;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    internal void CommitReplacementDomainRoot()
    {
        if (!_trustDomainRoot)
            throw new InvalidOperationException("Device local identity is never overwritten by domain reset");
        string staging = _path + ".domain-reset";
        NextCoreStateStore.CheckNoLinks(_path);
        NextCoreStateStore.CheckNoLinks(staging);
        File.Move(staging, _path, overwrite: true);
    }

    internal void DiscardReplacementDomainRoot()
    {
        string staging = _path + ".domain-reset";
        NextCoreStateStore.CheckNoLinks(staging);
        if (File.Exists(staging)) File.Delete(staging);
    }

    internal bool OwnsProfile(string root, bool trustDomainRoot = false) => Path.IsPathFullyQualified(root) && string.Equals(_path,
        Path.Combine(Path.GetFullPath(root), "nextcore2", FileName(trustDomainRoot)), StringComparison.Ordinal);

    private static string FileName(bool trustDomainRoot) => trustDomainRoot ? "trust-root.bin" : "identity.bin";

    public byte[] Initialize()
    {
        string staging = _path + ".new";
        string marker = _path + ".created";
        NextCoreStateStore.CheckNoLinks(_path);
        NextCoreStateStore.CheckNoLinks(staging);
        NextCoreStateStore.CheckNoLinks(marker);
        if (File.Exists(_path) || File.Exists(staging))
            throw new IOException("Existing identity requires validation or recovery");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Reserve the identity before writing the secret. An interrupted initialization is recoverable,
        // but opening an old or partially initialized profile must never mint a different identity.
        using (var reserved = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            reserved.Write(Header);
            reserved.Flush(flushToDisk: true);
        }

        byte[] seed = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            byte[] publicKey = derivePublicKey(seed);
            byte[] protectedSeed = protect(seed);
            if (publicKey.Length != KeySize || protectedSeed.Length is < 1 or > MaxRecordSize - KeySize - 4)
                throw new InvalidDataException("Invalid protected identity result");
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(Header);
                output.Write(publicKey);
                output.Write(protectedSeed);
                output.Flush(flushToDisk: true);
            }
            File.Move(staging, _path);
            return publicKey;
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    public byte[] ReadPublicKey()
    {
        byte[] seed = ReadVerifiedSeed(out var publicKey);
        CryptographicOperations.ZeroMemory(seed);
        return publicKey;
    }

    /// <summary>The caller already validated the owner, purpose and deadline of its native signature request.</summary>
    public byte[] Sign(ReadOnlySpan<byte> expectedKey, ReadOnlyMemory<byte> message)
    {
        if (expectedKey.Length != KeySize || message.Length is < 1 or > 4096)
            throw new ArgumentException("Invalid identity signature input");
        byte[] seed = ReadVerifiedSeed(out var key);
        try
        {
            if (!expectedKey.SequenceEqual(key)) throw new InvalidOperationException("Selected identity changed");
            byte[] signature = sign(seed, message);
            return signature.Length == 64 ? signature : throw new InvalidDataException("Invalid identity signature");
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    private byte[] ReadVerifiedSeed(out byte[] publicKey)
    {
        NextCoreStateStore.CheckNoLinks(_path);
        using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 4 + KeySize or > MaxRecordSize)
            throw new InvalidDataException("Invalid identity length");
        byte[] record = new byte[(int)input.Length];
        input.ReadExactly(record);
        if (!record.AsSpan(0, 4).SequenceEqual(Header)) throw new InvalidDataException("Unknown identity format");
        publicKey = record[4..(4 + KeySize)];
        byte[] seed = unprotect(record[(4 + KeySize)..]);
        try
        {
            if (seed.Length != KeySize || !publicKey.AsSpan().SequenceEqual(derivePublicKey(seed)))
                throw new CryptographicException("Protected identity does not match its public key");
            return seed;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(seed);
            throw;
        }
    }
}
