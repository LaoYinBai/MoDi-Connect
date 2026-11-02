using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;
using MoDi.Plugin.Hosting;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class PluginCompanionTests
{
    private static readonly CapabilityId Capability = CapabilityId.Parse("community.example");
    private static readonly PluginId Companion = PluginId.Parse("community.companion");
    private static PluginManifest Manifest(PluginDeployment deployment) => new() {
        Id = PluginId.Parse("community.local"), Publisher = "test", Version = "1.0.0", ApiRange = "*", Deployment = deployment,
        Roles = [PluginRole.Business], RemoteRequirements = [new(Capability, "^1.0.0", Companion)] };

    [Fact]
    public void Single_end_never_requests_remote_installation_and_missing_capability_is_not_ready()
    {
        var plan = PluginCompanionPlanner.Plan(Manifest(PluginDeployment.SingleEnd), []);
        Assert.Empty(plan.InstallCandidates); Assert.Single(plan.MissingCapabilities); Assert.False(plan.IsReady);
    }
    [Fact]
    public void Negotiated_compatible_capability_satisfies_requirement_without_matching_plugin_id()
    {
        var plan = PluginCompanionPlanner.Plan(Manifest(PluginDeployment.Coordinated), [new(Capability, "1.4.0")]);
        Assert.True(plan.IsReady); Assert.Empty(plan.InstallCandidates);
        var missing = PluginCompanionPlanner.Plan(Manifest(PluginDeployment.Coordinated), [new(Capability, "2.0.0")]);
        Assert.Equal(Companion, Assert.Single(missing.InstallCandidates));
    }
    [Fact]
    public void Multiple_missing_requirements_for_same_companion_produce_one_suggestion_not_an_install()
    {
        var manifest = Manifest(PluginDeployment.Coordinated) with {
            RemoteRequirements = [new(Capability, "^1.0.0", Companion), new(CapabilityId.Parse("community.other"), "^1.0.0", Companion)] };
        var plan = PluginCompanionPlanner.Plan(manifest, []);
        Assert.Equal(2, plan.MissingCapabilities.Count); Assert.Single(plan.InstallCandidates);
    }
    [Fact]
    public async Task Snapshot_reconciles_late_publication_and_withdrawal_instead_of_latching_install_ready()
    {
        var binding = Binding(); var published = false;
        await using var manager = new PluginCompanionCoordinator(_ => true,
            (origin, _, _, _) => Task.FromResult(new PluginImportReview(Guid.NewGuid(), Companion.Value, "1.0.0", "test", origin, new string('a', 64),
                new(PluginRiskReviewStatus.NoKnownRisk, "fixture", "test.1", []), [], false)),
            (_, _, _) => Task.FromResult(OperationResult.Success()), getLocalCapabilities: () => published ? [new(Capability, "1.0.0")] : []);
        var id = Guid.NewGuid(); await manager.ReceiveAsync(id, binding, Companion, "https://github.com/community/plugin", [new(Capability, "^1.0.0", Companion)], default);
        await manager.RespondAsync(id, true, default); await manager.ConfirmInstallAsync(id, true, default);
        Assert.Equal(PluginCompanionPhase.AwaitingCapability, Assert.Single(await manager.GetSnapshotsAsync(default)).Phase);
        published = true; Assert.Equal(PluginCompanionPhase.Ready, Assert.Single(await manager.GetSnapshotsAsync(default)).Phase);
        published = false; Assert.Equal(PluginCompanionPhase.AwaitingCapability, Assert.Single(await manager.GetSnapshotsAsync(default)).Phase);
    }
    private static ProtocolSessionBinding Binding() => new(PeerId.Parse("local"), PeerId.Parse("peer"), SessionId.Parse("session"),
        ConnectionId.New(), ExecutionGeneration.From(1));
    private sealed class Harness
    {
        public bool Authenticated = true;
        public int Downloads, Installs;
        public string ReviewedId = Companion.Value;
        public TaskCompletionSource? Entered, Continue;
        public bool IgnoreCancellation;
        public CancellationToken Owner;
        public readonly PluginImportReview Review = new(Guid.NewGuid(), Companion.Value, "1.0.0", "test",
            "https://github.com/community/plugin", new string('a', 64), new(PluginRiskReviewStatus.NoKnownRisk, "test-only", "test.1", []), [], false);
        public PluginCompanionCoordinator Create(TimeProvider? clock = null) => new(_ => Authenticated, async (source, current, owner, token) => {
            Downloads++; Owner = owner; Entered?.TrySetResult();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, owner);
            if (Continue != null) { if (IgnoreCancellation) await Continue.Task; else await Continue.Task.WaitAsync(linked.Token); }
            token.ThrowIfCancellationRequested(); Assert.True(current()); return Review with { PluginId = ReviewedId };
        }, (id, accepted, token) => {
            token.ThrowIfCancellationRequested(); if (accepted) Installs++; return Task.FromResult(OperationResult.Success("test"));
        }, clock);
    }
    private static Task<PluginCompanionSnapshot> Receive(PluginCompanionCoordinator coordinator, ProtocolSessionBinding binding, Guid? id = null) =>
        coordinator.ReceiveAsync(id ?? Guid.NewGuid(), binding, Companion, "https://github.com/community/plugin",
            [new(Capability, "^1.0.0", Companion)], CancellationToken.None);
    [Fact]
    public async Task Remote_request_needs_two_local_decisions_and_actual_capability_not_install_success()
    {
        var h = new Harness(); await using var c = h.Create(); var binding = Binding(); var request = await Receive(c, binding);
        Assert.Equal(PluginCompanionPhase.AwaitingConsent, request.Phase); Assert.Equal(0, h.Downloads);
        Assert.Equal(PluginCompanionPhase.AwaitingConsent, (await c.ConfirmInstallAsync(request.RequestId, true, default)).Phase);
        Assert.Equal(0, h.Installs);
        Assert.Equal(PluginCompanionPhase.AwaitingConfirmation, (await c.RespondAsync(request.RequestId, true, default)).Phase);
        Assert.Equal(1, h.Downloads); Assert.Equal(0, h.Installs);
        Assert.Equal(PluginCompanionPhase.AwaitingCapability, (await c.ConfirmInstallAsync(request.RequestId, true, default)).Phase);
        await c.RefreshLocalCapabilitiesAsync(binding, [new(Capability, "2.0.0")], default);
        Assert.Equal(PluginCompanionPhase.AwaitingCapability, (await c.GetSnapshotsAsync(default)).Single().Phase);
        await c.RefreshLocalCapabilitiesAsync(binding, [new(Capability, "1.5.0")], default);
        Assert.Equal(PluginCompanionPhase.Ready, (await c.GetSnapshotsAsync(default)).Single().Phase);
        await c.ConfirmInstallAsync(request.RequestId, true, default); Assert.Equal(1, h.Installs);
        h.Authenticated = false; Assert.Equal(PluginCompanionPhase.Revoked, (await c.GetSnapshotsAsync(default)).Single().Phase);
    }
    [Fact]
    public async Task Unauthenticated_revoked_or_replayed_context_never_installs()
    {
        var h = new Harness { Authenticated = false }; await using var c = h.Create(); var binding = Binding();
        await Assert.ThrowsAsync<ServiceAccessException>(() => Receive(c, binding)); Assert.Equal(0, h.Downloads);
        h.Authenticated = true; var request = await Receive(c, binding);
        Assert.Equal(request.RequestId, (await Receive(c, binding, request.RequestId)).RequestId);
        await Assert.ThrowsAnyAsync<Exception>(() => Receive(c, binding with { ConnectionGeneration = ExecutionGeneration.From(2) }, request.RequestId));
        await c.RespondAsync(request.RequestId, true, default); h.Authenticated = false;
        Assert.Equal(PluginCompanionPhase.Revoked, (await c.ConfirmInstallAsync(request.RequestId, true, default)).Phase);
        Assert.True(h.Owner.IsCancellationRequested); Assert.Equal(0, h.Installs);
    }
    [Fact]
    public async Task Cancel_and_shutdown_cancel_download_and_wait_for_its_real_completion()
    {
        var h = new Harness { Entered = new(), Continue = new() }; var c = h.Create(); var request = await Receive(c, Binding());
        var pending = c.RespondAsync(request.RequestId, true, default); await h.Entered.Task;
        var cancel = await c.CancelAsync(request.RequestId, default);
        Assert.Equal(PluginCompanionPhase.Cancelled, cancel.Phase); await pending;
        Assert.Equal(0, h.Installs); await c.DisposeAsync(); Assert.True(h.Owner.IsCancellationRequested);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Receive(c, Binding()));
    }
    [Fact]
    public async Task Wrong_package_from_source_is_rejected_before_execution_and_decline_never_downloads()
    {
        var h = new Harness { ReviewedId = "community.wrong" }; await using var c = h.Create();
        var request = await Receive(c, Binding());
        Assert.Equal(PluginCompanionPhase.Failed, (await c.RespondAsync(request.RequestId, true, default)).Phase);
        Assert.Equal(0, h.Installs);
        var other = await Receive(c, Binding()); Assert.Equal(PluginCompanionPhase.Declined, (await c.RespondAsync(other.RequestId, false, default)).Phase);
        Assert.Equal(1, h.Downloads);
    }
    private sealed class ManualClock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }
    [Fact]
    public async Task Expiry_revokes_the_review_owner_and_forbids_late_confirmation()
    {
        var clock = new ManualClock(); var h = new Harness(); await using var c = h.Create(clock); var request = await Receive(c, Binding());
        await c.RespondAsync(request.RequestId, true, default); clock.Ticks += TimeSpan.FromMinutes(11).Ticks;
        Assert.Equal(PluginCompanionPhase.Expired, (await c.ConfirmInstallAsync(request.RequestId, true, default)).Phase);
        Assert.True(h.Owner.IsCancellationRequested); Assert.Equal(0, h.Installs);
    }
    [Fact]
    public async Task Shutdown_does_not_claim_completion_until_noncooperative_operation_has_exited()
    {
        var h = new Harness { Entered = new(), Continue = new(), IgnoreCancellation = true }; var c = h.Create(); var request = await Receive(c, Binding());
        var pending = c.RespondAsync(request.RequestId, true, default); await h.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cleanup = c.DisposeAsync().AsTask(); Assert.False(cleanup.IsCompleted);
        h.Continue.SetResult(); await cleanup.WaitAsync(TimeSpan.FromSeconds(5)); await pending;
        Assert.Equal(0, h.Installs);
    }
    [Fact]
    public async Task Cancellation_is_request_owned_and_does_not_stop_another_peer_request()
    {
        var h = new Harness(); await using var c = h.Create(); var a = await Receive(c, Binding()); var b = await Receive(c, Binding());
        await c.CancelAsync(a.RequestId, default); await c.RespondAsync(b.RequestId, true, default);
        Assert.Equal(PluginCompanionPhase.AwaitingCapability, (await c.ConfirmInstallAsync(b.RequestId, true, default)).Phase); Assert.Equal(1, h.Installs);
    }
    [Fact]
    public async Task Local_paths_and_over_budget_requests_are_not_remote_install_sources()
    {
        var h = new Harness(); await using var c = h.Create();
        await Assert.ThrowsAsync<ArgumentException>(() => c.ReceiveAsync(Guid.NewGuid(), Binding(), Companion, "local:import",
            [new(Capability, "^1.0.0", Companion)], default));
        for (var i = 0; i < 32; i++) await Receive(c, Binding());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Receive(c, Binding())); Assert.Equal(0, h.Downloads);
    }
    [Fact]
    public async Task Native_session_revocation_drains_only_its_exact_binding_and_revokes_issued_nonce_owner()
    {
        var h = new Harness(); await using var c = h.Create(); var binding = Binding(); var a = await Receive(c, binding);
        var b = await Receive(c, Binding()); await c.RespondAsync(a.RequestId, true, default);
        var token = h.Owner; await c.RevokeBindingAsync(binding, default); Assert.True(token.IsCancellationRequested);
        Assert.Equal(PluginCompanionPhase.Revoked, (await c.ConfirmInstallAsync(a.RequestId, true, default)).Phase);
        Assert.Equal(PluginCompanionPhase.AwaitingConfirmation, (await c.RespondAsync(b.RequestId, true, default)).Phase);
    }
    [Fact]
    public async Task Already_published_local_capability_does_not_trigger_redundant_installation()
    {
        await using var c = new PluginCompanionCoordinator(_ => true, (_, _, _, _) => throw new Exception("Must not download"),
            (_, _, _) => throw new Exception("Must not install"), getLocalCapabilities: () => [new(Capability, "1.2.0")]);
        Assert.Equal(PluginCompanionPhase.Ready, (await Receive(c, Binding())).Phase);
    }
    [Fact]
    public async Task Late_session_cleanup_is_idempotent_after_management_shutdown_and_cannot_reopen_requests()
    {
        var h = new Harness(); var c = h.Create(); var binding = Binding(); await Receive(c, binding);
        await c.DisposeAsync(); await c.RevokeBindingAsync(binding, default); await c.RevokeBindingAsync(binding, default);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Receive(c, binding)); Assert.Equal(0, h.Downloads);
    }
}
