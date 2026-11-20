using System.Security.Cryptography;
using System.Text;

namespace MoDi.State;

/// <summary>The enrollment owner's platform-protected verifier record, bound to its profile and registration.</summary>
internal static class ProtectedPakeVerifier
{
    private const int HeaderBytes = 5, RegistrationBytes = 16, DigestBytes = 32, VerifierBytes = 97, MaximumFileBytes = 4096;
    private const int ParametersOffset = 4 + RegistrationBytes + DigestBytes;
    private const int RecordOffset = ParametersOffset + DigestBytes;

    internal static void Store(string path, string registration, string owner, string parametersDigest,
        ReadOnlySpan<byte> record, Func<byte[], byte[]> protect)
    {
        if (record.Length != VerifierBytes) throw new ArgumentException("Invalid PAKE verifier size", nameof(record));
        NextCoreStateStore.CheckNoLinks(path);
        NextCoreStateStore.CheckNoLinks(path + ".new");
        if (File.Exists(path) || File.Exists(path + ".new"))
            throw new IOException("A PAKE verifier already exists or requires recovery");
        byte[] plain = new byte[RecordOffset + VerifierBytes];
        byte[] wrapped;
        try
        {
            "MPVR"u8.CopyTo(plain);
            Convert.FromHexString(registration).CopyTo(plain, 4);
            SHA256.HashData(Encoding.UTF8.GetBytes(owner), plain.AsSpan(4 + RegistrationBytes, DigestBytes));
            Convert.FromHexString(parametersDigest).CopyTo(plain, ParametersOffset);
            record.CopyTo(plain.AsSpan(RecordOffset));
            wrapped = protect(plain);
            if (ReferenceEquals(wrapped, plain) || wrapped.Length is < 1 or > MaximumFileBytes - HeaderBytes)
                throw new InvalidDataException("Invalid protected PAKE verifier");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        NextCoreStateStore.WriteOwnedDocument(path, [.. "MPVK"u8, 1, .. wrapped]);
    }

    internal static void Read(string path, string registration, string owner, string parametersDigest, Func<byte[], byte[]> unprotect,
        Action<ReadOnlyMemory<byte>> use)
    {
        NextCoreStateStore.CheckNoLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= HeaderBytes or > MaximumFileBytes) throw new InvalidDataException("Invalid PAKE verifier size");
        byte[] file = new byte[(int)input.Length];
        input.ReadExactly(file);
        if (!file.AsSpan(0, 4).SequenceEqual("MPVK"u8) || file[4] != 1)
            throw new InvalidDataException("Unsupported PAKE verifier format");
        byte[] plain = unprotect(file[HeaderBytes..]);
        try
        {
            if (plain.Length != RecordOffset + VerifierBytes || !plain.AsSpan(0, 4).SequenceEqual("MPVR"u8) ||
                !plain.AsSpan(4, RegistrationBytes).SequenceEqual(Convert.FromHexString(registration)) ||
                !plain.AsSpan(4 + RegistrationBytes, DigestBytes).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(owner))) ||
                !plain.AsSpan(ParametersOffset, DigestBytes).SequenceEqual(Convert.FromHexString(parametersDigest)))
                throw new InvalidDataException("PAKE verifier scope or registered parameters differ");
            use(plain.AsMemory(RecordOffset, VerifierBytes));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
