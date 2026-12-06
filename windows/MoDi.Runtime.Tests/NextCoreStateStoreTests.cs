using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.State;
using MoDi.Peers;
using MoDi.App.Contracts.Peers;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class NextCoreStateStoreTests
{
    [Fact]
    public void Older_backup_from_the_same_remote_source_cannot_replace_the_pending_review()
    {
        using var dir = new TestRoot();
        // The isolated fixture exercises state ordering with a deterministic signing callback.
        ProtectedLocalIdentity Identity(bool domainRoot = false) =>
            new(dir.Path, seed => seed.ToArray(), bytes => bytes.ToArray(), SHA256.HashData,
                (_, message) => SHA512.HashData(message.Span), trustDomainRoot: domainRoot);
        var root = Identity(domainRoot: true);
        NextCoreStateStore Open() => NextCoreStateStore.OpenBound(dir.Path, Identity(), SHA256.HashData, root,
            (_, message, signature) => SHA512.HashData(message).AsSpan().SequenceEqual(signature));
        byte[] key = RandomNumberGenerator.GetBytes(32);
        TrustConfigurationSnapshot remote;
        byte[] Seal(TrustConfigurationSnapshot snapshot) =>
            TrustConfigurationBackup.Seal(snapshot, key, message => root.Sign(root.ReadPublicKey(), message));
        using (var store = Open())
        {
            store.CreateFirstTrustDomain();
            remote = store.CaptureTrustConfiguration() with { SourcePeer = new('a', 64), SourceRevision = 12 };
            store.CommitTrustConfigurationImport(store.StageTrustConfigurationImport(Seal(remote), key));
        }

        using var reopened = Open();
        var older = remote with { SourceRevision = 11 };
        Assert.Equal(TrustImportDisposition.StaleSource, reopened.PreviewTrustConfiguration(older).Disposition);
        Assert.Throws<InvalidOperationException>(() => reopened.StageTrustConfigurationImport(Seal(older), key));
        Assert.Equal(12, reopened.GetSnapshot().PendingTrustImport!.SourceRevision);
        Assert.Equal(TrustImportDisposition.PendingVerification,
            reopened.PreviewTrustConfiguration(older with { SourcePeer = new('b', 64) }).Disposition);
    }

    [Fact]
    public void Pake_budget_is_scoped_to_the_registration_and_survives_restart()
    {
        using var root = new TestRoot();
        string registration = Hex('1', 32), other = Hex('2', 32);
        string old;
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            Assert.False(store.TryReservePakeAttempt(registration, Hex('9', 32), Hex('3', 32), 1_000));
            old = store.BeginPakeVerification(registration, 1_000, 1_100, 2);
            string independent = store.BeginPakeVerification(other, 1_000, 1_100, 1);
            Assert.True(store.TryReservePakeAttempt(registration, old, Hex('3', 32), 1_001));
            Assert.False(store.TryReservePakeAttempt(registration, old, Hex('3', 32), 1_002));
            Assert.True(store.TryReservePakeAttempt(other, independent, Hex('3', 32), 1_002));
            Assert.Throws<InvalidOperationException>(() => store.BeginPakeVerification(registration, 1_003, 1_200, 2));
        }
        using var reopened = NextCoreStateStore.Open(root.Path);
        Assert.True(reopened.TryReservePakeAttempt(registration, old, Hex('4', 32), 1_004));
        Assert.False(reopened.TryReservePakeAttempt(registration, old, Hex('5', 32), 1_005));
        Assert.False(reopened.TryReservePakeAttempt(registration, old, Hex('5', 32), 1_100));
        Assert.Throws<InvalidOperationException>(() => reopened.BeginPakeVerification(registration, 1_099, 1_120, 1));
        string renewed = reopened.BeginPakeVerification(registration, 1_100, 1_200, 1);
        Assert.NotEqual(old, renewed);
        Assert.False(reopened.TryReservePakeAttempt(registration, old, Hex('5', 32), 1_101));
        Assert.True(reopened.TryReservePakeAttempt(registration, renewed, Hex('5', 32), 1_101));
    }

    [Fact]
    public async Task Qr_consumption_has_one_owner_and_preserves_the_outcome_on_reopen()
    {
        using var root = new TestRoot();
        var first = new QrInvitationUse(Hex('1', 32), Hex('2'), Hex('3', 32), Hex('4'), 1, 1_120);
        var other = first with { VerifiedPeer = Hex('5'), Attempt = Hex('6', 32), BindingDigest = Hex('7') };
        QrInvitationUse accepted, denied;
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            var outcomes = await Task.WhenAll(
                Task.Run(() => store.TryConsumeQrInvitation(first, 1_100)),
                Task.Run(() => store.TryConsumeQrInvitation(other, 1_100)));
            Assert.Single(outcomes, outcome => outcome);
            (accepted, denied) = outcomes[0] ? (first, other) : (other, first);
        }
        using var reopened = NextCoreStateStore.Open(root.Path);
        Assert.True(reopened.TryConsumeQrInvitation(accepted, 1_105));
        Assert.False(reopened.TryConsumeQrInvitation(denied, 1_105));
        Assert.False(reopened.TryConsumeQrInvitation(accepted with { Mode = 2 }, 1_105));
        Assert.False(reopened.TryConsumeQrInvitation(accepted, 1_120));
        var next = accepted with { InvitationId = Hex('8', 32), ExpiresAt = 1_240 };
        Assert.True(reopened.TryConsumeQrInvitation(next, 1_121));
        Assert.False(reopened.TryConsumeQrInvitation(accepted, 1_105));
        reopened.Revoke(PeerId.Parse(next.VerifiedPeer));
        Assert.False(reopened.TryConsumeQrInvitation(next, 1_122));
        Assert.Null(reopened.GetSnapshot().Admissions);
    }

    [Fact]
    public void Pending_admission_survives_restart_and_only_its_live_owner_can_confirm()
    {
        using var root = new TestRoot();
        StoredAdmission admission = SampleAdmission();
        AdmissionJournalEntry pending;
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            Assert.Equal(1, store.GetSnapshot().SchemaVersion);
            pending = store.StageLongTermAdmission(admission);
            Assert.Equal(2, store.GetSnapshot().SchemaVersion);
            Assert.False(Assert.Single(store.GetSnapshot().Admissions!).Confirmed);
            long revision = store.GetSnapshot().Revision;
            store.StageLongTermAdmission(admission);
            Assert.Equal(revision, store.GetSnapshot().Revision);
            Assert.Empty(store.GetSnapshot().Peers);
            Assert.Throws<InvalidOperationException>(() => store.StageLongTermAdmission(admission with { PermissionDigest = Hex('8') }));
        }
        using (var reopened = NextCoreStateStore.Open(root.Path))
        {
            Assert.False(Assert.Single(reopened.GetSnapshot().Admissions!).Confirmed);
            Assert.Throws<InvalidOperationException>(() => reopened.ConfirmLongTermAdmission(pending));
            Assert.Throws<InvalidOperationException>(() => reopened.StageLongTermAdmission(admission));
            var next = admission with { Instance = Hex('8', 32), LogicalSession = Hex('9', 32), Authorization = Hex('a', 32) };
            var live = reopened.StageLongTermAdmission(next);
            reopened.ConfirmLongTermAdmission(live);
            Assert.True(reopened.GetSnapshot().Admissions!.Single(x => x.Instance == next.Instance).Confirmed);
            Assert.Empty(reopened.GetSnapshot().Peers);
            Assert.Throws<InvalidOperationException>(() => reopened.StageLongTermAdmission(next with
            {
                Instance = Hex('b', 32), Authorization = Hex('c', 32), PublicKey = Hex('d')
            }));
        }
    }

    [Fact]
    public void Revoking_peer_removes_journal_authority_and_refuses_late_confirmation()
    {
        using var root = new TestRoot();
        var staged = SampleAdmission();
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            var pending = store.StageLongTermAdmission(staged);
            store.Revoke(PeerId.Parse(staged.RemotePeer));
            Assert.Throws<InvalidOperationException>(() => store.ConfirmLongTermAdmission(pending));
            Assert.Empty(store.GetSnapshot().Admissions!);
        }
        using var reopened = NextCoreStateStore.Open(root.Path);
        Assert.Throws<InvalidOperationException>(() => reopened.StageLongTermAdmission(staged));
        Assert.Empty(reopened.GetSnapshot().Admissions!);
    }

    [Fact]
    public void Failed_confirmation_keeps_only_the_last_committed_pending_record()
    {
        using var root = new TestRoot();
        string staging = Path.Combine(root.Path, "nextcore2", "state.json.new");
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            var pending = store.StageLongTermAdmission(SampleAdmission());
            Directory.CreateDirectory(staging);
            Assert.Throws<UnauthorizedAccessException>(() => store.ConfirmLongTermAdmission(pending));
            Assert.Throws<InvalidOperationException>(() => store.GetSnapshot());
        }
        Directory.Delete(staging);
        using var reopened = NextCoreStateStore.Open(root.Path);
        Assert.False(Assert.Single(reopened.GetSnapshot().Admissions!).Confirmed);
    }

    private static string Hex(char value, int count = 64) => new(value, count);
    private static StoredAdmission SampleAdmission() => new(Hex('1', 32), Hex('2', 32), Hex('3'), Hex('4'), 1,
        Hex('5'), Hex('6'), Hex('7'), Hex('8', 32), 1, Hex('f', 16), Hex('9'), false);

    [Fact]
    public void Cleanup_block_survives_restart_and_does_not_consume_or_reset_another_scope()
    {
        using var root = new TestRoot(); var peer = PeerId.Parse("remote"); var provider = TransportProviderId.Parse("transport.lan");
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            store.Remember(peer, null); store.BeginManualRecovery("connection.audio", peer, provider); store.BeginManualRecovery("connection.file", peer, provider);
            store.BlockRecoveryForCleanup("connection.audio"); Assert.Null(store.TryReserveAttempt("connection.audio")); Assert.NotNull(store.TryReserveAttempt("connection.file"));
        }
        using var reopened = NextCoreStateStore.Open(root.Path); Assert.Null(reopened.TryReserveAttempt("connection.audio"));
        reopened.StopRecovery("connection.audio"); reopened.Revoke(peer); reopened.Remember(peer, null);
        Assert.Throws<InvalidOperationException>(() => reopened.BeginManualRecovery("connection.audio", peer, provider));
        Assert.Equal(RecoveryPhase.CleanupBlocked, reopened.GetSnapshot().Recoveries.Single(item => item.Scope == "connection.audio").Phase);
        Assert.Equal(1, reopened.GetSnapshot().Recoveries.Single(item => item.Scope == "connection.file").Attempts);
    }
    [Fact]
    public void Peer_commands_use_durable_policy_and_restart_does_not_restore_discovery_or_grant_trust()
    {
        using var root = new TestRoot(); var peer = PeerId.Parse("remote");
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            var directory = new PeerDirectory(memory: new StatePeerMemoryStore(store)); directory.RememberPeer(peer, "Phone");
            store.BeginManualRecovery("connection.primary", peer, TransportProviderId.Parse("transport.lan")); directory.RevokePeer(peer);
            Assert.Equal(RecoveryPhase.Revoked, Assert.Single(store.GetSnapshot().Recoveries).Phase);
            directory.RememberPeer(peer, "Late observation");
            Assert.Equal("Phone", Assert.Single(store.GetSnapshot().Peers).Alias);
            Assert.Throws<InvalidOperationException>(() => store.BeginManualRecovery("connection.new", peer, TransportProviderId.Parse("transport.lan")));
            using var source = directory.OpenSource(TransportProviderId.Parse("transport.lan"));
            source.Observe("one", 1, TransportEndpoint.Parse("opaque:new-address"), "Phone", peer);
            Assert.Equal(PeerTrustState.Revoked, Assert.Single(directory.GetSnapshot().Peers).Trust); directory.Close();
        }
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            var directory = new PeerDirectory(memory: new StatePeerMemoryStore(store)); var facts = directory.GetSnapshot();
            Assert.Equal(PeerTrustState.Revoked, Assert.Single(facts.Peers).Trust); Assert.Empty(facts.Observations); Assert.Empty(facts.Targets);
        }
    }
    [Fact]
    public void Failed_policy_commit_does_not_publish_false_in_memory_revocation()
    {
        using var root = new TestRoot(); using var store = NextCoreStateStore.Open(root.Path); var directory = new PeerDirectory(memory: new StatePeerMemoryStore(store));
        var peer = PeerId.Parse("remote"); directory.RememberPeer(peer, "Phone"); Directory.CreateDirectory(Path.Combine(root.Path, "nextcore2", "state.json.new"));
        Assert.Throws<UnauthorizedAccessException>(() => directory.RevokePeer(peer));
        Assert.Throws<InvalidOperationException>(() => directory.GetSnapshot());
    }
    [Fact]
    public void Successful_attempt_ends_cycle_and_old_process_token_has_no_authority()
    {
        using var root = new TestRoot(); RecoveryAttempt old; var peer = PeerId.Parse("remote"); var provider = TransportProviderId.Parse("transport.lan");
        using (var store = NextCoreStateStore.Open(root.Path)) { store.Remember(peer, "Phone"); store.BeginManualRecovery("connection.primary", peer, provider); old = store.TryReserveAttempt("connection.primary")!; }
        using var reopened = NextCoreStateStore.Open(root.Path); var current = reopened.TryReserveAttempt("connection.primary")!;
        Assert.Throws<InvalidOperationException>(() => reopened.CompleteAttempt(old, true)); reopened.CompleteAttempt(current, true);
        Assert.Null(reopened.TryReserveAttempt("connection.primary")); Assert.False(reopened.TryClaimExhaustedNotification("connection.primary"));
    }
    [Fact]
    public void Interrupted_initial_commit_preserves_identity_and_committed_file_wins_over_later_stage()
    {
        using var root = new TestRoot(); string original;
        using (var store = NextCoreStateStore.Open(root.Path)) original = store.GetSnapshot().LocalPeer;
        var file = Path.Combine(root.Path, "nextcore2", "state.json"); var temporary = file + ".new";
        File.Move(file, temporary); using (var store = NextCoreStateStore.Open(root.Path)) Assert.Equal(original, store.GetSnapshot().LocalPeer);
        var valid = File.ReadAllText(file); File.WriteAllText(temporary, valid.Replace(original, "uncommitted-other-identity"));
        using (var store = NextCoreStateStore.Open(root.Path)) Assert.Equal(original, store.GetSnapshot().LocalPeer);
        Assert.False(File.Exists(temporary));
    }
    [Fact]
    public void Malformed_fields_cannot_default_to_trust_or_reset_notification_state()
    {
        using var root = new TestRoot(); using (var store = NextCoreStateStore.Open(root.Path)) store.Remember(PeerId.Parse("remote"), "Phone");
        var file = Path.Combine(root.Path, "nextcore2", "state.json"); var valid = File.ReadAllText(file);
        string[] invalid = [ valid.Replace("\"policy\":\"Remembered\"", "\"unknown\":\"Remembered\""),
            valid.Replace("\"revision\":2", "\"revision\":2,\"revision\":2"), valid.Replace("\"revision\":2", "\"revision\":2.0"),
            valid.Replace("\"peers\":[{", "\"peers\":[null,{"), valid.Replace("\"policy\":\"Remembered\"", "\"policy\":0") ];
        foreach (var raw in invalid) { Assert.NotEqual(valid, raw); File.WriteAllText(file, raw); Assert.Throws<InvalidDataException>(() => NextCoreStateStore.Open(root.Path)); Assert.Equal(raw, File.ReadAllText(file)); }
        File.WriteAllText(file, valid); using var restored = NextCoreStateStore.Open(root.Path); Assert.Single(restored.GetSnapshot().Peers);
    }
    [Fact]
    public void First_identity_is_stable_and_no_legacy_data_or_activity_is_imported()
    {
        using var root = new TestRoot(); File.WriteAllText(Path.Combine(root.Path, "paired-device.json"), "legacy remains untouched");
        string identity;
        using (var store = NextCoreStateStore.Open(root.Path)) { identity = store.GetSnapshot().LocalPeer; Assert.Empty(store.GetSnapshot().Peers); }
        using (var store = NextCoreStateStore.Open(root.Path)) Assert.Equal(identity, store.GetSnapshot().LocalPeer);
        Assert.Equal("legacy remains untouched", File.ReadAllText(Path.Combine(root.Path, "paired-device.json")));
        var raw = File.ReadAllText(Path.Combine(root.Path, "nextcore2", "state.json"));
        Assert.DoesNotContain("session", raw, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("running", raw, StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public void Corrupt_or_missing_existing_identity_does_not_silently_regenerate()
    {
        using var root = new TestRoot(); using (NextCoreStateStore.Open(root.Path)) { }
        var path = Path.Combine(root.Path, "nextcore2", "state.json"); var valid = File.ReadAllText(path);
        File.WriteAllText(path, "{bad json"); Assert.Throws<InvalidDataException>(() => NextCoreStateStore.Open(root.Path)); Assert.Equal("{bad json", File.ReadAllText(path));
        File.WriteAllText(path, valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":99")); Assert.Throws<InvalidDataException>(() => NextCoreStateStore.Open(root.Path));
        File.Delete(path); Assert.Throws<InvalidDataException>(() => NextCoreStateStore.Open(root.Path)); Assert.False(File.Exists(path));
    }
    [Fact]
    public void Recovery_budget_is_persisted_before_attempt_and_restart_cannot_reset_it()
    {
        using var root = new TestRoot(); var peer = PeerId.Parse("remote"); var provider = TransportProviderId.Parse("transport.lan");
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            using var store = NextCoreStateStore.Open(root.Path);
            if (attempt == 1) { store.Remember(peer, "Phone"); store.BeginManualRecovery("connection.primary", peer, provider); }
            Assert.NotNull(store.TryReserveAttempt("connection.primary"));
            Assert.Equal(attempt, Assert.Single(store.GetSnapshot().Recoveries).Attempts);
            // Simulate exit before a result, not a graceful successful handshake.
        }
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            Assert.Null(store.TryReserveAttempt("connection.primary")); Assert.True(store.TryClaimExhaustedNotification("connection.primary"));
            Assert.False(store.TryClaimExhaustedNotification("connection.primary"));
        }
        using (var store = NextCoreStateStore.Open(root.Path)) Assert.False(store.TryClaimExhaustedNotification("connection.primary"));
    }
    [Fact]
    public void Stop_revocation_and_stale_attempt_cannot_restart_or_complete_another_cycle()
    {
        using var root = new TestRoot(); using var store = NextCoreStateStore.Open(root.Path); var peer = PeerId.Parse("remote"); var provider = TransportProviderId.Parse("community.wan");
        store.Remember(peer, "Phone"); store.BeginManualRecovery("connection.primary", peer, provider); var old = store.TryReserveAttempt("connection.primary")!;
        store.StopRecovery("connection.primary"); Assert.Null(store.TryReserveAttempt("connection.primary"));
        store.BeginManualRecovery("connection.primary", peer, provider); var current = store.TryReserveAttempt("connection.primary")!;
        Assert.Throws<InvalidOperationException>(() => store.CompleteAttempt(old, true)); store.Revoke(peer);
        Assert.Throws<InvalidOperationException>(() => store.CompleteAttempt(current, true)); Assert.Null(store.TryReserveAttempt("connection.primary"));
        Assert.Throws<InvalidOperationException>(() => store.BeginManualRecovery("connection.primary", peer, provider));
        store.Remember(peer, "Phone"); Assert.Null(store.TryReserveAttempt("connection.primary"));
    }
    [Fact]
    public void Exclusive_owner_and_failed_write_preserve_last_committed_state()
    {
        using var root = new TestRoot(); long revision;
        using (var store = NextCoreStateStore.Open(root.Path))
        {
            revision = store.GetSnapshot().Revision; Assert.ThrowsAny<IOException>(() => NextCoreStateStore.Open(root.Path));
            Directory.CreateDirectory(Path.Combine(root.Path, "nextcore2", "state.json.new"));
            Assert.Throws<UnauthorizedAccessException>(() => store.Remember(PeerId.Parse("remote"), "Phone"));
            Assert.Throws<InvalidOperationException>(() => store.GetSnapshot());
        }
        Directory.Delete(Path.Combine(root.Path, "nextcore2", "state.json.new"));
        using var reopened = NextCoreStateStore.Open(root.Path); Assert.Equal(revision, reopened.GetSnapshot().Revision); Assert.Empty(reopened.GetSnapshot().Peers);
    }

    [Fact]
    public void Abandoned_half_initialized_and_unbonded_legacy_uuid_roots_are_quarantined_and_reset_safely()
    {
        using var debrisRoot = new TestRoot();
        string debrisNextCore = Path.Combine(debrisRoot.Path, "nextcore2");
        Directory.CreateDirectory(debrisNextCore);
        File.WriteAllBytes(Path.Combine(debrisNextCore, "identity.bin.created"), "MDI1"u8.ToArray());
        ProtectedLocalIdentity OpenId(string p) =>
            new(p, b => b.ToArray(), b => b.ToArray(), SHA256.HashData, (_, m) => SHA512.HashData(m.Span));
        using (var recovered = NextCoreStateStore.OpenBound(debrisRoot.Path, OpenId(debrisRoot.Path), SHA256.HashData))
        {
            Assert.Equal(64, recovered.GetSnapshot().LocalPeer.Length);
        }
        Assert.Single(Directory.GetDirectories(debrisRoot.Path, "nextcore2.abandoned-*"));

        using var legacyRoot = new TestRoot();
        string legacyUuid;
        using (var unbound = NextCoreStateStore.Open(legacyRoot.Path))
        {
            legacyUuid = unbound.GetSnapshot().LocalPeer;
            Assert.True(Guid.TryParseExact(legacyUuid, "D", out _));
        }
        using (var bound = NextCoreStateStore.OpenBound(legacyRoot.Path, OpenId(legacyRoot.Path), SHA256.HashData))
        {
            Assert.NotEqual(legacyUuid, bound.GetSnapshot().LocalPeer);
            Assert.Equal(64, bound.GetSnapshot().LocalPeer.Length);
        }
        Assert.Single(Directory.GetDirectories(legacyRoot.Path, "nextcore2.abandoned-*"));
    }

    private sealed class TestRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "modi-nc2-state-" + Guid.NewGuid().ToString("N"));
        public TestRoot() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
