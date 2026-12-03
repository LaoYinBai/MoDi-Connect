using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Peers;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class ConfirmedConnectionTests
{
    [Fact]
    public async Task Retained_reconnect_uses_only_the_verified_endpoint_and_revocation_blocks_all_new_calls()
    {
        var f = new Fixture(false); await f.Host.InitializeAsync();
        var confirmation = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        var first = await f.Control.ConnectAsync(f.Caller, confirmation, default);
        Assert.Throws<ServiceAccessException>(() => f.Control.RetainAuthenticatedTarget(f.Caller, confirmation, first));
        f.Directory.RememberPeer(first.GetSnapshot().Binding.ExpectedPeer, null);
        f.Source.Dispose(); // Discovery may expire while the user is still granting capture consent.
        var retained = f.Control.RetainAuthenticatedTarget(f.Caller, confirmation, first);
        await first.CloseAsync(default); f.Probe.Wire = new();
        var next = await f.Control.ConnectRetainedAsync(f.Caller, retained, default);
        Assert.Equal(ConnectionIntent.TrustedReconnect, f.Probe.LastRequest!.Intent);
        Assert.Equal("remote", f.Probe.LastRequest.ExpectedPeer!.Value.Value);
        Assert.Equal("opaque:target", f.Probe.LastRequest.Endpoint.Value);
        f.Directory.RevokePeer(PeerId.Parse("remote"));
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Control.ConnectRetainedAsync(f.Caller, retained, default));
        Assert.Equal(2, f.Probe.Connects); await f.Host.ShutdownAsync(default);
    }

    [Fact]
    public async Task Remembered_peer_does_not_make_temporary_or_unclassified_sessions_eligible_for_retained_recovery()
    {
        foreach (var mode in new ProtocolAuthorizationMode?[] { null, ProtocolAuthorizationMode.Temporary })
        {
            var f = new Fixture(false); await f.Host.InitializeAsync(); f.Protocol.Mode = mode;
            var confirmation = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
            var session = await f.Control.ConnectAsync(f.Caller, confirmation, default);
            f.Directory.RememberPeer(session.GetSnapshot().Binding.ExpectedPeer, null);
            Assert.Null(session.GetLongTermPeer());
            Assert.Throws<ServiceAccessException>(() => f.Control.RetainAuthenticatedTarget(f.Caller, confirmation, session));
            Assert.Equal(ProtocolSessionPhase.Authenticated, session.GetSnapshot().Phase);
            await f.Host.ShutdownAsync(default);
        }
    }

    [Fact]
    public async Task Explicit_unknown_peer_uses_protocol_identity_before_creating_two_party_session()
    {
        var f = new Fixture(false); await f.Host.InitializeAsync();
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        var session = await f.Control.ConnectAsync(f.Caller, target, default);
        Assert.Equal("remote", session.GetSnapshot().Binding.ExpectedPeer.Value);
        Assert.Equal(f.Probe.LastRequest!.Generation, f.Protocol.LastAdmission!.AttemptGeneration);
        Assert.Equal(1, f.Probe.Connects);
        await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Cancellation_at_final_authority_check_closes_the_admitted_session()
    {
        var f = new Fixture(false);
        await f.Host.InitializeAsync();
        using var caller = new CancellationTokenSource();
        f.Protocol.AfterOpen = caller.Cancel;
        try
        {
            var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Control.ConnectAsync(f.Caller, target, caller.Token));
            Assert.Equal(1, f.Probe.Wire.Closes);
            Assert.Empty(f.SessionControl.GetProtocolSessions());
        }
        finally { await f.Host.ShutdownAsync(default); }
    }

    [Fact]
    public async Task Claimed_peer_constrains_admission_and_cannot_skip_the_proof()
    {
        var f = new Fixture(); await f.Host.InitializeAsync();
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        f.Protocol.AdmissionAvailable = false;
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(0, f.Probe.Connects);

        f.Protocol.AdmissionAvailable = true;
        f.Protocol.AdmittedPeer = PeerId.Parse("another");
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(PeerId.Parse("remote"), f.Protocol.LastAdmission?.ExpectedPeer);
        Assert.Empty(f.SessionControl.GetProtocolSessions());
        await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Unknown_identity_or_missing_admission_never_creates_topology_or_probes_a_transport()
    {
        var f = new Fixture(false); await f.Host.InitializeAsync(); f.Protocol.AdmissionAvailable = false;
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ListenAsync(f.Caller, f.Probe.Descriptor.Id, (_, _) => Task.CompletedTask, default));
        Assert.Equal(0, f.Probe.Connects); Assert.Equal(0, f.Probe.Listens); Assert.Empty(f.SessionControl.GetProtocolSessions());
        await f.Host.ShutdownAsync(default);
    }

    [Fact]
    public async Task Artifact_load_failure_is_reported_before_any_transport_effect()
    {
        var f = new Fixture();
        await f.Host.InitializeAsync();
        f.Protocol.Failure = new(PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED");
        try
        {
            var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
            var connect = await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, target, default));
            var listen = await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ListenAsync(f.Caller, f.Probe.Descriptor.Id, (_, _) => Task.CompletedTask, default));
            var invite = await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ReadInvitationAsync(f.Caller, "opaque", default));
            Assert.Equal(f.Protocol.Failure.Diagnostic, connect.Code);
            Assert.Equal(connect.Code, listen.Code);
            Assert.Equal(connect.Code, invite.Code);
            Assert.Equal(0, f.Probe.Connects + f.Probe.Listens + f.Protocol.Reads);
            Assert.Empty(f.SessionControl.GetProtocolSessions());
        }
        finally { await f.Host.ShutdownAsync(default); }
    }
    [Fact]
    public async Task Shutdown_during_first_identity_admission_drains_its_wire_without_creating_a_session()
    {
        var f = new Fixture(false); await f.Host.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Protocol.BeforeAdmission = async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); };
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        var connecting = f.Control.ConnectAsync(f.Caller, target, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(f.SessionControl.GetProtocolSessions());
        await f.Host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting); Assert.Equal(1, f.Probe.Wire.Closes);
    }
    [Fact]
    public async Task Failed_admission_drains_its_provisional_reader_before_closing_the_wire()
    {
        var f = new Fixture(false); await f.Host.InitializeAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var readerLifetime = new CancellationTokenSource();
        Task? reader = null;
        f.Probe.Wire.WaitForReader = entered;
        f.Probe.Wire.ReaderDrained = drained;
        f.Protocol.RunAdmission = async usage =>
        {
            reader = Task.Run(async () =>
            {
                try { await foreach (var _ in usage.ReceiveAsync(readerLifetime.Token)) { } }
                catch (OperationCanceledException) { }
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidDataException("Admission refused");
        };
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => f.Control.ConnectAsync(f.Caller, target, default)
                .WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, f.Probe.Wire.Closes);
            Assert.True(drained.Task.IsCompletedSuccessfully);
        }
        finally
        {
            await readerLifetime.CancelAsync();
            if (reader is not null) await reader;
            await f.Host.ShutdownAsync(default);
        }
    }

    [Fact]
    public async Task Foreign_admission_is_not_released_and_failed_identity_never_allocates_a_session()
    {
        var f = new Fixture(false); await f.Host.InitializeAsync(); f.Protocol.ForeignAdmission = true;
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(0, f.Protocol.AdmissionCloses); Assert.Empty(f.SessionControl.GetProtocolSessions());
        await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Authorized_listener_authenticates_unknown_peer_and_stopping_listener_preserves_transferred_session()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); using var stop = new CancellationTokenSource();
        var delivered = new TaskCompletionSource<ProtocolSessionOwner>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = f.Control.ListenAsync(f.Caller, f.Probe.Descriptor.Id, (session, _) => { delivered.SetResult(session); return Task.CompletedTask; }, stop.Token);
        var session = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Control.ListenAsync(f.Caller, f.Probe.Descriptor.Id, (_, _) => Task.CompletedTask, default));
        Assert.Equal(1, f.Probe.Listens); Assert.Equal(0, f.Probe.Connects);
        await stop.CancelAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
        Assert.Equal(ProtocolSessionPhase.Authenticated, session.GetSnapshot().Phase); Assert.Equal(0, f.Probe.Wire.Closes);
        await f.Host.ShutdownAsync(default); Assert.Equal(1, f.Probe.Wire.Closes);
    }
    [Fact]
    public async Task Only_live_owner_exact_confirmation_connects_and_stale_or_foreign_targets_make_zero_calls()
    {
        var f = new Fixture(); await f.Host.InitializeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(f.Caller, Guid.NewGuid(), default));
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(PluginInstanceId.New(), target, default)); Assert.Equal(0, f.Probe.Connects);
        var session = await f.Control.ConnectAsync(f.Caller, target, default);
        Assert.Equal(ProtocolSessionPhase.Authenticated, session.GetSnapshot().Phase); Assert.Equal(1, f.Probe.Connects);
        f.Source.Dispose(); await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(f.Caller, target, default)); Assert.Equal(1, f.Probe.Connects);
        await f.Host.ShutdownAsync(default); Assert.Equal(1, f.Probe.Wire.Closes);
    }
    [Fact]
    public async Task Missing_protocol_capability_rejects_before_any_active_transport_operation()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); f.Protocol.Available = false;
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(0, f.Probe.Connects); Assert.Empty(f.SessionControl.GetProtocolSessions()); await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Revoked_target_after_transport_return_closes_only_new_wire_and_never_authenticates()
    {
        var f = new Fixture(); await f.Host.InitializeAsync();
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        f.Probe.BeforeReturn = token => { f.Source.Dispose(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<Exception>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(1, f.Probe.Wire.Closes); Assert.Empty(f.SessionControl.GetProtocolSessions()); await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Shutdown_cancels_pending_confirmed_dispatch_without_authenticating_a_late_target()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        f.Probe.BeforeReturn = async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); };
        var connecting = f.Control.ConnectAsync(f.Caller, target, default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await f.Host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5)); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Empty(f.SessionControl.GetProtocolSessions());
    }
    [Fact]
    public async Task Invitation_consumer_uses_approved_profile_without_connecting_and_releases_only_issuer_scope()
    {
        var f = new Fixture(); await f.Host.InitializeAsync();
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ReadInvitationAsync(f.Caller, "opaque", default)); Assert.Equal(0, f.Protocol.Reads);
        f.Protocol.Invitations = true;
        foreach (string invalid in new[] { new string('a', 65_537), new string('中', 21_846), "\uD800" })
            await Assert.ThrowsAsync<ArgumentException>(() => f.Control.ReadInvitationAsync(f.Caller, invalid, default));
        Assert.Equal(0, f.Protocol.Reads);
        var parsed = await f.Control.ReadInvitationAsync(f.Caller, "opaque", default); Assert.Equal("remote", parsed.ExpectedPeer.Value);
        await using (var invitation = await f.Control.CreateInvitationAsync(f.Caller, PeerId.Parse("local"), parsed.Endpoints, default))
        { Assert.Equal("opaque", invitation.Document.Presentation); Assert.Equal(0, f.Protocol.IssuerReleases); }
        Assert.Equal(1, f.Protocol.IssuerReleases);
        var confirmed = await f.Control.ConfirmInvitationAsync(f.Caller, "opaque", parsed.Endpoints.Single(), default);
        Assert.Contains(f.Directory.GetSnapshot().Targets, item => item.ConfirmationId == confirmed && item.OwnerId == f.Caller && item.ExpectedPeer == parsed.ExpectedPeer);
        Assert.Equal(0, f.Probe.Connects); Assert.Empty(f.SessionControl.GetProtocolSessions());
        f.Protocol.Expired = true; await Assert.ThrowsAsync<InvalidDataException>(() => f.Control.ReadInvitationAsync(f.Caller, "opaque", default));
        await f.Host.ShutdownAsync(default);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmed_invitation_reaches_only_its_provisional_protocol_owner(bool qrOnly)
    {
        var f = new Fixture();
        await f.Host.InitializeAsync();
        f.Protocol.Invitations = true;
        f.Protocol.QrOnly = qrOnly;
        if (qrOnly)
        {
            var observation = Assert.Single(f.Directory.GetSnapshot().Observations);
            var direct = f.Directory.ConfirmTarget(f.Caller, observation.Id);
            await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, direct, default));
            f.Directory.ClearTarget(f.Caller, direct);
        }
        var parsed = await f.Control.ReadInvitationAsync(f.Caller, "opaque", default);
        var id = await f.Control.ConfirmInvitationAsync(f.Caller, "opaque", parsed.Endpoints.Single(), default);
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Control.ConnectAsync(f.Caller, id, default));
        await Assert.ThrowsAsync<ServiceAccessException>(() => f.Control.ConnectInvitationAsync(f.Caller, id, "other", default));
        Assert.Equal(0, f.Probe.Connects);
        IProtocolInvitationAdmissionUsage? owner = null;
        f.Protocol.RunAdmission = usage => {
            owner = Assert.IsAssignableFrom<IProtocolInvitationAdmissionUsage>(usage);
            Assert.Equal("opaque", owner.GetInvitationPresentation());
            return Task.CompletedTask;
        };
        await f.Control.ConnectInvitationAsync(f.Caller, id, "opaque", default);
        Assert.Equal(1, f.Probe.Connects);
        Assert.Null(Assert.IsAssignableFrom<IProtocolInvitationAdmissionUsage>(owner).GetInvitationPresentation());
        await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Incompatible_protocol_feature_contracts_are_refused_before_parsing_or_connecting()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); f.Protocol.Invitations = true; f.Protocol.ContractVersion = "2.0.0";
        var target = f.Directory.ConfirmTarget(f.Caller, f.Directory.GetSnapshot().Observations.Single().Id);
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ReadInvitationAsync(f.Caller, "opaque", default));
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.ConnectAsync(f.Caller, target, default));
        Assert.Equal(0, f.Protocol.Reads); Assert.Equal(0, f.Probe.Connects); await f.Host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Invitation_preview_works_while_session_capability_is_unavailable()
    {
        var f = new Fixture();
        await f.Host.InitializeAsync();
        try
        {
            var provider = f.Probe.Descriptor.Id;
            f.Protocol.InvitationPreview = true;
            f.Protocol.Failure = new(PluginFailureCode.Incompatible, "TEST_NO_SESSIONS");
            var parsed = await f.Control.ReadInvitationAsync(f.Caller, "opaque", default);
            Assert.Equal("remote", parsed.ExpectedPeer.Value);
            await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() =>
                f.Control.ConfirmInvitationAsync(f.Caller, "opaque", parsed.Endpoints.Single(), default));
            await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() =>
                f.Control.PrepareInvitationAsync(f.Caller, PeerId.Parse("local"), [provider], default));
            Assert.Equal(1, f.Protocol.Reads);
            Assert.Equal(0, f.Probe.Preparations + f.Probe.Connects);
            Assert.Empty(f.Directory.GetSnapshot().Targets);
        }
        finally { await f.Host.ShutdownAsync(default); }
    }

    [Fact]
    public async Task Local_group_or_listener_preparation_requires_approved_invitation_capability_before_native_effects()
    {
        var f = new Fixture(); await f.Host.InitializeAsync(); var provider = f.Probe.Descriptor.Id;
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => f.Control.PrepareInvitationAsync(f.Caller, PeerId.Parse("local"), [provider], default));
        Assert.Equal(0, f.Probe.Preparations); f.Protocol.Invitations = true;
        await using (var invitation = await f.Control.PrepareInvitationAsync(f.Caller, PeerId.Parse("local"), [provider], default)) Assert.Equal("opaque", invitation.Document.Presentation);
        Assert.Equal(1, f.Probe.Preparations); Assert.Equal(0, f.Probe.Connects); await f.Host.ShutdownAsync(default);
    }
    private sealed class Fixture
    {
        internal readonly PeerDirectory Directory = new(); internal readonly PeerDirectory.Source Source;
        internal readonly PluginInstanceId Caller = PluginInstanceId.New(); internal readonly Protocol Protocol = new();
        internal readonly Probe Probe = new(); internal readonly SessionDirectoryPlugin SessionControl;
        internal readonly ConfirmedConnectionDispatcher Control; internal PluginRuntimeHost Host;
        internal Fixture(bool knownPeer = true)
        {
            var sessions = new MoDi.Sessions.SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions);
            Host = null!; var hub = new TransportRuntime(instance => Host.IsCurrentPlugin(instance));
            SessionControl = new(sessions, pool, Protocol, PluginInstanceId.New);
            Control = new(Directory, hub, pool, SessionControl, Protocol, caller => caller == Caller, Directory.ConfirmInvitationTarget);
            var manifest = PluginDependencyGraphTests.Manifest("test.transport") with { Roles = [PluginRole.Transport] };
            Host = new([new(TransportRuntime.Declaration, () => hub), new(SessionDirectoryPlugin.Declaration, () => SessionControl),
                new(ConfirmedConnectionDispatcher.Declaration, () => Control),
                new(manifest, () => Probe, AttachNative: (p, c, t) => hub.AttachAsync(manifest, p, c, t))]);
            Source = Directory.OpenSource(Probe.Descriptor.Id); Source.Observe("remote", 1, TransportEndpoint.Parse("opaque:target"), "not trusted", knownPeer ? PeerId.Parse("remote") : null);
        }
    }
    private sealed class Protocol : IProtocolControl, IProtocolPairingControl, IProtocolAdmissionControl
    {
        internal string ContractVersion = "0.1.0"; internal bool Available = true, AdmissionAvailable = true; internal bool Invitations, Expired, ForeignAdmission; internal int Reads, IssuerReleases, AdmissionCloses; private readonly ProtocolSessionOwnerTests.Protocol _inner = new();
        internal bool InvitationPreview, QrOnly;
        internal PluginFailure? Failure;
        public ProtocolAvailability GetSnapshot() => new("test", "test", "test", Available ? new[] { new ProvidedService(CapabilityId.Parse("protocol.sessions"), ContractVersion), new ProvidedService(CapabilityId.Parse("protocol.admission"), ContractVersion) }.Where(item => !QrOnly && (AdmissionAvailable || item.CapabilityId.Value != "protocol.admission"))
            .Concat(QrOnly ? [new ProvidedService(CapabilityId.Parse("protocol.qr-admission"), ContractVersion)] : []).Concat(Invitations ? [new ProvidedService(CapabilityId.Parse("protocol.invitations"), ContractVersion)] : [])
            .Concat(InvitationPreview ? [new ProvidedService(CapabilityId.Parse("protocol.invitation-preview"), ContractVersion)] : []).ToArray() : [], Failure);
        public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token)
        { Reads++; return Task.FromResult(new ProtocolInvitationTarget(PeerId.Parse("remote"), [new(TransportProviderId.Parse("test.wan"), TransportEndpoint.Parse("opaque:target"))], DateTimeOffset.UtcNow.AddMinutes(Expired ? -1 : 1))); }
        public Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId localPeer, IReadOnlyList<ProtocolInvitationEndpoint> endpoints, DateTimeOffset expiresAt, IResourceScope resources, CancellationToken token)
        { resources.Defer(() => { IssuerReleases++; return ValueTask.CompletedTask; }); return Task.FromResult(new ProtocolInvitationDocument("opaque", expiresAt)); }
        internal Func<CancellationToken, Task>? BeforeAdmission;
        internal ProtocolAdmissionBinding? LastAdmission;
        internal PeerId AdmittedPeer = PeerId.Parse("remote");
        internal ProtocolAuthorizationMode? Mode { set => _inner.AuthorizationMode = value; }
        internal Func<IProtocolAdmissionUsage, Task>? RunAdmission;
        internal Action? AfterOpen;
        public async Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token) {
            if (BeforeAdmission != null) await BeforeAdmission(token);
            LastAdmission = binding;
            if (RunAdmission is not null) await RunAdmission(usage);
            return new Admission(this, ForeignAdmission ? binding with { ConnectionId = ConnectionId.New() } : binding, usage);
        }
        private sealed class Admission(Protocol protocol, ProtocolAdmissionBinding binding, IProtocolAdmissionUsage provisional) : IProtocolAdmissionLease {
            public ProtocolAdmissionBinding Binding => binding;
            public PeerId VerifiedPeer => protocol.AdmittedPeer;
            public bool IsCurrent => true;
            public Task<IProtocolSessionLease> BindSessionAsync(ProtocolSessionBinding final, IProtocolConnectionUsage usage, CancellationToken token) {
                Assert.False(provisional.IsActive); Assert.Equal(binding.ConnectionId, final.ConnectionId); Assert.Equal(VerifiedPeer, final.ExpectedPeer);
                return protocol.OpenSessionAsync(final, usage, token);
            }
            public Task CloseAsync(CancellationToken token) { protocol.AdmissionCloses++; return Task.CompletedTask; }
        }
        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) => _inner.IsCurrentAuthenticated(binding);
        public async Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token)
        {
            var lease = await _inner.OpenSessionAsync(binding, usage, token);
            AfterOpen?.Invoke();
            return lease;
        }
    }
    private sealed class Probe : IPlugin, ITransport, ITransportConnector, ITransportPreparation, ITransportListener
    {
        public TransportProviderDescriptor Descriptor => Wire.Descriptor; internal ProtocolSessionOwnerTests.Wire Wire = new(); internal TransportConnectRequest? LastRequest; internal int Connects, Listens; internal int Preparations; internal Func<CancellationToken, Task>? BeforeReturn;
        public async IAsyncEnumerable<ITransportConnection> AcceptAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { Listens++; yield return Wire; await Task.Delay(Timeout.Infinite, token); }
        public Task<IReadOnlyList<TransportEndpoint>> PrepareLocalEndpointsAsync(CancellationToken token) { Preparations++; return Task.FromResult<IReadOnlyList<TransportEndpoint>>([TransportEndpoint.Parse("opaque:target")]); }
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token) { LastRequest = request; Connects++; if (BeforeReturn != null) await BeforeReturn(token); return Wire; }
    }
}

