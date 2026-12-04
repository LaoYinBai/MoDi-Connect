using System.Security.Cryptography;
using System.Threading.Channels;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Trust;
using MoDi.Peers;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class TrustCoreServiceAndRecoveryTests
{
    private static byte[] DeriveEd25519LikePublicKey(byte[] seed) =>
        HMACSHA256.HashData("MoDi.Test.PublicKey.1"u8, seed);

    private static byte[] InitialPeerId(byte[] publicKey) =>
        SHA256.HashData(publicKey);

    private static byte[] SignDet(byte[] seed, ReadOnlyMemory<byte> message)
    {
        byte[] pub = DeriveEd25519LikePublicKey(seed);
        return SignWithPub(pub, message.Span);
    }

    private static byte[] SignWithPub(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message)
    {
        byte[] tag1 = HMACSHA256.HashData(publicKey, message);
        byte[] tag2 = HMACSHA256.HashData(tag1, publicKey);
        return [.. tag1, .. tag2];
    }

    private static bool VerifyDet(byte[] publicKey, byte[] message, byte[] signature) =>
        signature.Length == 64 && CryptographicOperations.FixedTimeEquals(SignWithPub(publicKey, message), signature);

    private static ProtectedLocalIdentity CreateIdentity(string root, bool domainRoot = false) =>
        new(root, seed => seed.ToArray(), bytes => bytes.ToArray(), DeriveEd25519LikePublicKey, SignDet, trustDomainRoot: domainRoot);

    private static NextCoreStateStore OpenBound(string root, ProtectedLocalIdentity? device = null, ProtectedLocalIdentity? trustRoot = null) =>
        NextCoreStateStore.OpenBound(
            root,
            device ?? CreateIdentity(root),
            InitialPeerId,
            trustRoot ?? CreateIdentity(root, domainRoot: true),
            VerifyDet);

    private static string Hex(byte b, int bytes) => Convert.ToHexStringLower(Enumerable.Repeat(b, bytes).ToArray());

    [Fact]
    public void RememberedIsNotAuthenticated_And_DiscoveryNeverSwapsPeerIdOrMutatesTrustedGrants()
    {
        using var root = new TempDir();
        using var otherA = new TempDir();
        using var otherB = new TempDir();

        var devLocal = CreateIdentity(root.Path);
        var rootLocal = CreateIdentity(root.Path, domainRoot: true);
        var devPeerA = CreateIdentity(otherA.Path);
        byte[] pubA = devPeerA.Initialize();
        string peerAHex = Convert.ToHexStringLower(InitialPeerId(pubA));
        var peerA = PeerId.Parse(peerAHex);

        var devPeerB = CreateIdentity(otherB.Path);
        byte[] pubB = devPeerB.Initialize();
        var peerB = PeerId.Parse(Convert.ToHexStringLower(InitialPeerId(pubB)));

        using var store = OpenBound(root.Path, devLocal, rootLocal);
        var domain = store.CreateFirstTrustDomain();
        var peers = new PeerDirectory(memory: new StatePeerMemoryStore(store));
        var activeSessions = new List<ProtocolSessionSnapshot>();
        using var service = new TrustDomainService(
            store,
            () => activeSessions,
            () => new SessionDirectorySnapshot([]),
            peers.GetSnapshot,
            DeriveEd25519LikePublicKey,
            SignDet);

        // Remembered policy NEVER auto-upgrades to TrustedGrants or ActiveSessions (RememberedIsNotAuthenticated).
        peers.RememberPeer(peerB, "Shared Display Name");
        var afterRemember = service.GetSnapshot();
        Assert.Contains(peerB, afterRemember.RememberedPeers);
        Assert.Empty(afterRemember.TrustedGrants);
        Assert.Empty(afterRemember.ActiveSessions);

        // Enroll Peer A as a confirmed domain member.
        var admissionA = new StoredAdmission(
            Hex(0x11, 16), Hex(0x12, 16), store.GetSnapshot().LocalPeer, peerAHex, 1,
            Convert.ToHexStringLower(pubA), Hex(0x13, 32), Hex(0x14, 32), Hex(0x15, 16),
            1, new string('f', 16), Hex(0x00, 32), Confirmed: false);
        byte[] rootSigA = rootLocal.Sign(rootLocal.ReadPublicKey(), store.GetDomainEnrollmentMessage(admissionA));
        store.ConfirmLongTermAdmission(store.StageDomainAdmission(admissionA, rootSigA));
        peers.RememberPeer(peerA, "Shared Display Name");

        // Discovery observations: same display name with different ClaimedPeer, IP change, and candidate loss.
        var provider = TransportProviderId.Parse("transport.lan");
        Guid obsA;
        var caller = PluginInstanceId.New();
        using (var source = peers.OpenSource(provider))
        {
            source.Observe("slot-a", 1, TransportEndpoint.Parse("udp:192.168.1.10:51485"), "Shared Display Name", peerA);
            obsA = peers.GetSnapshot().Observations.Single(o => o.ClaimedPeer == peerA).Id;
            source.Observe("slot-spoof", 1, TransportEndpoint.Parse("udp:192.168.1.99:51485"), "Shared Display Name", peerB);
            Guid confirmId = peers.ConfirmTarget(caller, obsA);
            var confirmedTarget = peers.GetSnapshot().Targets.Single(t => t.ConfirmationId == confirmId);
            Assert.Equal(peerA, confirmedTarget.ExpectedPeer);

            // Peer A changes IP; spoofed same-name peer stays separate; confirmed target never swaps PeerId to peerB.
            source.Observe("slot-a", 2, TransportEndpoint.Parse("udp:192.168.1.44:51485"), "Shared Display Name", peerA);
            Assert.Equal(peerA, peers.GetSnapshot().Targets.Single(t => t.ConfirmationId == confirmId).ExpectedPeer);
            var snapDuringDiscovery = service.GetSnapshot();
            Assert.Equal(2, snapDuringDiscovery.ObservedCandidates.Count);
            var singleGrant = Assert.Single(snapDuringDiscovery.TrustedGrants);
            Assert.Equal(peerA, singleGrant.PeerId);
            Assert.Empty(snapDuringDiscovery.ActiveSessions);
        }

        // Source disposed -> candidates lost/withdrawn; Peer A's TrustedGrant is untouched!
        var snapAfterLoss = service.GetSnapshot();
        Assert.Empty(snapAfterLoss.ObservedCandidates);
        Assert.Equal(peerA, Assert.Single(snapAfterLoss.TrustedGrants).PeerId);
        Assert.Equal(domain.Id, snapAfterLoss.Domain!.DomainId);
    }

    [Fact]
    public void NoTransitiveTrustByDefault_And_DeterministicRejectionOfInvalidAuthorities()
    {
        using var rootA = new TempDir();
        using var rootForeign = new TempDir();
        using var dirIssuer = new TempDir();
        using var dirLeaf = new TempDir();
        using var dirTransitive = new TempDir();

        var localDev = CreateIdentity(rootA.Path);
        var localRoot = CreateIdentity(rootA.Path, domainRoot: true);
        using var storeA = OpenBound(rootA.Path, localDev, localRoot);
        var domainA = storeA.CreateFirstTrustDomain();

        var foreignDev = CreateIdentity(rootForeign.Path);
        var foreignRoot = CreateIdentity(rootForeign.Path, domainRoot: true);
        using var storeForeign = OpenBound(rootForeign.Path, foreignDev, foreignRoot);
        storeForeign.CreateFirstTrustDomain();

        byte[] issuerPub = CreateIdentity(dirIssuer.Path).Initialize();
        string issuerPeer = Convert.ToHexStringLower(InitialPeerId(issuerPub));
        byte[] leafPub = CreateIdentity(dirLeaf.Path).Initialize();
        string leafPeer = Convert.ToHexStringLower(InitialPeerId(leafPub));
        byte[] transitivePub = CreateIdentity(dirTransitive.Path).Initialize();
        string transitivePeer = Convert.ToHexStringLower(InitialPeerId(transitivePub));

        var admIssuer = new StoredAdmission(
            Hex(0x21, 16), Hex(0x22, 16), storeA.GetSnapshot().LocalPeer, issuerPeer, 1,
            Convert.ToHexStringLower(issuerPub), Hex(0x23, 32), Hex(0x24, 32), Hex(0x25, 16),
            1, new string('f', 16), Hex(0x00, 32), false);

        // Cross-domain root signature rejected.
        byte[] crossDomainSig = foreignRoot.Sign(foreignRoot.ReadPublicKey(), storeA.GetDomainEnrollmentMessage(admIssuer));
        Assert.Throws<InvalidOperationException>(() => storeA.StageDomainAdmission(admIssuer, crossDomainSig));

        // 3rd-peer / wrong localPeer rejected.
        var wrongLocal = admIssuer with { LocalPeer = storeForeign.GetSnapshot().LocalPeer };
        Assert.Throws<ArgumentException>(() => storeA.GetDomainEnrollmentMessage(wrongLocal));

        // Admit direct issuer B.
        var issuerEntry = storeA.StageDomainAdmission(
            admIssuer,
            localRoot.Sign(localRoot.ReadPublicKey(), storeA.GetDomainEnrollmentMessage(admIssuer)));
        storeA.ConfirmLongTermAdmission(issuerEntry);

        // Direct 1-hop delegation B -> C succeeds ONLY with both root delegation proof AND issuer proof.
        var admLeaf = admIssuer with
        {
            Instance = Hex(0x31, 16),
            LogicalSession = Hex(0x32, 16),
            RemotePeer = leafPeer,
            PublicKey = Convert.ToHexStringLower(leafPub),
            Authorization = Hex(0x35, 16),
        };
        byte[] leafIssuerSig = SignWithPub(issuerPub, storeA.GetDomainEnrollmentMessage(admLeaf));
        // Insufficient authority: issuer alone without root delegation proof cannot enroll C.
        Assert.Throws<InvalidOperationException>(() => storeA.StageDomainAdmission(admLeaf, leafIssuerSig));

        byte[] leafRootDelegationSig = localRoot.Sign(localRoot.ReadPublicKey(), storeA.GetDomainDelegationMessage(admLeaf, issuerPub));
        var leafEntry = storeA.StageDelegatedDomainAdmission(admLeaf, issuerPub, leafRootDelegationSig, leafIssuerSig);
        storeA.ConfirmLongTermAdmission(leafEntry);

        // NoTransitiveTrustByDefault: delegated peer C CANNOT act as an issuer for D!
        var admTransitive = admIssuer with
        {
            Instance = Hex(0x41, 16),
            LogicalSession = Hex(0x42, 16),
            RemotePeer = transitivePeer,
            PublicKey = Convert.ToHexStringLower(transitivePub),
            Authorization = Hex(0x45, 16),
        };
        Assert.Throws<InvalidOperationException>(() => storeA.GetDomainDelegationMessage(admTransitive, leafPub));

        // Concurrent revocation of issuer B before confirming a second leaf grant deterministically rejects late confirmation.
        var admLate = admTransitive with { Instance = Hex(0x51, 16), Authorization = Hex(0x55, 16) };
        var stagedLate = storeA.StageDelegatedDomainAdmission(
            admLate,
            issuerPub,
            localRoot.Sign(localRoot.ReadPublicKey(), storeA.GetDomainDelegationMessage(admLate, issuerPub)),
            SignWithPub(issuerPub, storeA.GetDomainEnrollmentMessage(admLate)));
        storeA.Revoke(PeerId.Parse(issuerPeer));
        Assert.Throws<InvalidOperationException>(() => storeA.ConfirmLongTermAdmission(stagedLate));
        Assert.Equal(domainA.Id, storeA.GetSnapshot().TrustDomain!.Id);
    }

    [Fact]
    public async Task CoreTrustPlugin_EnforcesReadOnlyUiProjection_GenerationScopedSubscription_And_CorruptedIdentityRetention()
    {
        using var root = new TempDir();
        var dev = CreateIdentity(root.Path);
        var trustRoot = CreateIdentity(root.Path, domainRoot: true);
        using (var store = OpenBound(root.Path, dev, trustRoot))
        {
            store.CreateFirstTrustDomain();
            var service = new TrustDomainService(store, derivePublicKey: DeriveEd25519LikePublicKey, signWithSeed: SignDet);
            var uiManifest = new PluginManifest
            {
                Id = PluginId.Parse("community.ui.viewer"),
                Publisher = "community.test",
                Version = "0.1.0",
                ApiRange = "^0.1.28",
                Roles = [PluginRole.Ui],
                ServiceDependencies =
                [
                    new(CapabilityId.Parse("trust.directory"), "^0.1.0"),
                    new(CapabilityId.Parse("trust.updates"), "^0.1.0"),
                ],
            };
            var received = System.Threading.Channels.Channel.CreateUnbounded<TrustDomainViewSnapshot>();
            var uiConsumer = new TestTrustUiConsumer(received);
            var host = new PluginRuntimeHost([new(TrustCorePlugin.Declaration, () => new TrustCorePlugin(service))]);
            host.RegisterExternal(new(uiManifest, () => uiConsumer));
            try
            {
                await host.InitializeAsync();
                await host.ActivateExternalAsync(uiManifest.Id);

                var initial = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(TrustProfileHealthState.Healthy, initial.Health);
                Assert.Equal(TrustBackupReminderState.PendingFirstBackup, initial.BackupReminder.State);

                // UI consumer cannot cast directory to writable store or ITrustRecoveryCommands, nor acquire IHostControl.
                Assert.False(uiConsumer.DirectoryService is ITrustRecoveryCommands);
                Assert.False(uiConsumer.DirectoryService is IDisposable);
                await Assert.ThrowsAsync<ServiceAccessException>(() =>
                    uiConsumer.PluginContext!.Services.AcquireAsync<ITrustRecoveryCommands>(
                        CapabilityId.Parse("trust.directory"), CancellationToken.None));

                // Mutating state pushes update to UI observer; deactivating UI stops subscription without stopping core.trust!
                service.DismissBackupReminder();
                TrustDomainViewSnapshot updated;
                do
                {
                    updated = await received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                } while (updated.BackupReminder.State != TrustBackupReminderState.Dismissed);

                var updatesProxy = uiConsumer.UpdatesLease!.Service;
                Assert.Equal(TrustSubscriptionState.Active, updatesProxy.GetStatus().State);
                await host.DeactivateExternalAsync(uiManifest.Id, CancellationToken.None);
                Assert.Throws<ServiceAccessException>(() => updatesProxy.GetStatus());
                Assert.Contains(host.Snapshots, s => s.Id.Value == "core.trust" && s.State == PluginRuntimeState.Initialized);
                Assert.Equal(TrustBackupReminderState.Dismissed, service.GetSnapshot().BackupReminder.State);
                service.NotifyExternalStateChanged();
                Assert.False(received.Reader.TryRead(out _));
            }
            finally
            {
                await host.ShutdownAsync(CancellationToken.None);
            }
        }

        // Corrupt existing identity.bin on disk -> OpenBoundOrDiagnostic preserves corrupt bytes and reports DiagnosticCorrupted!
        string identityPath = Path.Combine(root.Path, "nextcore2", "identity.bin");
        byte[] corruptedBytes = "MDI1corrupted-identity-material-do-not-overwrite"u8.ToArray();
        File.WriteAllBytes(identityPath, corruptedBytes);

        var (diagService, diagStore) = TrustDomainService.OpenBoundOrDiagnostic(
            root.Path, dev, InitialPeerId, trustRoot, VerifyDet, DeriveEd25519LikePublicKey, SignDet);
        try
        {
            Assert.Null(diagStore);
            Assert.Equal(corruptedBytes, File.ReadAllBytes(identityPath));
            var diagSnap = diagService.GetSnapshot();
            Assert.Equal(TrustProfileHealthState.DiagnosticCorrupted, diagSnap.Health);
            Assert.NotNull(diagSnap.DiagnosticCode);
            Assert.Empty(diagSnap.TrustedGrants);
            Assert.Throws<InvalidOperationException>(() => diagService.InitializeFirstTrustDomain());
            Assert.Equal(corruptedBytes, File.ReadAllBytes(identityPath));
        }
        finally
        {
            diagService.Dispose();
        }
    }

    [Fact]
    public void ConfigurationImportDoesNotGrantAuthority_And_PassphraseBackupEnforcesBoundedKdfAndSecretRedaction()
    {
        using var adminDir = new TempDir();
        using var peerDir = new TempDir();
        using var targetDir = new TempDir();

        using var adminStore = OpenBound(adminDir.Path);
        adminStore.CreateFirstTrustDomain();
        byte[] peerPub = CreateIdentity(peerDir.Path).Initialize();
        string peerHex = Convert.ToHexStringLower(InitialPeerId(peerPub));

        // Active 24h TemporaryAuthorization on peer is never serialized into TrustConfigurationDocumentSnapshot.
        var tempAuth = new TemporaryAuthorization(PeerId.Parse(peerHex), SessionId.Parse("temp-s1"), () => 1_000L);
        Assert.True(tempAuth.IsActive);

        using var adminService = new TrustDomainService(adminStore, derivePublicKey: DeriveEd25519LikePublicKey, signWithSeed: SignDet);
        Assert.Equal(TrustBackupReminderState.PendingFirstBackup, adminService.GetSnapshot().BackupReminder.State);

        const string secretText = "Correct-Horse-Battery-Staple-99!";
        using var pass = TrustSecretPassphrase.FromChars(secretText);
        Assert.Equal("[REDACTED]", pass.ToString());
        Assert.DoesNotContain(secretText, $"{pass}");

        // Reject out-of-budget KDF iterations.
        Assert.Throws<InvalidDataException>(() => adminService.ExportConfigurationBackup(pass, kdfIterations: 10_000));
        Assert.Throws<InvalidDataException>(() => adminService.ExportConfigurationBackup(pass, kdfIterations: 900_000));

        byte[] exported = adminService.ExportConfigurationBackup(pass, kdfIterations: TrustPassphraseBackup.MinKdfIterations);
        Assert.Equal(TrustBackupReminderState.Completed, adminService.GetSnapshot().BackupReminder.State);
        Assert.DoesNotContain(secretText, System.Text.Encoding.UTF8.GetString(exported));

        // Wrong passphrase fails closed without leaking either passphrase in exception text.
        const string wrongSecret = "Wrong-Passphrase-Never-Log-Me!";
        using var wrongPass = TrustSecretPassphrase.FromChars(wrongSecret);
        var error = Assert.Throws<InvalidDataException>(() => adminService.VerifyConfigurationBackup(exported, wrongPass));
        Assert.DoesNotContain(secretText, error.Message);
        Assert.DoesNotContain(wrongSecret, error.Message);

        var verified = adminService.VerifyConfigurationBackup(exported, pass);
        Assert.Empty(verified.Peers);
        Assert.Empty(verified.Grants);

        // ConfigurationImportDoesNotGrantAuthority: importing configuration on a non-admin member profile with the same domain
        // NEVER grants LocalIsDomainAdmin or mints live TrustedGrants!
        // Create a remote snapshot with peerHex and stage/commit on adminStore after revoking/checking non-admin store.
        var remoteRoot = CreateIdentity(adminDir.Path, domainRoot: true);
        var remoteConfig = new TrustConfigurationSnapshot(
            1, peerHex, 5, adminStore.GetSnapshot().TrustDomain!,
            [new TrustConfigurationPeer(Hex(0x61, 32), 1, Hex(0x62, 32), "Laptop")],
            [new TrustConfigurationGrant(Hex(0x61, 32), adminStore.GetSnapshot().TrustDomain!.AuthorityPeer, 1, Hex(0x00, 32))],
            []);
        byte[] remoteEnvelope = TrustPassphraseBackup.WrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            pass,
            TrustPassphraseBackup.MinKdfIterations,
            derived => TrustConfigurationBackup.Seal(remoteConfig, derived, msg => remoteRoot.Sign(remoteRoot.ReadPublicKey(), msg)));

        // Non-admin store without trustRoot has LocalIsDomainAdmin == false; even after staging/previewing, it NEVER gains root authority.
        var targetDev = CreateIdentity(targetDir.Path);
        using var nonAdminStore = NextCoreStateStore.Open(targetDir.Path);
        using var nonAdminService = new TrustDomainService(nonAdminStore);
        Assert.False(nonAdminService.GetRecoverability().LocalIsDomainAdmin);
        Assert.Throws<InvalidOperationException>(() => nonAdminService.StageConfigurationBackupImport(remoteEnvelope, pass));
        Assert.False(nonAdminService.GetRecoverability().LocalIsDomainAdmin);
        Assert.Empty(nonAdminService.GetSnapshot().TrustedGrants);

        // Even on the domain store itself, committing a configuration import ONLY records PendingConfigurationReview, NEVER TrustedGrants!
        var staged = adminService.StageConfigurationBackupImport(remoteEnvelope, pass);
        Assert.Equal(TrustImportDispositionKind.PendingReview, staged.Diff.Disposition);
        Assert.Single(staged.Diff.PendingReviewPeers);
        var pending = adminService.CommitConfigurationBackupImport(staged);
        Assert.Single(pending.PendingPeers);
        Assert.Empty(adminService.GetSnapshot().TrustedGrants);
    }

    [Fact]
    public async Task NonExportableKeyIsNotCloned_StageDiffConflictPreservesRevocations_And_ConsentedChannelTransferWorks()
    {
        using var adminDir = new TempDir();
        using var oldPhoneDir = new TempDir();
        using var replacementPhoneDir = new TempDir();
        using var revokedPeerDir = new TempDir();

        var adminDev = CreateIdentity(adminDir.Path);
        var adminRoot = CreateIdentity(adminDir.Path, domainRoot: true);
        using var adminStore = OpenBound(adminDir.Path, adminDev, adminRoot);
        var domain = adminStore.CreateFirstTrustDomain();
        using var adminService = new TrustDomainService(adminStore, derivePublicKey: DeriveEd25519LikePublicKey, signWithSeed: SignDet);

        using var pass = TrustSecretPassphrase.FromChars("Recovery-Vault-Passphrase-2026!");
        var bundleV1 = adminService.RegisterOrRotateRecoveryBundle(pass, TrustPassphraseBackup.MinKdfIterations);
        Assert.Equal(1, bundleV1.Descriptor.RecoveryRevision);
        Assert.Equal(TrustRecoverabilityKind.ConfigurationAndIdentityRecovery, adminService.GetRecoverability().Kind);
        Assert.True(adminService.GetRecoverability().CanRecoverExistingDomain);

        // Rotate recovery bundle -> revision 2 invalidates bundleV1!
        var bundleV2 = adminService.RegisterOrRotateRecoveryBundle(pass, TrustPassphraseBackup.MinKdfIterations);
        Assert.Equal(2, bundleV2.Descriptor.RecoveryRevision);
        Assert.NotEqual(bundleV1.Descriptor.RecoveryPublicKeyHex, bundleV2.Descriptor.RecoveryPublicKeyHex);

        // NonExportableKeyIsNotCloned: old phone's non-exportable identity is never exported; replacement phone generates
        // a brand-new bound identity and authorizes that new public key via bundleV2!
        byte[] oldPhonePub = CreateIdentity(oldPhoneDir.Path).Initialize();
        byte[] newPhonePub = CreateIdentity(replacementPhoneDir.Path).Initialize();
        Assert.NotEqual(oldPhonePub, newPhonePub);
        var newPhonePeer = PeerId.Parse(Convert.ToHexStringLower(InitialPeerId(newPhonePub)));
        var localPeer = PeerId.Parse(adminStore.GetSnapshot().LocalPeer);

        var claim = new TrustPreparedRecoveryClaim(
            Hex(0x71, 16), Hex(0x72, 16), localPeer, newPhonePeer, 1,
            Convert.ToHexStringLower(newPhonePub), Hex(0x73, 32), Hex(0x74, 32), Hex(0x75, 16),
            1, new string('f', 16), Hex(0x00, 32));

        // Stale bundleV1 is rejected; attempting to reuse the recovery key itself as device key is rejected!
        Assert.Throws<InvalidDataException>(() =>
            adminService.AuthorizeNewBoundKeyWithRecoveryBundle(bundleV1.EncryptedEnvelope, pass, claim));
        Assert.Throws<InvalidOperationException>(() =>
            adminService.AuthorizeNewBoundKeyWithRecoveryBundle(
                bundleV2.EncryptedEnvelope,
                pass,
                claim with { NewBoundPublicKeyHex = bundleV2.Descriptor.RecoveryPublicKeyHex }));

        var recoveredGrant = adminService.AuthorizeNewBoundKeyWithRecoveryBundle(bundleV2.EncryptedEnvelope, pass, claim);
        Assert.Equal(newPhonePeer, recoveredGrant.PeerId);
        Assert.Equal(Convert.ToHexStringLower(newPhonePub), recoveredGrant.PublicKeyHex);
        Assert.NotEqual(Convert.ToHexStringLower(oldPhonePub), recoveredGrant.PublicKeyHex);
        Assert.Equal(2, recoveredGrant.RecoveryRevision);

        // Revoking recovery credentials blocks any further recovery admission.
        adminService.RevokeRecoveryCredentials(expectedRecoveryRevision: 2);
        Assert.False(adminService.GetRecoverability().HasActiveRecoveryAuthority);

        // Stage / Diff / Conflict: known newer local revocation CANNOT be overwritten by an older snapshot!
        byte[] revokedPub = CreateIdentity(revokedPeerDir.Path).Initialize();
        string revokedHex = Convert.ToHexStringLower(InitialPeerId(revokedPub));
        var revokedPeer = PeerId.Parse(revokedHex);
        adminStore.Revoke(revokedPeer);

        var olderRemoteSnapshot = new TrustConfigurationSnapshot(
            1, newPhonePeer.Value, 10, domain,
            [new TrustConfigurationPeer(revokedHex, 1, Convert.ToHexStringLower(revokedPub), "Revoked Tablet"),
             new TrustConfigurationPeer(Hex(0x81, 32), 1, Hex(0x82, 32), "Unverified Peer")],
            [new TrustConfigurationGrant(revokedHex, domain.AuthorityPeer, 1, Hex(0x00, 32))],
            []);
        byte[] olderRemoteEnvelope = TrustPassphraseBackup.WrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            pass,
            TrustPassphraseBackup.MinKdfIterations,
            derived => TrustConfigurationBackup.Seal(olderRemoteSnapshot, derived, msg => adminRoot.Sign(adminRoot.ReadPublicKey(), msg)));

        var stagedDiff = adminService.StageConfigurationBackupImport(olderRemoteEnvelope, pass);
        Assert.Contains(revokedPeer, stagedDiff.Diff.PreservedLocalRevocations);
        Assert.Contains(revokedPeer, stagedDiff.Diff.ConflictingPeers);
        Assert.DoesNotContain(revokedPeer, stagedDiff.Diff.PendingReviewPeers);
        Assert.Contains(PeerId.Parse(Hex(0x81, 32)), stagedDiff.Diff.PendingReviewPeers);

        // Simulated mid-flight write failure during CommitConfigurationBackupImport leaves prior trusted state intact on disk!
        string stateNewDir = Path.Combine(adminDir.Path, "nextcore2", "state.json.new");
        Directory.CreateDirectory(stateNewDir);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => adminService.CommitConfigurationBackupImport(stagedDiff));
        }
        finally
        {
            Directory.Delete(stateNewDir);
        }
        adminService.Dispose();
        adminStore.Dispose();

        using var reopenedStore = OpenBound(adminDir.Path, adminDev, adminRoot);
        using var reopenedService = new TrustDomainService(reopenedStore, derivePublicKey: DeriveEd25519LikePublicKey, signWithSeed: SignDet);
        Assert.Null(reopenedService.GetSnapshot().PendingConfigurationReview);
        Assert.Contains(revokedPeer, reopenedService.GetSnapshot().RevokedPeers);

        // CO17 explicit-consent encrypted cross-device transfer over IChannelFactory:
        var sessionId = SessionId.Parse("session-co17");
        var pipe = new InMemoryBackupChannelFactory(sessionId);
        Assert.Equal(0, pipe.OpenedCount); // Ordinary trust operations opened zero transfer channels.

        byte[] configBytes = reopenedService.ExportConfigurationBackup(pass, TrustPassphraseBackup.MinKdfIterations);
        var consent = reopenedService.AuthorizeCrossDeviceTransfer(sessionId, TrustTransferPayloadKind.ConfigurationBackup);

        // Reject plaintext / unsealed bytes before opening channel.
        var badConsent = reopenedService.AuthorizeCrossDeviceTransfer(sessionId, TrustTransferPayloadKind.ConfigurationBackup);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reopenedService.SendEncryptedBackupAsync(pipe, badConsent, "plaintext-json-forbidden"u8.ToArray(), CancellationToken.None));
        Assert.Equal(0, pipe.OpenedCount);

        // Reject receive without explicit user acceptance.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopenedService.ReceiveEncryptedBackupAsync(pipe, TrustTransferPayloadKind.ConfigurationBackup, userAcceptedReceive: false, CancellationToken.None));

        await reopenedService.SendEncryptedBackupAsync(pipe, consent, configBytes, CancellationToken.None);
        // Single-use consent cannot be replayed.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopenedService.SendEncryptedBackupAsync(pipe, consent, configBytes, CancellationToken.None));

        byte[] receivedBytes = await reopenedService.ReceiveEncryptedBackupAsync(
            pipe, TrustTransferPayloadKind.ConfigurationBackup, userAcceptedReceive: true, CancellationToken.None);
        Assert.Equal(configBytes, receivedBytes);
    }

    [Fact]
    public void NewDomainDoesNotInheritOldRights_LeaveOldDomainAndInitializeNewDomainIsAtomicAndLocalOnly()
    {
        using var targetDir = new TempDir();
        using var otherPeerInADir = new TempDir();
        using var memberDir = new TempDir();

        var targetDev = CreateIdentity(targetDir.Path);
        var targetRoot = CreateIdentity(targetDir.Path, domainRoot: true);
        using var targetStore = OpenBound(targetDir.Path, targetDev, targetRoot);
        var domainA = targetStore.CreateFirstTrustDomain();

        // Separate peer store still belonging to Domain A (simulates another A device that must NOT be wiped).
        var otherADev = CreateIdentity(otherPeerInADir.Path);
        var otherARoot = CreateIdentity(otherPeerInADir.Path, domainRoot: true);
        using var otherAStore = OpenBound(otherPeerInADir.Path, otherADev, otherARoot);
        var otherADomain = otherAStore.CreateFirstTrustDomain();

        byte[] memberPub = CreateIdentity(memberDir.Path).Initialize();
        string memberHex = Convert.ToHexStringLower(InitialPeerId(memberPub));
        var admInA = new StoredAdmission(
            Hex(0x91, 16), Hex(0x92, 16), targetStore.GetSnapshot().LocalPeer, memberHex, 1,
            Convert.ToHexStringLower(memberPub), Hex(0x93, 32), Hex(0x94, 32), Hex(0x95, 16),
            1, new string('f', 16), Hex(0x00, 32), false);
        targetStore.ConfirmLongTermAdmission(targetStore.StageDomainAdmission(
            admInA, targetRoot.Sign(targetRoot.ReadPublicKey(), targetStore.GetDomainEnrollmentMessage(admInA))));

        var admOnOtherA = admInA with { LocalPeer = otherAStore.GetSnapshot().LocalPeer, Instance = Hex(0x96, 16), Authorization = Hex(0x97, 16) };
        otherAStore.ConfirmLongTermAdmission(otherAStore.StageDomainAdmission(
            admOnOtherA, otherARoot.Sign(otherARoot.ReadPublicKey(), otherAStore.GetDomainEnrollmentMessage(admOnOtherA))));

        var liveSessions = new List<ProtocolSessionSnapshot>();
        using var targetService = new TrustDomainService(
            targetStore,
            () => liveSessions,
            () => new SessionDirectorySnapshot([]),
            derivePublicKey: DeriveEd25519LikePublicKey,
            signWithSeed: SignDet);

        using var passA = TrustSecretPassphrase.FromChars("Old-Domain-A-Paper-Code-Secret!");
        var oldPaperBundleA = targetService.RegisterOrRotateRecoveryBundle(passA, TrustPassphraseBackup.MinKdfIterations);
        byte[] oldConfigBackupA = targetService.ExportConfigurationBackup(passA, TrustPassphraseBackup.MinKdfIterations);

        // 1. Active session blocks domain reset.
        liveSessions.Add(new ProtocolSessionSnapshot(
            new ProtocolSessionBinding(
                PeerId.Parse(targetStore.GetSnapshot().LocalPeer),
                PeerId.Parse(memberHex),
                SessionId.Parse("active-s1"),
                ConnectionId.New(),
                ExecutionGeneration.From(1)),
            ProtocolSessionPhase.Authenticated,
            []));
        var blockedConfirm = targetService.PrepareLeaveOldDomainConfirmation(domainA.Id);
        Assert.Throws<InvalidOperationException>(() => targetService.LeaveOldDomainAndInitializeNewDomain(blockedConfirm));
        liveSessions.Clear();

        // 2. Simulated mid-flight state.json.new I/O failure rolls back atomically: Domain A and grants stay intact!
        string stateNewObstruction = Path.Combine(targetDir.Path, "nextcore2", "state.json.new");
        Directory.CreateDirectory(stateNewObstruction);
        try
        {
            var failConfirm = targetService.PrepareLeaveOldDomainConfirmation(domainA.Id);
            Assert.Throws<UnauthorizedAccessException>(() => targetService.LeaveOldDomainAndInitializeNewDomain(failConfirm));
        }
        finally
        {
            Directory.Delete(stateNewObstruction);
        }
        Assert.Equal(domainA.Id, targetService.GetSnapshot().Domain!.DomainId);
        Assert.Single(targetService.GetSnapshot().TrustedGrants);

        // 3. Explicit LeaveOldDomainAndInitializeNewDomain creates brand-new Domain B with ZERO inherited rights!
        var validConfirm = targetService.PrepareLeaveOldDomainConfirmation(domainA.Id);
        var domainB = targetService.LeaveOldDomainAndInitializeNewDomain(validConfirm);
        Assert.NotEqual(domainA.Id, domainB.DomainId);
        Assert.NotEqual(domainA.PublicKey, domainB.RootPublicKeyHex);
        Assert.Empty(targetService.GetSnapshot().TrustedGrants);
        Assert.Empty(targetService.GetSnapshot().RememberedPeers);
        Assert.False(targetService.GetRecoverability().HasActiveRecoveryAuthority);
        Assert.Equal(TrustBackupReminderState.PendingFirstBackup, targetService.GetSnapshot().BackupReminder.State);

        // NewDomainDoesNotInheritOldRights: Domain B root key cannot sign valid enrollment for an existing Domain A store!
        var forgedForOtherA = admOnOtherA with { Instance = Hex(0x98, 16), Authorization = Hex(0x99, 16), GrantRevision = 2 };
        byte[] signedByNewRootB = targetRoot.Sign(targetRoot.ReadPublicKey(), otherAStore.GetDomainEnrollmentMessage(forgedForOtherA));
        Assert.Throws<InvalidOperationException>(() => otherAStore.StageDomainAdmission(forgedForOtherA, signedByNewRootB));

        // Old Domain A paper/recovery bundle & old config backup cannot take over or import into Domain B!
        var claimInB = new TrustPreparedRecoveryClaim(
            Hex(0xa1, 16), Hex(0xa2, 16),
            PeerId.Parse(targetStore.GetSnapshot().LocalPeer), PeerId.Parse(memberHex), 1,
            Convert.ToHexStringLower(memberPub), Hex(0xa3, 32), Hex(0xa4, 32), Hex(0xa5, 16),
            1, new string('f', 16), Hex(0x00, 32));
        Assert.Throws<InvalidOperationException>(() =>
            targetService.AuthorizeNewBoundKeyWithRecoveryBundle(oldPaperBundleA.EncryptedEnvelope, passA, claimInB));
        Assert.Throws<InvalidDataException>(() =>
            targetService.VerifyConfigurationBackup(oldConfigBackupA, passA));

        // Other Domain A device was NOT remotely wiped!
        Assert.Equal(otherADomain.Id, otherAStore.GetSnapshot().TrustDomain!.Id);
        Assert.Single(otherAStore.GetSnapshot().Admissions!, a => a.Confirmed && a.RemotePeer == memberHex);
    }

    private sealed class TestTrustUiConsumer(Channel<TrustDomainViewSnapshot> snapshots) : IPlugin, ITrustSnapshotObserver
    {
        public IPluginContext? PluginContext { get; private set; }
        public IServiceLease<ITrustDomainDirectory>? DirectoryLease { get; private set; }
        public IServiceLease<ITrustUpdates>? UpdatesLease { get; private set; }
        public ITrustDomainDirectory? DirectoryService => DirectoryLease?.Service;

        public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            PluginContext = context;
            DirectoryLease = await context.Services.AcquireAsync<ITrustDomainDirectory>(
                CapabilityId.Parse("trust.directory"), cancellationToken);
            UpdatesLease = await context.Services.AcquireAsync<ITrustUpdates>(
                CapabilityId.Parse("trust.updates"), cancellationToken);
            UpdatesLease.Service.Subscribe(this);
        }

        public void OnSnapshot(TrustDomainViewSnapshot snapshot) => snapshots.Writer.TryWrite(snapshot);

        public async Task ReleaseAsync(CancellationToken cancellationToken)
        {
            if (UpdatesLease is not null) await UpdatesLease.DisposeAsync();
            if (DirectoryLease is not null) await DirectoryLease.DisposeAsync();
        }
    }

    private sealed class InMemoryBackupChannelFactory(SessionId sessionId) : IChannelFactory
    {
        private readonly Channel<ReadOnlyMemory<byte>> _wire = System.Threading.Channels.Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        public int OpenedCount { get; private set; }

        public Task<IChannelLease> OpenAsync(
            ChannelId channel,
            CapabilityId purpose,
            ChannelFlowDirection direction,
            CancellationToken cancellationToken)
        {
            OpenedCount++;
            return Task.FromResult<IChannelLease>(new Lease(sessionId, channel, _wire));
        }

        public Task<IChannelMessageLease> OpenMessagesAsync(
            ChannelId channel,
            CapabilityId purpose,
            ChannelFlowDirection direction,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private sealed class Lease(
            SessionId sessionId,
            ChannelId channelId,
            Channel<ReadOnlyMemory<byte>> wire) : IChannelLease
        {
            public BusinessInstanceId OwnerId { get; } = BusinessInstanceId.New();
            public SessionId SessionId => sessionId;
            public ChannelId ChannelId => channelId;
            public ExecutionGeneration Generation => ExecutionGeneration.From(1);

            public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) =>
                wire.Writer.WriteAsync(payload.ToArray(), cancellationToken).AsTask();

            public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) =>
                wire.Reader.ReadAllAsync(cancellationToken);

            public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "modi-trust-core-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
