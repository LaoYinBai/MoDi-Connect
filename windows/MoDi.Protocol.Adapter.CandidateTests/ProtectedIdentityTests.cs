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
    public void Pake_verifier_is_protected_bound_to_the_profile_and_wiped_after_use()
    {
        DirectoryInfo test = Directory.CreateTempSubdirectory("modi-pake-verifier-");
        try
        {
            var directory = Path.Combine(test.FullName, "source");
            string registration = new('1', 32);
            string parameters = new('5', 64);
            string attempt = new('2', 32);
            byte[] record = Enumerable.Repeat((byte)0x67, 97).ToArray();
            using var source = NextCoreStateStore.Open(directory);
            source.StorePakeVerifierRecord(registration, parameters, record, WindowsIdentityProtection.Protect);
            Assert.Throws<IOException>(() => source.StorePakeVerifierRecord(registration, parameters, record, WindowsIdentityProtection.Protect));
            string path = Path.Combine(directory, "nextcore2", $"verifier-{registration}.bin");
            Assert.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf(record));
            Assert.False(source.WithPakeVerifierRecord(registration, parameters, new('3', 32), attempt, 1_001,
                WindowsIdentityProtection.Unprotect, _ => throw new InvalidOperationException()));
            string window = source.BeginPakeVerification(registration, 1_000, 1_100, 1);
            ReadOnlyMemory<byte> borrowed = default;
            Assert.True(source.WithPakeVerifierRecord(registration, parameters, window, attempt, 1_001, WindowsIdentityProtection.Unprotect, value =>
            {
                Assert.True(value.Span.SequenceEqual(record));
                borrowed = value;
            }));
            Assert.Equal(97, borrowed.Length);
            Assert.Equal(-1, borrowed.Span.IndexOfAnyExcept((byte)0));
            Assert.False(source.WithPakeVerifierRecord(registration, parameters, window, new('4', 32), 1_002,
                WindowsIdentityProtection.Unprotect, _ => throw new InvalidOperationException()));
            string renewed = source.BeginPakeVerification(registration, 1_100, 1_200, 1);
            Assert.Throws<InvalidDataException>(() => source.WithPakeVerifierRecord(registration, new('6', 64), renewed,
                new('4', 32), 1_101, WindowsIdentityProtection.Unprotect, _ => throw new InvalidOperationException()));
            var other = Path.Combine(test.FullName, "other");
            using var destination = NextCoreStateStore.Open(other);
            File.Copy(path, Path.Combine(other, "nextcore2", Path.GetFileName(path)));
            string foreign = destination.BeginPakeVerification(registration, 1_000, 1_100, 1);
            Assert.Throws<InvalidDataException>(() => destination.WithPakeVerifierRecord(registration, parameters, foreign, attempt, 1_001,
                WindowsIdentityProtection.Unprotect, _ => throw new InvalidOperationException()));
        }
        finally { test.Delete(recursive: true); }
    }

    [Fact]
    public void Recovery_key_registration_is_separate_revocable_and_never_clones_the_device()
    {
        Assert.True(Verified.Value);
        var profile = Directory.CreateTempSubdirectory("modi-recovery-key-");
        byte[] seed = RandomNumberGenerator.GetBytes(32);
        try
        {
            var device = OpenIdentity(profile.FullName);
            var root = OpenIdentity(profile.FullName, trustDomainRoot: true);
            NextCoreStateStore Open() => NextCoreStateStore.OpenBound(profile.FullName, device,
                key => Candidate.HostIdentityCrypto.InitialPeerId(key), root,
                (key, message, signature) => Candidate.HostIdentityCrypto.Verify(key, message, signature));
            byte[] key = Candidate.HostIdentityCrypto.PublicKey(seed);
            using var owner = Open();
            Assert.Throws<InvalidOperationException>(() => owner.GetRecoveryKeyRegistrationMessage(key));
            owner.CreateFirstTrustDomain();
            string originalPeer = owner.GetSnapshot().LocalPeer;
            Assert.Throws<ArgumentException>(() => owner.GetRecoveryKeyRegistrationMessage(device.ReadPublicKey()));
            Assert.Throws<ArgumentException>(() => owner.GetRecoveryKeyRegistrationMessage(root.ReadPublicKey()));
            byte[] registration = owner.GetRecoveryKeyRegistrationMessage(key);
            byte[] proof = Candidate.HostIdentityCrypto.Sign(seed, registration);
            byte[] invalid = proof.ToArray(); invalid[^1] ^= 1;
            Assert.Throws<InvalidOperationException>(() => owner.RegisterRecoveryKey(key, invalid));
            Assert.Equal(1, owner.RegisterRecoveryKey(key, proof).Revision);
            Assert.Throws<InvalidOperationException>(() => owner.RegisterRecoveryKey(key, proof));
            byte[] backupKey = RandomNumberGenerator.GetBytes(32);
            byte[] PublicKey(byte[] value) => Candidate.HostIdentityCrypto.PublicKey(value);
            byte[] Sign(byte[] value, ReadOnlyMemory<byte> message) => Candidate.HostIdentityCrypto.Sign(value, message.Span);
            byte[] backup = owner.SealRecoveryKeyBackup(backupKey, seed, PublicKey);
            Assert.Throws<InvalidOperationException>(() => owner.SealRecoveryKeyBackup(backupKey, RandomNumberGenerator.GetBytes(32), PublicKey));
            Assert.Throws<InvalidDataException>(() => owner.OpenTrustConfigurationBackup(backup, backupKey));

            byte[] peerKey = OpenIdentity(Path.Combine(profile.FullName, "new-device")).Initialize();
            string Hex(byte value, int count) => Convert.ToHexStringLower(Enumerable.Repeat(value, count).ToArray());
            var admission = new StoredAdmission(Hex(1, 16), Hex(2, 16), originalPeer,
                Convert.ToHexStringLower(Candidate.HostIdentityCrypto.InitialPeerId(peerKey)), 1,
                Convert.ToHexStringLower(peerKey), Hex(3, 32), Hex(4, 32), Hex(5, 16), 1, new('f', 16), Hex(6, 32), false);
            var recoveryProof = owner.UseRecoveryKeyBackupForAdmission(backup, backupKey, admission, PublicKey, Sign);
            Assert.True(Candidate.HostIdentityCrypto.Verify(key, owner.GetRecoveryEnrollmentMessage(admission), recoveryProof));
            byte[] wrongKey = backupKey.ToArray(); wrongKey[0] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => owner.UseRecoveryKeyBackupForAdmission(backup, wrongKey, admission, PublicKey, Sign));
            byte[] configurationOnly = owner.SealTrustConfigurationBackup(backupKey);
            Assert.Throws<InvalidDataException>(() => owner.UseRecoveryKeyBackupForAdmission(configurationOnly, backupKey, admission, PublicKey, Sign));
            Assert.Throws<InvalidOperationException>(() => owner.StageRecoveredDomainAdmission(
                admission with { PermissionDigest = Hex(7, 32) }, recoveryProof));
            var staged = owner.StageRecoveredDomainAdmission(admission, recoveryProof);
            Assert.Same(staged, owner.StageRecoveredDomainAdmission(admission, recoveryProof));
            Assert.False(owner.IsCurrentConfirmedAdmission(staged));
            var next = admission with { Instance = Hex(7, 16), Authorization = Hex(8, 16), GrantRevision = 2 };
            var accepted = owner.StageRecoveredDomainAdmission(next, Candidate.HostIdentityCrypto.Sign(seed, owner.GetRecoveryEnrollmentMessage(next)));
            owner.ConfirmLongTermAdmission(accepted);
            Assert.True(owner.IsCurrentConfirmedAdmission(accepted));
            owner.RevokeRecoveryKey(1);
            Assert.Throws<InvalidOperationException>(() => owner.UseRecoveryKeyBackupForAdmission(backup, backupKey, admission, PublicKey, Sign));
            Assert.Throws<InvalidOperationException>(() => owner.ConfirmLongTermAdmission(staged));
            Assert.Throws<InvalidOperationException>(() => owner.StageRecoveredDomainAdmission(admission, recoveryProof));
            Assert.True(owner.IsCurrentConfirmedAdmission(accepted));
            Assert.Throws<InvalidOperationException>(() => owner.RegisterRecoveryKey(key, proof));
            Assert.Throws<InvalidOperationException>(() => owner.RevokeRecoveryKey(1));
            var revoked = owner.GetSnapshot().RecoveryAuthority!;
            owner.Dispose();
            string file = Path.Combine(profile.FullName, "nextcore2", "state.json");
            string original = File.ReadAllText(file);
            Assert.Contains(revoked.RootSignature, original, StringComparison.Ordinal);
            File.WriteAllText(file, original.Replace(revoked.RootSignature, new string('0', 128), StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => Open());
            File.WriteAllText(file, original);
            using var reopened = Open();
            Assert.Equal(originalPeer, reopened.GetSnapshot().LocalPeer);
            Assert.Null(reopened.GetSnapshot().RecoveryAuthority!.PublicKey);
            Assert.Equal(2, reopened.GetSnapshot().RecoveryAuthority!.Revision);
            Assert.Equal(next.Instance, Assert.Single(reopened.GetSnapshot().Admissions!).Instance);
            Assert.False(reopened.IsCurrentConfirmedAdmission(accepted));
        }
        finally { CryptographicOperations.ZeroMemory(seed); profile.Delete(recursive: true); }
    }

    [Fact]
    public void Protected_configuration_backup_checks_key_bytes_and_current_domain_before_preview()
    {
        Assert.True(Verified.Value);
        DirectoryInfo test = Directory.CreateTempSubdirectory("modi-config-backup-");
        try
        {
            NextCoreStateStore Open(string name)
            {
                string path = Path.Combine(test.FullName, name);
                return NextCoreStateStore.OpenBound(path, OpenIdentity(path),
                    key => Candidate.HostIdentityCrypto.InitialPeerId(key), OpenIdentity(path, trustDomainRoot: true),
                    (key, message, signature) => Candidate.HostIdentityCrypto.Verify(key, message, signature));
            }
            using var source = Open("source");
            using var other = Open("other");
            var domain = source.CreateFirstTrustDomain();
            other.CreateFirstTrustDomain();
            var before = source.GetSnapshot();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] backup = source.SealTrustConfigurationBackup(key);
            Assert.False(backup.AsSpan().SequenceEqual(source.SealTrustConfigurationBackup(key)));
            var opened = source.OpenTrustConfigurationBackup(backup, key);
            Assert.Equal(domain, opened.Domain);
            Assert.Equal(before.Revision, opened.SourceRevision);
            Assert.Equal(TrustImportDisposition.PendingVerification, source.PreviewTrustConfiguration(opened).Disposition);
            Assert.Throws<InvalidDataException>(() => other.OpenTrustConfigurationBackup(backup, key));
            byte[] wrongKey = key.ToArray(); wrongKey[0] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => source.OpenTrustConfigurationBackup(backup, wrongKey));
            byte[] tampered = backup.ToArray(); tampered[^1] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => source.OpenTrustConfigurationBackup(tampered, key));
            Assert.Throws<InvalidDataException>(() => source.OpenTrustConfigurationBackup(backup[..^1], key));
            Assert.Equal(before.Revision, source.GetSnapshot().Revision);

            var staged = source.StageTrustConfigurationImport(backup, key);
            Assert.Throws<InvalidOperationException>(() => other.CommitTrustConfigurationImport(staged));
            Assert.Equal(before.Revision, source.GetSnapshot().Revision);
            var receipt = source.CommitTrustConfigurationImport(staged);
            Assert.Equal(before.Revision, receipt.SourceRevision);
            Assert.Empty(source.GetSnapshot().Admissions!);
            Assert.Throws<InvalidOperationException>(() => source.CommitTrustConfigurationImport(staged));
            Assert.Throws<InvalidOperationException>(() => source.StageTrustConfigurationImport(backup, key));

            byte[] newer = source.SealTrustConfigurationBackup(key);
            var interrupted = source.StageTrustConfigurationImport(newer, key);
            string statePath = Path.Combine(test.FullName, "source", "nextcore2", "state.json");
            byte[] committed = File.ReadAllBytes(statePath);
            File.WriteAllText(statePath + ".new", "interrupted test staging");
            Assert.Throws<IOException>(() => source.CommitTrustConfigurationImport(interrupted));
            Assert.Equal(committed, File.ReadAllBytes(statePath));
            source.Dispose();
            using var reopened = Open("source");
            Assert.Equal(receipt.SourceRevision, reopened.GetSnapshot().PendingTrustImport!.SourceRevision);
            Assert.False(File.Exists(statePath + ".new"));
            Assert.Empty(reopened.GetSnapshot().Admissions!);
        }
        finally { test.Delete(recursive: true); }
    }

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
            byte[] importKey = RandomNumberGenerator.GetBytes(32);
            var stagedFirst = stateA.StageTrustConfigurationImport(stateA.SealTrustConfigurationBackup(importKey), importKey);
            Assert.Contains(raw.RemotePeer, stateA.CommitTrustConfigurationImport(stagedFirst).PendingPeers);
            var stagedBeforeRevocation = stateA.StageTrustConfigurationImport(
                stateA.SealTrustConfigurationBackup(importKey), importKey);
            Assert.Contains(raw.RemotePeer, stagedBeforeRevocation.Preview.PendingPeers);
            stateA.Revoke(remembered);
            Assert.Throws<InvalidOperationException>(() => stateA.CommitTrustConfigurationImport(stagedBeforeRevocation));
            Assert.Equal(leaf.RemotePeer, Assert.Single(stateA.GetSnapshot().PendingTrustImport!.PendingPeers));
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
            byte[] exportKey = RandomNumberGenerator.GetBytes(32);
            try
            {
                var restored = stateA.OpenTrustConfigurationBackup(stateA.SealTrustConfigurationBackup(exportKey), exportKey);
                Assert.Equal(evidence.Peers.ToArray(), restored.Peers.ToArray());
                Assert.Equal(evidence.Grants.ToArray(), restored.Grants.ToArray());
                Assert.Equal(evidence.RevokedPeers.ToArray(), restored.RevokedPeers.ToArray());
            }
            finally { CryptographicOperations.ZeroMemory(exportKey); }
            stateA.Dispose();
            using var reopened = NextCoreStateStore.OpenBound(a, deviceA, Peer, rootA, Verify);
            Assert.Equal(4, reopened.GetSnapshot().SchemaVersion);
            Assert.Equal(leaf.RemotePeer, Assert.Single(reopened.GetSnapshot().PendingTrustImport!.PendingPeers));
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
