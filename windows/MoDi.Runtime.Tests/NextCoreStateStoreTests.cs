using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class NextCoreStateStoreTests
{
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
    private sealed class TestRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "modi-nc2-state-" + Guid.NewGuid().ToString("N"));
        public TestRoot() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
