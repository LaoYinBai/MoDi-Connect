using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class TrustEnrollmentVectorTests
{
    [Fact]
    public void Trust_backup_matches_an_independently_sealed_file_and_rejects_an_invalid_signature()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "nextcore2-trust-backup-vector.json"));
        using var document = JsonDocument.Parse(input);
        var vector = document.RootElement;
        string Field(string name) => vector.GetProperty(name).GetString()!;
        byte[] Bytes(string name) => Convert.FromHexString(Field(name));
        var root = new StoredTrustDomain(Field("domain"), Field("authority"), Field("publicKey"), 1);
        bool Verify(byte[] key, byte[] message, byte[] signature)
        {
            Assert.Equal(Bytes("publicKey"), key);
            Assert.Equal(Field("signatureMessageHash"), Convert.ToHexStringLower(SHA256.HashData(message)));
            return signature.AsSpan().SequenceEqual(Bytes("signature"));
        }

        var snapshot = TrustConfigurationBackup.Open(Bytes("valid"), Bytes("key"), root, Verify);
        Assert.Equal(4, snapshot.SourceRevision);
        Assert.Equal("备份 ✓", Assert.Single(snapshot.Peers).Alias);
        Assert.Equal(3, Assert.Single(snapshot.Grants).Revision);
        Assert.Equal(string.Concat(Enumerable.Repeat("33", 32)), Assert.Single(snapshot.RevokedPeers));
        Assert.Throws<InvalidDataException>(() => TrustConfigurationBackup.Open(Bytes("invalidSignature"), Bytes("key"), root, Verify));
        bool VerifyRecovery(byte[] key, byte[] message, byte[] signature)
        {
            Assert.Equal(Bytes("publicKey"), key);
            Assert.Equal(Field("recoveryRootMessageHash"), Convert.ToHexStringLower(SHA256.HashData(message)));
            return signature.AsSpan().SequenceEqual(Bytes("recoveryRootSignature"));
        }
        string recoveryHash = TrustBackupEnvelope.Open(TrustBackupKind.Recovery, Bytes("recoveryCapsule"), Bytes("key"), root,
            VerifyRecovery, (contents, length) => Convert.ToHexStringLower(SHA256.HashData(
                contents.AsSpan(TrustBackupEnvelope.SignedHeaderBytes, length))));
        Assert.Equal(Field("recoveryPayloadHash"), recoveryHash);
    }

    [Fact]
    public void Domain_and_delegated_enrollment_match_the_shared_transcripts()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "nextcore2-trust-enrollment-vector.json"));
        using var document = JsonDocument.Parse(input);
        var vector = document.RootElement;
        string Field(string name) => vector.GetProperty(name).GetString()!;
        string Pattern(string name, int count) => string.Concat(Enumerable.Repeat(Field(name), count));
        var domain = new StoredTrustDomain(Field("domainId"), Pattern("authorityPeerByte", 32),
            Pattern("authorityPublicKeyByte", 32), vector.GetProperty("rootRevision").GetInt64());
        var admission = new StoredAdmission(Pattern("instanceByte", 16), Pattern("logicalSessionByte", 16),
            Pattern("localPeerByte", 32), Pattern("remotePeerByte", 32), vector.GetProperty("identityAlgorithm").GetInt32(),
            Pattern("publicKeyByte", 32), Pattern("bindingDigestByte", 32), Pattern("mechanismDigestByte", 32),
            Pattern("authorizationByte", 16), long.Parse(Field("grantRevisionHex"), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            Field("grantDeadlineHex"), Pattern("permissionDigestByte", 32), false);

        Assert.Equal(Field("enrollmentSha256"), Convert.ToHexStringLower(SHA256.HashData(domain.EnrollmentMessage(admission))));
        byte[] issuer = Convert.FromHexString(Pattern("issuerKeyByte", 32));
        Assert.Equal(Field("delegationSha256"), Convert.ToHexStringLower(SHA256.HashData(domain.DelegationMessage(admission, issuer))));
        string recovery = Pattern("recoveryKeyByte", 32);
        void Expect(string field, byte[] message) =>
            Assert.Equal(Field(field), Convert.ToHexStringLower(SHA256.HashData(message)));
        Expect("recoveryPossessionSha256", StoredRecoveryAuthority.Message(domain, admission.LocalPeer, 1, recovery, 19));
        Expect("recoveryRegistrationSha256", StoredRecoveryAuthority.Message(domain, admission.LocalPeer, 1, recovery));
        Expect("recoveryRevocationSha256", StoredRecoveryAuthority.Message(domain, admission.LocalPeer, 2, null));
        Expect("recoveryEnrollmentSha256", StoredRecoveryAuthority.EnrollmentMessage(domain, admission, 3));
    }
}
