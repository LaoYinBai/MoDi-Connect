using System.Diagnostics;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Transports;
using MoDi.App.Contracts.Trust;
using MoDi.Plugin.Hosting;
using MoDi.Runtime;
using MoDi.Sessions;
using MoDi.State;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Candidate_020_session_isolates_business_failures_blocks_hot_swap_and_survives_ui_closure(
        TransportDeliveryMode delivery)
    {
        Assert.True(Verified.Value);
        var root = Directory.CreateTempSubdirectory("modi-candidate-p17-4-isolation-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var provider = TransportProviderId.Parse("community.test");
            var network = new CandidateConsumerNetwork(provider, delivery);
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);

            await using var left = await PublicConsumerNode.OpenAsync(Path.Combine(root.FullName, "left"), network, NowUs);
            await using var right = await PublicConsumerNode.OpenAsync(Path.Combine(root.FullName, "right"), network, NowUs);

            await left.InstallSamplePluginsAsync(timeout.Token);
            await right.InstallSamplePluginsAsync(timeout.Token);

            // Register and activate an external PluginRole.Ui consumer subscribing to peer/session/trust updates.
            var uiPluginId = PluginId.Parse("community.ui.isolation-probe");
            var uiManifest = new PluginManifest
            {
                Id = uiPluginId,
                Publisher = "community.test",
                Version = "0.1.0",
                ApiRange = "^0.1.28",
                Roles = [PluginRole.Ui],
                ServiceDependencies =
                [
                    new(CapabilityId.Parse("peer.updates"), "^0.1.0"),
                    new(CapabilityId.Parse("session.updates"), "^0.1.0"),
                    new(CapabilityId.Parse("trust.directory"), "^0.1.0"),
                    new(CapabilityId.Parse("trust.updates"), "^0.1.0"),
                ],
            };
            var uiProbe = new IsolationUiProbePlugin();
            left.Host.RegisterExternal(new(uiManifest, () => uiProbe));
            await left.Host.ActivateExternalAsync(uiPluginId);

            // Cached UI selection boolean NEVER makes backend report an active session before real 0.2.0 authentication.
            uiProbe.CachedUiSelectedBoolean = true;
            Assert.Empty(left.ConnectionsUi.GetSessions());
            Assert.Empty(left.Trust.GetSnapshot().ActiveSessions);

            using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listening = right.ConnectionsUi.ListenAsync(provider, listenStop.Token);
            await right.Transport.WaitListeningAsync(timeout.Token);

            var invitation = await right.ConnectionsUi.CreateInvitationAsync([provider], timeout.Token);
            try
            {
                var parsed = await left.ConnectionsUi.ReadInvitationAsync(invitation.Document.Presentation, timeout.Token);
                var selected = Assert.Single(parsed.Endpoints);
                var leftSession = await left.ConnectionsUi.ConnectInvitationAsync(
                    invitation.Document.Presentation, selected, timeout.Token);
                Assert.Equal(ProtocolSessionPhase.Authenticated, leftSession.Phase);

                await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 1, timeout.Token);
                var rightSession = Assert.Single(right.ConnectionsUi.GetSessions());
                Assert.Equal(ProtocolSessionPhase.Authenticated, rightSession.Phase);

                await WaitUntilCandidateAsync(() =>
                    left.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer" && c.ContractVersion == "0.1.0") &&
                    right.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer" && c.ContractVersion == "0.1.0"),
                    timeout.Token);

                // Start real sample.peer business channel across the 0.2.0 session.
                var leftPeerReq = await left.BusinessUi.PrepareAsync(PluginId.Parse("sample.peer"), leftSession.Binding.SessionId, timeout.Token);
                var rightPeerReq = await right.BusinessUi.PrepareAsync(PluginId.Parse("sample.peer"), rightSession.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    left.BusinessUi.StartAsync(leftPeerReq, timeout.Token),
                    right.BusinessUi.StartAsync(rightPeerReq, timeout.Token));

                await WaitUntilCandidateAsync(() =>
                    left.ReadPeerPluginReceivedCount() >= 1 &&
                    right.ReadPeerPluginReceivedCount() >= 1 &&
                    left.ReadPeerPluginState() == "verified" &&
                    right.ReadPeerPluginState() == "verified",
                    timeout.Token);

                left.Trust.NotifyExternalStateChanged();
                var activeTrustProjection = Assert.Single(left.Trust.GetSnapshot().ActiveSessions);
                Assert.Equal(leftSession.Binding.SessionId, activeTrustProjection.SessionId);
                Assert.True(activeTrustProjection.IsAuthenticated);
                Assert.Equal(1, activeTrustProjection.ActiveChannelCount);

                using var directTrustSub = left.Trust.Subscribe(uiProbe);
                await WaitUntilCandidateAsync(() => uiProbe.ObservedTrustSnapshots >= 1, timeout.Token);

                // 1. Business plugin install/dependency failure & runtime failure affect ONLY the dependent business!
                var protectedIds = left.Host.Snapshots.Where(s => s.Protected).Select(s => s.Id).ToArray();
                var missingDepManifest = new PluginManifest
                {
                    Id = PluginId.Parse("community.broken-dep"),
                    Publisher = "community.test",
                    Version = "0.1.0",
                    ApiRange = "^0.1.28",
                    Roles = [PluginRole.Business],
                    ServiceDependencies = [new(CapabilityId.Parse("missing.nonexistent"), "^1.0.0")],
                };
                var admissionPolicy = new PluginAdmissionPolicy(PluginApiMetadata.Version, left.Host.Declarations, protectedIds, [], []);
                Assert.Contains(PluginAdmissionIssue.DependencyMissing, admissionPolicy.Check(missingDepManifest));
                left.Host.RegisterExternal(new(missingDepManifest, () => new ThrowingBusinessPlugin()));
                await Assert.ThrowsAsync<ServiceAccessException>(() => left.Host.ActivateExternalAsync(missingDepManifest.Id));

                var throwingManifest = new PluginManifest
                {
                    Id = PluginId.Parse("community.throwing-business"),
                    Publisher = "community.test",
                    Version = "0.1.0",
                    ApiRange = "^0.1.28",
                    Roles = [PluginRole.Business],
                };
                left.Host.RegisterExternal(new(throwingManifest, () => new ThrowingBusinessPlugin()));
                await left.Host.ActivateExternalAsync(throwingManifest.Id);
                var failingReq = await left.BusinessUi.PrepareAsync(throwingManifest.Id, null, timeout.Token);
                await Assert.ThrowsAsync<InvalidOperationException>(() => left.BusinessUi.StartAsync(failingReq, timeout.Token));
                Assert.Contains(left.BusinessUi.GetSnapshots(), s => s.Id == failingReq.Id && s.State == BusinessInstanceState.StartFailed);

                // Live 0.2.0 session and sample.peer remain Authenticated and Running!
                Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(left.ConnectionsUi.GetSessions()).Phase);
                Assert.Contains(left.BusinessUi.GetSnapshots(), s => s.Id == leftPeerReq.Id && s.State == BusinessInstanceState.Running);
                Assert.False(await left.ConnectionsUi.CloseIdleSessionAsync(leftSession.Binding.SessionId, timeout.Token));

                // 2. Restart-required CoreService and Transport plugins reject runtime hot-swap while 0.2.0 session stays intact!
                var spoofCoreTrust = TrustCorePlugin.Declaration with { Publisher = "community.spoof" };
                Assert.Contains(PluginAdmissionIssue.ProtectedIdentity, admissionPolicy.Check(spoofCoreTrust));
                await Assert.ThrowsAnyAsync<Exception>(() => left.Host.DeactivateExternalAsync(TrustCorePlugin.Declaration.Id, timeout.Token));
                await Assert.ThrowsAnyAsync<Exception>(() => left.Host.DeactivateExternalAsync(SessionDirectoryPlugin.Declaration.Id, timeout.Token));

                var hotTransportManifest = new PluginManifest
                {
                    Id = PluginId.Parse("community.hot-transport"),
                    Publisher = "community.test",
                    Version = "0.1.0",
                    ApiRange = "^0.1.28",
                    Roles = [PluginRole.Transport],
                };
                left.Host.RegisterExternal(new(hotTransportManifest, () => new InertTransportPlugin()));
                Assert.Contains(left.Host.Snapshots, s => s.Id == hotTransportManifest.Id && s.State == PluginRuntimeState.PendingRestart);
                await Assert.ThrowsAnyAsync<Exception>(() => left.Host.ActivateExternalAsync(hotTransportManifest.Id));
                Assert.ThrowsAny<Exception>(() => left.Host.ReplaceReleasedExternal(new(hotTransportManifest, () => new InertTransportPlugin())));
                await Assert.ThrowsAnyAsync<Exception>(() => left.Host.DeactivateExternalAsync(left.Transport.Declaration.Id, timeout.Token));
                Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(left.ConnectionsUi.GetSessions()).Phase);

                // 3. Closing UI plugin & disposing UI subscriptions does NOT stop backend 0.2.0 session or channels!
                uiProbe.CachedUiSelectedBoolean = false;
                var revokedTrustUpdatesProxy = uiProbe.TrustUpdatesProxy!;
                directTrustSub.Dispose();
                await left.Host.DeactivateExternalAsync(uiPluginId, timeout.Token);

                Assert.Contains(left.Host.Snapshots, s => s.Id == uiPluginId && s.State == PluginRuntimeState.Released);
                Assert.Throws<ServiceAccessException>(() => revokedTrustUpdatesProxy.GetStatus());

                // Authoritative backend state remains Authenticated with ActiveChannelCount == 1 regardless of UI detach or UI boolean!
                Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(left.ConnectionsUi.GetSessions()).Phase);
                Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(right.ConnectionsUi.GetSessions()).Phase);
                var afterUiClose = Assert.Single(left.Trust.GetSnapshot().ActiveSessions);
                Assert.True(afterUiClose.IsAuthenticated);
                Assert.Equal(1, afterUiClose.ActiveChannelCount);
                Assert.False(await left.ConnectionsUi.CloseIdleSessionAsync(leftSession.Binding.SessionId, timeout.Token));

                // Prove the unbroken 0.2.0 session still opens and runs a fresh business channel exchange after UI detach!
                int leftCountBefore = left.ReadPeerPluginReceivedCount();
                int rightCountBefore = right.ReadPeerPluginReceivedCount();
                Assert.Equal(BusinessInstanceState.Released, (await left.BusinessUi.StopAsync(leftPeerReq, timeout.Token)).State);
                Assert.Equal(BusinessInstanceState.Released, (await right.BusinessUi.StopAsync(rightPeerReq, timeout.Token)).State);

                var leftPeerReq2 = await left.BusinessUi.PrepareAsync(PluginId.Parse("sample.peer"), leftSession.Binding.SessionId, timeout.Token);
                var rightPeerReq2 = await right.BusinessUi.PrepareAsync(PluginId.Parse("sample.peer"), rightSession.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    left.BusinessUi.StartAsync(leftPeerReq2, timeout.Token),
                    right.BusinessUi.StartAsync(rightPeerReq2, timeout.Token));

                await WaitUntilCandidateAsync(() =>
                    left.ReadPeerPluginReceivedCount() > leftCountBefore &&
                    right.ReadPeerPluginReceivedCount() > rightCountBefore,
                    timeout.Token);

                Assert.Equal(BusinessInstanceState.Released, (await left.BusinessUi.StopAsync(leftPeerReq2, timeout.Token)).State);
                Assert.Equal(BusinessInstanceState.Released, (await right.BusinessUi.StopAsync(rightPeerReq2, timeout.Token)).State);
                Assert.Equal(0, Assert.Single(left.Trust.GetSnapshot().ActiveSessions).ActiveChannelCount);

                Assert.True(await left.ConnectionsUi.CloseIdleSessionAsync(leftSession.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 0, timeout.Token);
                Assert.Empty(left.Trust.GetSnapshot().ActiveSessions);
            }
            finally
            {
                await invitation.CloseAsync(CancellationToken.None);
                await listenStop.CancelAsync();
                try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    private sealed class IsolationUiProbePlugin : IPlugin, IPeerSnapshotObserver, ISessionSnapshotObserver, ITrustSnapshotObserver
    {
        private IServiceLease<IPeerUpdates>? _peerUpdates;
        private IServiceLease<ISessionUpdates>? _sessionUpdates;
        private IServiceLease<ITrustDomainDirectory>? _trustDirectory;
        private IServiceLease<ITrustUpdates>? _trustUpdates;
        public ITrustUpdates? TrustUpdatesProxy => _trustUpdates?.Service;
        public volatile bool CachedUiSelectedBoolean;
        public int ObservedTrustSnapshots => Volatile.Read(ref _trustCount);
        private int _trustCount;

        public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            _peerUpdates = await context.Services.AcquireAsync<IPeerUpdates>(CapabilityId.Parse("peer.updates"), cancellationToken);
            _sessionUpdates = await context.Services.AcquireAsync<ISessionUpdates>(CapabilityId.Parse("session.updates"), cancellationToken);
            _trustDirectory = await context.Services.AcquireAsync<ITrustDomainDirectory>(CapabilityId.Parse("trust.directory"), cancellationToken);
            _trustUpdates = await context.Services.AcquireAsync<ITrustUpdates>(CapabilityId.Parse("trust.updates"), cancellationToken);
            _peerUpdates.Service.Subscribe(this);
            _sessionUpdates.Service.Subscribe(this);
            _trustUpdates.Service.Subscribe(this);
        }

        public void OnSnapshot(PeerDirectorySnapshot snapshot) { }
        public void OnSnapshot(SessionDirectorySnapshot snapshot) { }
        public void OnSnapshot(TrustDomainViewSnapshot snapshot) => Interlocked.Increment(ref _trustCount);

        public async Task ReleaseAsync(CancellationToken cancellationToken)
        {
            if (_trustUpdates is not null) await _trustUpdates.DisposeAsync();
            if (_trustDirectory is not null) await _trustDirectory.DisposeAsync();
            if (_sessionUpdates is not null) await _sessionUpdates.DisposeAsync();
            if (_peerUpdates is not null) await _peerUpdates.DisposeAsync();
        }
    }

    private sealed class ThrowingBusinessPlugin : IPlugin, IBusinessPlugin
    {
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(context.Request);

        private sealed class Instance(BusinessInstanceRequest request) : IBusinessInstance
        {
            public BusinessInstanceSnapshot Snapshot { get; private set; } =
                new(request.Id, request.Scope, request.Generation, BusinessInstanceState.Created);
            public Task StartAsync(CancellationToken cancellationToken)
            {
                Snapshot = Snapshot with
                {
                    State = BusinessInstanceState.StartFailed,
                    Failure = new(PluginFailureCode.InternalFailure, "Simulated dependent business start failure."),
                };
                throw new InvalidOperationException("Simulated dependent business start failure.");
            }
            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }

    private sealed class InertTransportPlugin : IPlugin, ITransport
    {
        public TransportProviderDescriptor Descriptor => new(TransportProviderId.Parse("community.hot-transport"), TransportDeliveryMode.Message, 1200);
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
