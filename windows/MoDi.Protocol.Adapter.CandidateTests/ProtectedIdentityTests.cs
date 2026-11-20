using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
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

    [Fact]
    public void First_domains_own_distinct_protected_roots_and_do_not_accept_raw_enrollment()
    {
        Assert.True(Verified.Value);
        DirectoryInfo test = Directory.CreateTempSubdirectory("modi-first-domains-");
        try
        {
            string a = Path.Combine(test.FullName, "a");
            string b = Path.Combine(test.FullName, "b");
            var deviceA = OpenIdentity(a);
            var rootA = OpenIdentity(a, trustDomainRoot: true);
            var deviceB = OpenIdentity(b);
            var rootB = OpenIdentity(b, trustDomainRoot: true);
            static byte[] Peer(byte[] key) => Candidate.HostIdentityCrypto.InitialPeerId(key);
            static bool Verify(byte[] key, byte[] message, byte[] signature) => Candidate.HostIdentityCrypto.Verify(key, message, signature);
            Assert.Throws<ArgumentException>(() => NextCoreStateStore.OpenBound(a, deviceA, Peer, deviceA));
            Assert.Throws<ArgumentException>(() => NextCoreStateStore.OpenBound(a, deviceA, Peer, rootB));
            StoredTrustDomain domainA;
            using (var before = NextCoreStateStore.OpenBound(a, deviceA, Peer, rootA))
            {
                Assert.Null(before.GetSnapshot().TrustDomain);
                Assert.Equal(TrustBackupAvailability.Unavailable, before.GetTrustBackupAvailability());
                Assert.Throws<InvalidOperationException>(() => before.CaptureTrustConfiguration());
                domainA = before.CreateFirstTrustDomain();
                Assert.NotEqual(domainA.AuthorityPeer, before.GetSnapshot().LocalPeer);
                Assert.NotEqual(deviceA.ReadPublicKey(), rootA.ReadPublicKey());
                Assert.Throws<InvalidOperationException>(() => before.CreateFirstTrustDomain());
            }
            using var stateB = NextCoreStateStore.OpenBound(b, deviceB, Peer, rootB);
            var domainB = stateB.CreateFirstTrustDomain();
            Assert.NotEqual(domainA.Id, domainB.Id);
            Assert.NotEqual(domainA.AuthorityPeer, domainB.AuthorityPeer);
            Assert.Empty(stateB.GetSnapshot().Admissions!);
            Assert.Throws<InvalidDataException>(() => NextCoreStateStore.OpenBound(a, deviceA, Peer));
            using var stateA = NextCoreStateStore.OpenBound(a, deviceA, Peer, rootA, Verify);
            var snapshot = stateA.GetSnapshot();
            Assert.Equal(3, snapshot.SchemaVersion);
            Assert.Equal(domainA, snapshot.TrustDomain);
            string Hex(byte value, int count) => Convert.ToHexStringLower(Enumerable.Repeat(value, count).ToArray());
            var raw = new StoredAdmission(Hex(1, 16), Hex(2, 16), snapshot.LocalPeer, stateB.GetSnapshot().LocalPeer,
                1, Convert.ToHexStringLower(deviceB.ReadPublicKey()), Hex(3, 32), Hex(4, 32), Hex(5, 16), 1,
                new('f', 16), Hex(0, 32), false);
            Assert.Throws<InvalidOperationException>(() => stateA.StageLongTermAdmission(raw));
            Assert.Empty(stateA.GetSnapshot().Admissions!);
            var remembered = PeerId.Parse(raw.RemotePeer);
            stateA.Remember(remembered, "nearby alias");
            Assert.Throws<InvalidOperationException>(() => stateA.BeginManualRecovery("protocol.test", remembered,
                TransportProviderId.Parse("community.test")));
            Assert.Null(stateA.TryReserveAttempt("protocol.test"));
            byte[] challenge = stateA.GetDomainEnrollmentMessage(raw);
            Assert.Equal(363, challenge.Length);
            byte[] foreign = rootB.Sign(rootB.ReadPublicKey(), challenge);
            Assert.Throws<InvalidOperationException>(() => stateA.StageDomainAdmission(raw, foreign));
            byte[] proof = rootA.Sign(rootA.ReadPublicKey(), challenge);
            Assert.Throws<InvalidOperationException>(() => stateA.StageDomainAdmission(raw with { GrantRevision = 2 }, proof));
            Assert.Throws<InvalidOperationException>(() => stateA.StageDomainAdmission(raw with { PermissionDigest = Hex(6, 32) }, proof));
            Assert.Empty(stateA.GetSnapshot().Admissions!);
            var granted = stateA.StageDomainAdmission(raw, proof);
            Assert.False(stateA.IsCurrentConfirmedAdmission(granted));
            Assert.Same(granted, stateA.StageDomainAdmission(raw, proof));
            stateA.ConfirmLongTermAdmission(granted);
            Assert.True(stateA.IsCurrentConfirmedAdmission(granted));
            byte[] issuerKey = deviceB.ReadPublicKey();
            var deviceC = OpenIdentity(Path.Combine(test.FullName, "c"));
            byte[] keyC = deviceC.Initialize();
            var leaf = raw with { Instance = Hex(6, 16), Authorization = Hex(6, 16),
                RemotePeer = Convert.ToHexStringLower(Peer(keyC)), PublicKey = Convert.ToHexStringLower(keyC) };
            Assert.Throws<InvalidOperationException>(() => stateA.GetDomainDelegationMessage(leaf, keyC));
            byte[] issuerProof = deviceB.Sign(issuerKey, stateA.GetDomainEnrollmentMessage(leaf));
            Assert.Throws<InvalidOperationException>(() => stateA.StageDomainAdmission(leaf, issuerProof));
            byte[] rootProof = rootA.Sign(rootA.ReadPublicKey(), stateA.GetDomainDelegationMessage(leaf, issuerKey));
            var scoped = stateA.StageDelegatedDomainAdmission(leaf, issuerKey, rootProof, issuerProof);
            stateA.ConfirmLongTermAdmission(scoped);
            Assert.True(stateA.IsCurrentConfirmedAdmission(scoped));
            Assert.Equal(raw.RemotePeer, stateA.GetSnapshot().Admissions!.Single(entry => entry.Instance == leaf.Instance).IssuerPeer);
            var pendingLeaf = leaf with { Instance = Hex(7, 16), Authorization = Hex(7, 16), GrantRevision = 3 };
            Assert.Throws<InvalidOperationException>(() => stateA.StageDelegatedDomainAdmission(pendingLeaf, issuerKey, rootProof, issuerProof));
            var pending = stateA.StageDelegatedDomainAdmission(pendingLeaf, issuerKey,
                rootA.Sign(rootA.ReadPublicKey(), stateA.GetDomainDelegationMessage(pendingLeaf, issuerKey)),
                deviceB.Sign(issuerKey, stateA.GetDomainEnrollmentMessage(pendingLeaf)));
            Assert.Equal(TrustBackupAvailability.ConfigurationOnly, stateA.GetTrustBackupAvailability());
            var beforeRevocation = stateA.CaptureTrustConfiguration();
            Assert.DoesNotContain(beforeRevocation.Grants, grant => grant.Revision == 3);
            Assert.Contains(beforeRevocation.Grants, grant => grant.IssuerPeer == raw.RemotePeer && grant.PeerId == leaf.RemotePeer);
            var independent = leaf with { Instance = Hex(8, 16), Authorization = Hex(8, 16) };
            byte[] independentProof = rootA.Sign(rootA.ReadPublicKey(), stateA.GetDomainEnrollmentMessage(independent));
            var independentGrant = stateA.StageDomainAdmission(independent, independentProof);
            stateA.ConfirmLongTermAdmission(independentGrant);
            stateA.Revoke(remembered);
            Assert.False(stateA.IsCurrentConfirmedAdmission(scoped));
            Assert.Throws<InvalidOperationException>(() => stateA.ConfirmLongTermAdmission(pending));
            Assert.True(stateA.IsCurrentConfirmedAdmission(independentGrant));
            var evidence = stateA.CaptureTrustConfiguration();
            Assert.Equal(stateA.GetSnapshot().Revision, evidence.SourceRevision);
            Assert.Equal(domainA, evidence.Domain);
            Assert.Equal(remembered.Value, Assert.Single(evidence.RevokedPeers));
            Assert.Equal(leaf.RemotePeer, Assert.Single(evidence.Peers).PeerId);
            Assert.Equal(domainA.AuthorityPeer, Assert.Single(evidence.Grants).IssuerPeer);
            string json = System.Text.Json.JsonSerializer.Serialize(evidence);
            Assert.DoesNotContain("BindingDigest", json, StringComparison.Ordinal);
            Assert.DoesNotContain("GrantDeadline", json, StringComparison.Ordinal);
            Assert.DoesNotContain("LogicalSession", json, StringComparison.Ordinal);
            var stale = stateA.PreviewTrustConfiguration(beforeRevocation);
            Assert.Equal(TrustImportDisposition.StaleSource, stale.Disposition);
            Assert.Empty(stale.PendingPeers);
            Assert.Equal(remembered.Value, Assert.Single(stale.BlockedRevokedPeers));
            var unverified = stateA.PreviewTrustConfiguration(beforeRevocation with { SourcePeer = leaf.RemotePeer, SourceRevision = long.MaxValue });
            Assert.Equal(TrustImportDisposition.PendingVerification, unverified.Disposition);
            Assert.Equal(leaf.RemotePeer, Assert.Single(unverified.PendingPeers));
            Assert.Equal(remembered.Value, Assert.Single(unverified.BlockedRevokedPeers));
            Assert.Equal(TrustImportDisposition.ForeignDomain, stateA.PreviewTrustConfiguration(beforeRevocation with { Domain = domainB }).Disposition);
            Assert.Equal(evidence.SourceRevision, stateA.GetSnapshot().Revision);
            stateA.Dispose();
            using var reopened = NextCoreStateStore.OpenBound(a, deviceA, Peer, rootA, Verify);
            Assert.Equal(3, reopened.GetSnapshot().SchemaVersion);
            Assert.False(reopened.IsCurrentConfirmedAdmission(granted));
            Assert.Equal(independent.Instance, Assert.Single(reopened.GetSnapshot().Admissions!).Instance);
            Assert.Throws<InvalidOperationException>(() => reopened.StageDomainAdmission(independent, independentProof));
            Assert.Throws<InvalidOperationException>(() => reopened.StageDomainAdmission(raw, proof));
        }
        finally { test.Delete(recursive: true); }
    }

    private static ProtectedLocalIdentity OpenIdentity(string profile, bool trustDomainRoot = false) => new(profile,
        WindowsIdentityProtection.Protect, WindowsIdentityProtection.Unprotect,
        seed => Candidate.HostIdentityCrypto.PublicKey(seed), (seed, bytes) => Candidate.HostIdentityCrypto.Sign(seed, bytes.Span), trustDomainRoot);
}
