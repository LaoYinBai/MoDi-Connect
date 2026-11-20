using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class TrustEnrollmentVectorTests
{
    [Fact]
    public void Domain_and_delegated_enrollment_match_the_shared_transcripts()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "nextcore2-trust-enrollment-vector.json"));
        using var document = JsonDocument.Parse(input);
        var vector = document.RootElement;
        string Field(string name) => vector.GetProperty(name).GetString()!;
        string Pattern(string name, int count) => string.Concat(Enumerable.Repeat(Field(name), count));
        var domain = new StoredTrustDomain(vector.GetProperty("domainId").GetGuid(), Pattern("authorityPeerByte", 32),
            Pattern("authorityPublicKeyByte", 32), vector.GetProperty("rootRevision").GetInt64());
        var admission = new StoredAdmission(Pattern("instanceByte", 16), Pattern("logicalSessionByte", 16),
            Pattern("localPeerByte", 32), Pattern("remotePeerByte", 32), vector.GetProperty("identityAlgorithm").GetInt32(),
            Pattern("publicKeyByte", 32), Pattern("bindingDigestByte", 32), Pattern("mechanismDigestByte", 32),
            Pattern("authorizationByte", 16), long.Parse(Field("grantRevisionHex"), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            Field("grantDeadlineHex"), Pattern("permissionDigestByte", 32), false);

        Assert.Equal(Field("enrollmentSha256"), Convert.ToHexStringLower(SHA256.HashData(domain.EnrollmentMessage(admission))));
        byte[] issuer = Convert.FromHexString(Pattern("issuerKeyByte", 32));
        Assert.Equal(Field("delegationSha256"), Convert.ToHexStringLower(SHA256.HashData(domain.DelegationMessage(admission, issuer))));
    }
}
