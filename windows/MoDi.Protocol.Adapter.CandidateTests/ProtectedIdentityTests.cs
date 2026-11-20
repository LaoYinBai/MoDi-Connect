using System.Security.Cryptography;
using MoDi.Desktop.Platform.Storage;
using MoDi.State;
using Xunit;
using Candidate = MoDi.Protocol;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Fact]
    public void Windows_identity_survives_reopen_and_corruption_cannot_reinitialize_it()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-protected-identity-");
        try
        {
            var identity = OpenIdentity(root.FullName);
            Assert.Throws<DirectoryNotFoundException>(() => identity.ReadPublicKey());
            byte[] publicKey = identity.Initialize();
            byte[] message = "local host signing test"u8.ToArray();
            Assert.Throws<IOException>(() => identity.Initialize());
            var reopened = OpenIdentity(root.FullName);
            Assert.Equal(publicKey, reopened.ReadPublicKey());
            Assert.Equal(identity.Sign(publicKey, message), reopened.Sign(publicKey, message));
            Assert.Throws<InvalidOperationException>(() => reopened.Sign(new byte[32], message));
            string path = Path.Combine(root.FullName, "nextcore2", "identity.bin");
            byte[] damaged = File.ReadAllBytes(path);
            damaged[^1] ^= 1;
            File.WriteAllBytes(path, damaged);
            Assert.Throws<CryptographicException>(() => reopened.ReadPublicKey());
            Assert.Throws<IOException>(() => reopened.Initialize());
            Assert.Equal(damaged, File.ReadAllBytes(path));
            File.Delete(path);
            Assert.Throws<FileNotFoundException>(() => reopened.ReadPublicKey());
            Assert.Throws<IOException>(() => reopened.Initialize());
        }
        finally { root.Delete(recursive: true); }
    }

    private static ProtectedLocalIdentity OpenIdentity(string profile) => new(profile,
        WindowsIdentityProtection.Protect, WindowsIdentityProtection.Unprotect,
        seed => Candidate.HostIdentityCrypto.PublicKey(seed), (seed, bytes) => Candidate.HostIdentityCrypto.Sign(seed, bytes.Span));
}
