using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Concentus.Enums;
using Concentus.Structs;
using AsyncChannel = System.Threading.Channels.Channel;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Transports;
using MoDi.App.Contracts.Trust;
using MoDi.Desktop.Composition;
using MoDi.Peers;
using MoDi.Plugin.Hosting;
using MoDi.Plugins.Audio.Business;
using MoDi.Plugins.Audio.Output;
using MoDi.Protocol;
using MoDi.Runtime;
using MoDi.Sessions;
using MoDi.State;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Candidate_sas_and_pake_entries_enforce_mutual_confirmation_domain_ownership_and_NoTransitiveTrustByDefault(
        TransportDeliveryMode delivery)
    {
        Assert.True(Verified.Value);
        Assert.Equal("[REDACTED]", PakeSecretCode.FromChars("987654".AsSpan()).ToString());
        using (var secretCheck = PakeSecretCode.FromChars("987654".AsSpan()))
        {
            secretCheck.Dispose();
            Assert.Throws<ObjectDisposedException>(() => secretCheck.UseBytes(_ => 0));
        }

        var pakeVector = LoadSyntheticPakeVector();
        using (var verifierCheck = PakeVerifierSecret.FromRecordBytes(pakeVector.Verifier))
        {
            Assert.Equal("[REDACTED]", verifierCheck.ToString());
            verifierCheck.Dispose();
            Assert.Throws<ObjectDisposedException>(() => verifierCheck.UseRecordBytes(_ => 0));
        }

        var root = Directory.CreateTempSubdirectory("modi-candidate-sas-pake-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            var provider = TransportProviderId.Parse("transport.custom-fifth");
            var clock = new ControlledProtocolClock();
            var hub = new RoutedCandidateNetwork(provider, delivery, 1200);

            await using var nodeA = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "node-a"), [hub], clock);
            await using var nodeB = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "node-b"), [hub], clock);
            await using var nodeC = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "node-c"), [hub], clock);

            using var listenStopB = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            using var listenStopA = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listeningB = nodeB.ConnectionsUi.ListenAsync(provider, listenStopB.Token);
            var listeningA = nodeA.ConnectionsUi.ListenAsync(provider, listenStopA.Token);
            await hub.WaitListeningAsync(nodeB.LocalPeer, timeout.Token);
            await hub.WaitListeningAsync(nodeA.LocalPeer, timeout.Token);

            try
            {
                // 1. SAS Reject (CO04): rejecting SAS aborts immediately without persisting trust or opening a session.
                var obsAToB1 = nodeA.ObservePeer(provider, nodeB.LocalPeer, "Node-B");
                var rejectingConnect = nodeA.PairingUi.ConnectSasObservationAsync(obsAToB1, ProtocolAuthorizationMode.LongTerm, timeout.Token);
                await WaitUntilCandidateAsync(() =>
                    nodeA.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1 &&
                    nodeB.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1,
                    timeout.Token);

                var promptA = Assert.Single(nodeA.PairingUi.GetSnapshot().PendingSasPrompts);
                var promptB = Assert.Single(nodeB.PairingUi.GetSnapshot().PendingSasPrompts);
                Assert.Equal(promptA.VerificationDigits, promptB.VerificationDigits);
                Assert.Equal(14, promptA.VerificationDigits.Length);
                Assert.Equal(nodeB.LocalPeer, promptA.VerifiedPeer);
                Assert.Equal(nodeA.LocalPeer, promptB.VerifiedPeer);
                Assert.Empty(nodeA.ConnectionsUi.GetSessions());

                Assert.True(await nodeB.PairingUi.RejectSasAsync(promptB.PromptId, timeout.Token));
                await Assert.ThrowsAnyAsync<Exception>(() => rejectingConnect);
                Assert.Empty(nodeA.Store.GetSnapshot().Admissions ?? []);
                Assert.Empty(nodeB.Store.GetSnapshot().Admissions ?? []);
                Assert.Empty(nodeA.ConnectionsUi.GetSessions());
                Assert.Empty(nodeB.ConnectionsUi.GetSessions());

                // 2. SAS Mutual Confirm (CO04): establishes LongTerm 0.2.0 Session between A and B.
                var obsAToB2 = nodeA.ObservePeer(provider, nodeB.LocalPeer, "Node-B");
                var confirmingConnect = nodeA.PairingUi.ConnectSasObservationAsync(obsAToB2, ProtocolAuthorizationMode.LongTerm, timeout.Token);
                await WaitUntilCandidateAsync(() =>
                    nodeA.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1 &&
                    nodeB.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1,
                    timeout.Token);

                var confirmPromptA = Assert.Single(nodeA.PairingUi.GetSnapshot().PendingSasPrompts);
                var confirmPromptB = Assert.Single(nodeB.PairingUi.GetSnapshot().PendingSasPrompts);
                Assert.Equal(confirmPromptA.VerificationDigits, confirmPromptB.VerificationDigits);
                Assert.True(await nodeA.PairingUi.ConfirmSasAsync(confirmPromptA.PromptId, timeout.Token));
                Assert.True(await nodeB.PairingUi.ConfirmSasAsync(confirmPromptB.PromptId, timeout.Token));

                var sasSnapA = await confirmingConnect;
                Assert.Equal(ProtocolSessionPhase.Authenticated, sasSnapA.Phase);
                await WaitUntilCandidateAsync(() => nodeB.ConnectionsUi.GetSessions().Count == 1, timeout.Token);
                Assert.Single(nodeA.Store.GetSnapshot().Admissions!, a => a.Confirmed && a.RemotePeer == nodeB.LocalPeer.Value);
                Assert.Single(nodeB.Store.GetSnapshot().Admissions!, a => a.Confirmed && a.RemotePeer == nodeA.LocalPeer.Value);

                Assert.True(await nodeA.ConnectionsUi.CloseIdleSessionAsync(sasSnapA.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() => nodeB.ConnectionsUi.GetSessions().Count == 0, timeout.Token);

                // 3. PAKE (CO05): B provisions PAKE verifier & single-attempt LongTerm window; C connects to B.
                using (var verifierSecret = PakeVerifierSecret.FromRecordBytes(pakeVector.Verifier))
                {
                    nodeB.PairingUi.ProvisionPakeVerifier(pakeVector.Parameters, verifierSecret);
                }
                var window = nodeB.PairingUi.OpenPakeWindow(pakeVector.RegistrationId, ProtocolAuthorizationMode.LongTerm, 120, maxAttempts: 1);
                Assert.Equal(pakeVector.RegistrationId, window.RegistrationId);

                // Mode mismatch (Temporary vs LongTerm window) is rejected before consuming the verifier record!
                var obsCToBMismatch = nodeC.ObservePeer(provider, nodeB.LocalPeer, "Node-B");
                using (var mismatchCode = PakeSecretCode.FromBytes(pakeVector.PasswordBytes))
                {
                    await Assert.ThrowsAnyAsync<Exception>(() =>
                        nodeC.PairingUi.ConnectPakeObservationAsync(obsCToBMismatch, pakeVector.Parameters, mismatchCode, ProtocolAuthorizationMode.Temporary, timeout.Token));
                }

                // Matching LongTerm PAKE succeeds and consumes the 1-attempt budget.
                var obsCToB = nodeC.ObservePeer(provider, nodeB.LocalPeer, "Node-B");
                ProtocolSessionSnapshot pakeSnapC;
                using (var validCode = PakeSecretCode.FromBytes(pakeVector.PasswordBytes))
                {
                    pakeSnapC = await nodeC.PairingUi.ConnectPakeObservationAsync(obsCToB, pakeVector.Parameters, validCode, ProtocolAuthorizationMode.LongTerm, timeout.Token);
                }
                Assert.Equal(ProtocolSessionPhase.Authenticated, pakeSnapC.Phase);
                await WaitUntilCandidateAsync(() => nodeB.ConnectionsUi.GetSessions().Any(s => s.Binding.ExpectedPeer == nodeC.LocalPeer), timeout.Token);
                Assert.Single(nodeC.Store.GetSnapshot().Admissions!, a => a.Confirmed && a.RemotePeer == nodeB.LocalPeer.Value);

                Assert.True(await nodeC.ConnectionsUi.CloseIdleSessionAsync(pakeSnapC.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() => nodeB.ConnectionsUi.GetSessions().Count == 0, timeout.Token);

                // Exhausted 1-attempt PAKE window rejects a replay/second attempt!
                await using var nodeD = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "node-d"), [hub], clock);
                var obsDToB = nodeD.ObservePeer(provider, nodeB.LocalPeer, "Node-B");
                using (var replayCode = PakeSecretCode.FromBytes(pakeVector.PasswordBytes))
                {
                    await Assert.ThrowsAnyAsync<Exception>(() =>
                        nodeD.PairingUi.ConnectPakeObservationAsync(obsDToB, pakeVector.Parameters, replayCode, ProtocolAuthorizationMode.LongTerm, timeout.Token));
                }

                // 4. NoTransitiveTrustByDefault (MP02-P15.2): A<->B and B<->C are both confirmed LongTerm,
                //    but C has ZERO transitive trust or recovery rights on A!
                var obsCToA = nodeC.ObservePeer(provider, nodeA.LocalPeer, "Node-A");
                await Assert.ThrowsAnyAsync<Exception>(() => nodeC.ConnectionsUi.ConnectObservationAsync(obsCToA, timeout.Token));
                Assert.DoesNotContain(nodeA.Store.GetSnapshot().Admissions!, a => a.RemotePeer == nodeC.LocalPeer.Value);

                // 5. Already domain-owned device guard (MP02-P15.2): a fixed PAKE device code on an owned
                //    (TrustDomain != null) device NEVER opens LongTerm enrollment or grants admin/domain root!
                await using var ownedNode = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "owned-node"), [hub], clock, initializeTrustDomain: true);
                Assert.NotNull(ownedNode.Store.GetSnapshot().TrustDomain);
                Assert.True(ownedNode.TrustDirectory.GetSnapshot().Recoverability.LocalIsDomainAdmin);

                using (var ownedVerifier = PakeVerifierSecret.FromRecordBytes(pakeVector.Verifier))
                {
                    ownedNode.PairingUi.ProvisionPakeVerifier(pakeVector.Parameters, ownedVerifier);
                }
                Assert.Throws<InvalidOperationException>(() =>
                    ownedNode.PairingUi.OpenPakeWindow(pakeVector.RegistrationId, ProtocolAuthorizationMode.LongTerm, 120, 2));

                // Temporary PAKE guest access on ownedNode works ONLY as Temporary, never granting admin or domain membership.
                using var listenOwnedStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var listeningOwned = ownedNode.ConnectionsUi.ListenAsync(provider, listenOwnedStop.Token);
                await hub.WaitListeningAsync(ownedNode.LocalPeer, timeout.Token);
                try
                {
                    ownedNode.PairingUi.OpenPakeWindow(pakeVector.RegistrationId, ProtocolAuthorizationMode.Temporary, 120, 2);
                    var obsDToOwned = nodeD.ObservePeer(provider, ownedNode.LocalPeer, "Owned-Host");
                    ProtocolSessionSnapshot tempGuestSnap;
                    using (var guestCode = PakeSecretCode.FromBytes(pakeVector.PasswordBytes))
                    {
                        tempGuestSnap = await nodeD.PairingUi.ConnectPakeObservationAsync(obsDToOwned, pakeVector.Parameters, guestCode, ProtocolAuthorizationMode.Temporary, timeout.Token);
                    }
                    Assert.Equal(ProtocolSessionPhase.Authenticated, tempGuestSnap.Phase);
                    Assert.Empty(ownedNode.Store.GetSnapshot().Admissions ?? []);
                    Assert.Empty(nodeD.Store.GetSnapshot().Admissions ?? []);
                    Assert.Null(nodeD.Store.GetSnapshot().TrustDomain);
                    Assert.False(nodeD.TrustDirectory.GetSnapshot().Recoverability.LocalIsDomainAdmin);
                    Assert.True(await nodeD.ConnectionsUi.CloseIdleSessionAsync(tempGuestSnap.Binding.SessionId, timeout.Token));
                    await WaitUntilCandidateAsync(() => ownedNode.ConnectionsUi.GetSessions().Count == 0, timeout.Token);
                }
                finally
                {
                    await listenOwnedStop.CancelAsync();
                    try { await listeningOwned.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                }
            }
            finally
            {
                await listenStopB.CancelAsync();
                await listenStopA.CancelAsync();
                try { await Task.WhenAll(listeningB, listeningA).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    [Fact]
    public async Task TemporaryWindowStartsAtFirstSuccessfulReconnect_enforces_all_fixed_24h_lifecycle_invariants()
    {
        Assert.True(Verified.Value);
        var root = Directory.CreateTempSubdirectory("modi-candidate-temp24h-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            var provider = TransportProviderId.Parse("community.temp24h");
            var clock = new ControlledProtocolClock();
            var hub = new RoutedCandidateNetwork(provider, TransportDeliveryMode.Message, 1200);
            string leftPath = Path.Combine(root.FullName, "left");
            string rightPath = Path.Combine(root.FullName, "right");
            var leftProtection = CreateStaticProtection();
            var rightProtection = CreateStaticProtection();

            PeerId leftPeer, rightPeer;
            {
                await using var left = await FullCandidateNode.OpenAsync(leftPath, [hub], clock, protection: leftProtection);
                await using var right = await FullCandidateNode.OpenAsync(rightPath, [hub], clock, protection: rightProtection);
                await left.InstallDuplexProbeAsync();
                await right.InstallDuplexProbeAsync();
                leftPeer = left.LocalPeer;
                rightPeer = right.LocalPeer;

                using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var listening = right.ConnectionsUi.ListenAsync(provider, listenStop.Token);
                await hub.WaitListeningAsync(rightPeer, timeout.Token);

                try
                {
                    // Initial Temporary QR admission (entry=1, mode=2).
                    var invitation = await right.PairingUi.CreateInvitationWithModeAsync([provider], ProtocolAuthorizationMode.Temporary, timeout.Token);
                    ProtocolSessionSnapshot initialSnap;
                    try
                    {
                        var parsed = await left.ConnectionsUi.ReadInvitationAsync(invitation.Document.Presentation, timeout.Token);
                        Assert.Equal(ProtocolAuthorizationMode.Temporary, parsed.AuthorizationMode);
                        initialSnap = await left.ConnectionsUi.ConnectInvitationAsync(
                            invitation.Document.Presentation, Assert.Single(parsed.Endpoints), timeout.Token);
                    }
                    finally { await invitation.CloseAsync(CancellationToken.None); }

                    Assert.Equal(ProtocolSessionPhase.Authenticated, initialSnap.Phase);
                    await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 1, timeout.Token);
                    Assert.Empty(left.Store.GetSnapshot().Admissions ?? []);
                    Assert.Empty(right.Store.GetSnapshot().Admissions ?? []);

                    // (a) Initial continuous session: advancing fake clock >25 hours does NOT start or expire a 24h window!
                    clock.AdvanceHours(25);
                    var tempSnapA = Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations);
                    Assert.True(tempSnapA.IsActive);
                    Assert.False(tempSnapA.ReconnectWindowStarted);
                    Assert.Null(tempSnapA.DeadlineMonotonicUs);
                    Assert.Null(Assert.Single(left.PairingUi.GetSnapshot().SessionAuthorizations).TemporaryDeadlineMonotonicUs);
                    Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(left.ConnectionsUi.GetSessions()).Phase);

                    // Close initial continuous session cleanly.
                    Assert.True(await left.ConnectionsUi.CloseIdleSessionAsync(initialSnap.Binding.SessionId, timeout.Token));
                    await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 0, timeout.Token);

                    // (b) Failed reconnect attempt does NOT start the 24h window!
                    hub.DropNextHandshakePacket = true;
                    var obsFail = left.ObservePeer(provider, rightPeer, "Right");
                    await Assert.ThrowsAnyAsync<Exception>(() => left.ConnectionsUi.ConnectObservationAsync(obsFail, timeout.Token));
                    hub.DropNextHandshakePacket = false;

                    var tempAfterFail = Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations);
                    Assert.True(tempAfterFail.IsActive);
                    Assert.False(tempAfterFail.ReconnectWindowStarted);
                    Assert.Null(tempAfterFail.DeadlineMonotonicUs);

                    // (c) First successful reconnect (entry=4, mode=2) atomically stamps the fixed 24h deadline!
                    long beforeReconnectUs = clock.NowUs;
                    var obsReconnect1 = left.ObservePeer(provider, rightPeer, "Right");
                    var reconnectSnap1 = await left.ConnectionsUi.ConnectObservationAsync(obsReconnect1, timeout.Token);
                    long afterReconnectUs = clock.NowUs;
                    Assert.Equal(ProtocolSessionPhase.Authenticated, reconnectSnap1.Phase);
                    await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 1, timeout.Token);

                    var stampedLeft = Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations);
                    var stampedRight = Assert.Single(right.PairingUi.GetSnapshot().TemporaryAuthorizations);
                    Assert.True(stampedLeft.IsActive);
                    Assert.True(stampedLeft.ReconnectWindowStarted);
                    Assert.NotNull(stampedLeft.DeadlineMonotonicUs);
                    Assert.NotNull(stampedRight.DeadlineMonotonicUs);
                    long fixedDeadlineLeft = stampedLeft.DeadlineMonotonicUs!.Value;
                    long fixedDeadlineRight = stampedRight.DeadlineMonotonicUs!.Value;
                    Assert.InRange(fixedDeadlineLeft,
                        beforeReconnectUs + TemporaryAuthorization.WindowUs,
                        afterReconnectUs + TemporaryAuthorization.WindowUs);
                    Assert.Equal(fixedDeadlineLeft, Assert.Single(left.PairingUi.GetSnapshot().SessionAuthorizations).TemporaryDeadlineMonotonicUs);

                    // (d) Advance +6 hours, run RequestRekeyAsync (key epoch change), close & perform a 2nd reconnect:
                    //     the 24h deadline NEVER extends!
                    clock.AdvanceHours(6);
                    var leftOwner1 = Assert.Single(left.Sessions.GetActiveSessionOwners());
                    await leftOwner1.RequestRekeyAsync(timeout.Token);
                    await Task.Delay(60, timeout.Token);
                    Assert.Equal(fixedDeadlineLeft, Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations).DeadlineMonotonicUs);

                    Assert.True(await left.ConnectionsUi.CloseIdleSessionAsync(reconnectSnap1.Binding.SessionId, timeout.Token));
                    await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 0, timeout.Token);

                    clock.AdvanceHours(2);
                    var obsReconnect2 = left.ObservePeer(provider, rightPeer, "Right");
                    var reconnectSnap2 = await left.ConnectionsUi.ConnectObservationAsync(obsReconnect2, timeout.Token);
                    Assert.Equal(ProtocolSessionPhase.Authenticated, reconnectSnap2.Phase);
                    await WaitUntilCandidateAsync(() => right.ConnectionsUi.GetSessions().Count == 1, timeout.Token);

                    Assert.Equal(fixedDeadlineLeft, Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations).DeadlineMonotonicUs);
                    Assert.Equal(fixedDeadlineRight, Assert.Single(right.PairingUi.GetSnapshot().TemporaryAuthorizations).DeadlineMonotonicUs);

                    // Open an active Duplex business channel on the live Temporary session.
                    await WaitUntilCandidateAsync(() =>
                        left.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer") &&
                        right.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer"),
                        timeout.Token);
                    var rightSessionSnap2 = Assert.Single(right.ConnectionsUi.GetSessions());
                    var leftBizReq = await left.BusinessUi.PrepareAsync(CandidateDuplexPlugin.Declaration.Id, reconnectSnap2.Binding.SessionId, timeout.Token);
                    var rightBizReq = await right.BusinessUi.PrepareAsync(CandidateDuplexPlugin.Declaration.Id, rightSessionSnap2.Binding.SessionId, timeout.Token);
                    await Task.WhenAll(
                        left.BusinessUi.StartAsync(leftBizReq, timeout.Token),
                        right.BusinessUi.StartAsync(rightBizReq, timeout.Token));
                    var leftLane = left.DuplexProbe!.Lanes[leftBizReq.Id];
                    var rightLane = right.DuplexProbe!.Lanes[rightBizReq.Id];
                    await leftLane.SendAsync("before-expiry"u8.ToArray(), timeout.Token);
                    await using var rightEnum = rightLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
                    Assert.True(await rightEnum.MoveNextAsync());
                    Assert.Equal("before-expiry", Encoding.UTF8.GetString(rightEnum.Current.Payload.Span));
                    await rightEnum.DisposeAsync();

                    // (e) Advance fake clock past the 24h deadline while Session + Channel are actively connected:
                    //     Session transitions to Revoked and activeSession + Channels close!
                    var liveOwnerBeforeExpiry = Assert.Single(left.Sessions.GetActiveSessionOwners());
                    clock.AdvanceTo(Math.Max(fixedDeadlineLeft, fixedDeadlineRight) + 1_000_000L);

                    var immediatePhase = liveOwnerBeforeExpiry.GetSnapshot().Phase;
                    Assert.True(immediatePhase is ProtocolSessionPhase.Revoked or ProtocolSessionPhase.Closing or ProtocolSessionPhase.Closed,
                        $"Expected Revoked/Closing/Closed immediately at 24h cutoff, got {immediatePhase}");

                    await WaitUntilCandidateAsync(() =>
                        left.ConnectionsUi.GetSessions().Count == 0 &&
                        right.ConnectionsUi.GetSessions().Count == 0,
                        timeout.Token);

                    var expiredTemp = Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations);
                    Assert.False(expiredTemp.IsActive);
                    Assert.Equal(0L, expiredTemp.RemainingMicroseconds);
                    await Assert.ThrowsAnyAsync<Exception>(() => leftLane.SendAsync("after-expiry"u8.ToArray(), timeout.Token));

                    var obsAfterExpiry = left.ObservePeer(provider, rightPeer, "Right");
                    await Assert.ThrowsAnyAsync<Exception>(() => left.ConnectionsUi.ConnectObservationAsync(obsAfterExpiry, timeout.Token));
                }
                finally
                {
                    await listenStop.CancelAsync();
                    try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                }
            }

            // (f) Host shutdown & restart NEVER revives an expired or in-memory temporary authorization!
            {
                await using var reopenedLeft = await FullCandidateNode.OpenAsync(leftPath, [hub], clock, protection: leftProtection);
                await using var reopenedRight = await FullCandidateNode.OpenAsync(rightPath, [hub], clock, protection: rightProtection);
                Assert.Empty(reopenedLeft.PairingUi.GetSnapshot().TemporaryAuthorizations);
                Assert.Empty(reopenedLeft.Store.GetSnapshot().Admissions ?? []);

                using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var listening = reopenedRight.ConnectionsUi.ListenAsync(provider, listenStop.Token);
                await hub.WaitListeningAsync(rightPeer, timeout.Token);
                try
                {
                    var obsReopened = reopenedLeft.ObservePeer(provider, rightPeer, "Right");
                    await Assert.ThrowsAnyAsync<Exception>(() => reopenedLeft.ConnectionsUi.ConnectObservationAsync(obsReopened, timeout.Token));
                }
                finally
                {
                    await listenStop.CancelAsync();
                    try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task OnePhysicalReaderScopedSessions_attaches_verified_second_path_survives_primary_drop_and_rejects_undersized_paths(
        TransportDeliveryMode delivery)
    {
        Assert.True(Verified.Value);

        // Verify per-path ProtocolHostIo outcomes (full=0, partial=1, canceled=2, error=4) first.
        await VerifyMultiPathIoOutcomesAsync();

        var root = Directory.CreateTempSubdirectory("modi-candidate-multipath-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            var primaryProvider = TransportProviderId.Parse("transport.primary-test");
            var fifthProvider = TransportProviderId.Parse("transport.custom-fifth");
            var undersizedProvider = TransportProviderId.Parse("transport.undersized-test");
            var clock = new ControlledProtocolClock();

            var primaryHub = new RoutedCandidateNetwork(primaryProvider, delivery, 1200);
            var fifthHub = new RoutedCandidateNetwork(fifthProvider, delivery, 1200);
            var undersizedHub = new RoutedCandidateNetwork(undersizedProvider, TransportDeliveryMode.Message, 200);

            await using var left = await FullCandidateNode.OpenAsync(
                Path.Combine(root.FullName, "left"), [primaryHub, fifthHub, undersizedHub], clock);
            await using var right = await FullCandidateNode.OpenAsync(
                Path.Combine(root.FullName, "right"), [primaryHub, fifthHub, undersizedHub], clock);
            await left.InstallDuplexProbeAsync();
            await right.InstallDuplexProbeAsync();

            using var listenPrimaryStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listeningPrimary = right.ConnectionsUi.ListenAsync(primaryProvider, listenPrimaryStop.Token);
            await primaryHub.WaitListeningAsync(right.LocalPeer, timeout.Token);

            try
            {
                // 1. Admit Session over Path 1 (primaryProvider) and open Duplex business channel.
                var invitation = await right.ConnectionsUi.CreateInvitationAsync([primaryProvider], timeout.Token);
                ProtocolSessionSnapshot leftSnap;
                try
                {
                    var parsed = await left.ConnectionsUi.ReadInvitationAsync(invitation.Document.Presentation, timeout.Token);
                    leftSnap = await left.ConnectionsUi.ConnectInvitationAsync(
                        invitation.Document.Presentation, Assert.Single(parsed.Endpoints), timeout.Token);
                }
                finally { await invitation.CloseAsync(CancellationToken.None); }

                Assert.Equal(ProtocolSessionPhase.Authenticated, leftSnap.Phase);
                Assert.Single(leftSnap.ActivePaths, p => p.PathAlias == 1 && p.ProviderId == primaryProvider);

                await WaitUntilCandidateAsync(() =>
                    right.ConnectionsUi.GetSessions().Count == 1 &&
                    left.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer") &&
                    right.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer"),
                    timeout.Token);
                var rightSnap = Assert.Single(right.ConnectionsUi.GetSessions());

                var leftBiz = await left.BusinessUi.PrepareAsync(CandidateDuplexPlugin.Declaration.Id, leftSnap.Binding.SessionId, timeout.Token);
                var rightBiz = await right.BusinessUi.PrepareAsync(CandidateDuplexPlugin.Declaration.Id, rightSnap.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    left.BusinessUi.StartAsync(leftBiz, timeout.Token),
                    right.BusinessUi.StartAsync(rightBiz, timeout.Token));

                var leftLane = left.DuplexProbe!.Lanes[leftBiz.Id];
                var rightLane = right.DuplexProbe!.Lanes[rightBiz.Id];
                await using var rightMessages = rightLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
                await using var leftMessages = leftLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);

                await leftLane.SendAsync("over-path-1"u8.ToArray(), timeout.Token);
                Assert.True(await rightMessages.MoveNextAsync());
                Assert.Equal("over-path-1", Encoding.UTF8.GetString(rightMessages.Current.Payload.Span));

                // 2. Reject undersized (< 296 bytes) candidate path without harming Path 1!
                var acceptingUndersized = right.PairingUi.AcceptSessionPathAsync(rightSnap.Binding.SessionId, undersizedProvider, timeout.Token);
                await undersizedHub.WaitListeningAsync(right.LocalPeer, timeout.Token);
                var obsUndersized = left.ObservePeer(undersizedProvider, right.LocalPeer, "Right-Undersized");
                await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                    left.PairingUi.AttachSessionPathAsync(leftSnap.Binding.SessionId, obsUndersized, timeout.Token));
                try { await acceptingUndersized; } catch { }
                Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(left.ConnectionsUi.GetSessions()).Phase);

                // Reject mismatched PeerId target on AttachSessionPathAsync!
                var foreignPeer = PeerId.Parse(new string('e', 64));
                var obsWrongPeer = left.ObservePeer(fifthProvider, foreignPeer, "Foreign");
                await Assert.ThrowsAsync<ServiceAccessException>(() =>
                    left.PairingUi.AttachSessionPathAsync(leftSnap.Binding.SessionId, obsWrongPeer, timeout.Token));

                // 3. Attach 2nd candidate path over 5th provider (transport.custom-fifth) -> native reachability validation!
                var acceptingFifth = right.PairingUi.AcceptSessionPathAsync(rightSnap.Binding.SessionId, fifthProvider, timeout.Token);
                await fifthHub.WaitListeningAsync(right.LocalPeer, timeout.Token);
                var obsFifth = left.ObservePeer(fifthProvider, right.LocalPeer, "Right-Fifth");

                var verifiedLeftPath2 = await left.PairingUi.AttachSessionPathAsync(leftSnap.Binding.SessionId, obsFifth, timeout.Token);
                var verifiedRightPath2 = await acceptingFifth;

                Assert.Equal(2, verifiedLeftPath2.PathAlias);
                Assert.Equal(fifthProvider, verifiedLeftPath2.ProviderId);
                Assert.Equal(2, verifiedRightPath2.PathAlias);
                Assert.Equal(fifthProvider, verifiedRightPath2.ProviderId);

                await WaitUntilCandidateAsync(() =>
                    left.ConnectionsUi.GetSessions().Single().ActivePaths.Count == 2 &&
                    right.ConnectionsUi.GetSessions().Single().ActivePaths.Count == 2,
                    timeout.Token);

                // Single-reader invariant: every physical connection across both hubs has MaxConcurrentReaders == 1!
                Assert.All(primaryHub.Connections, c => Assert.True(c.MaxConcurrentReaders <= 1));
                Assert.All(fifthHub.Connections, c => Assert.True(c.MaxConcurrentReaders <= 1));
                Assert.Equal(2, Assert.Single(left.SessionTopology.GetSnapshot().Sessions).Connections.Count);

                // 4. Drop Path 1 (primaryHub) -> Session + Duplex Channel SURVIVE seamlessly over Path 2 without Session reconnect!
                Assert.Empty(left.Store.GetSnapshot().Recoveries);
                await primaryHub.SeverAllActiveConnectionsAsync();

                await WaitUntilCandidateAsync(() =>
                {
                    var paths = left.ConnectionsUi.GetSessions().Single().ActivePaths;
                    return paths.Count == 1 && paths[0].PathAlias == 2 && paths[0].ProviderId == fifthProvider;
                }, timeout.Token);

                // SessionId and Phase stayed continuously Authenticated with ZERO session recovery attempts!
                var survivingSnap = Assert.Single(left.ConnectionsUi.GetSessions());
                Assert.Equal(leftSnap.Binding.SessionId, survivingSnap.Binding.SessionId);
                Assert.Equal(ProtocolSessionPhase.Authenticated, survivingSnap.Phase);
                Assert.Empty(left.Store.GetSnapshot().Recoveries);

                // Active Duplex channel continues bidirectional traffic over verified Path 2!
                await leftLane.SendAsync("over-path-2-forward"u8.ToArray(), timeout.Token);
                Assert.True(await rightMessages.MoveNextAsync());
                Assert.Equal("over-path-2-forward", Encoding.UTF8.GetString(rightMessages.Current.Payload.Span));

                await rightLane.SendAsync("over-path-2-reply"u8.ToArray(), timeout.Token);
                Assert.True(await leftMessages.MoveNextAsync());
                Assert.Equal("over-path-2-reply", Encoding.UTF8.GetString(leftMessages.Current.Payload.Span));

                await rightMessages.DisposeAsync();
                await leftMessages.DisposeAsync();

                // 5. Stop business & close idle Session; verify late AttachSessionPathAsync / revoke NEVER resurrects closed session!
                await Task.WhenAll(
                    left.BusinessUi.StopAsync(leftBiz, timeout.Token),
                    right.BusinessUi.StopAsync(rightBiz, timeout.Token));
                Assert.True(await left.ConnectionsUi.CloseIdleSessionAsync(leftSnap.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() =>
                    left.ConnectionsUi.GetSessions().Count == 0 &&
                    right.ConnectionsUi.GetSessions().Count == 0,
                    timeout.Token);

                var obsLate = left.ObservePeer(fifthProvider, right.LocalPeer, "Right-Late");
                await Assert.ThrowsAsync<ServiceAccessException>(() =>
                    left.PairingUi.AttachSessionPathAsync(leftSnap.Binding.SessionId, obsLate, timeout.Token));
                Assert.Empty(left.ConnectionsUi.GetSessions());
            }
            finally
            {
                await listenPrimaryStop.CancelAsync();
                try { await listeningPrimary.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    [Fact]
    public async Task AlternateUiNeedsNoOfficialPresentation_OfficialUiHasNoPrivateBackendShortcut_UnmountingUiDoesNotStopBusiness_and_NewProviderNeedsNoKernelOrAudioBranch()
    {
        Assert.True(Verified.Value);

        // Verify OfficialUiHasNoPrivateBackendShortcut via contract surface reflection:
        // Public UI contracts expose only public SDK / UI contract types, never NextCoreStateStore or adapter internals.
        foreach (var contractType in new[] { typeof(IPeerConnectionCommands), typeof(IPairingAdmissionCommands), typeof(IBusinessInstanceCommands), typeof(ITrustDomainDirectory), typeof(ITrustRecoveryCommands) })
        {
            foreach (var member in contractType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.DoesNotContain("MoDi.State", member.ReturnType.FullName ?? "", StringComparison.Ordinal);
                Assert.DoesNotContain("MoDi.Protocol.Adapter", member.ReturnType.FullName ?? "", StringComparison.Ordinal);
            }
        }

        var root = Directory.CreateTempSubdirectory("modi-candidate-altui-fifth-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            var fifthProvider = TransportProviderId.Parse("transport.custom-fifth");
            var backupProvider = TransportProviderId.Parse("transport.custom-sixth");
            var clock = new ControlledProtocolClock();
            var fifthHub = new RoutedCandidateNetwork(fifthProvider, TransportDeliveryMode.Message, 1200);
            var sixthHub = new RoutedCandidateNetwork(backupProvider, TransportDeliveryMode.ByteStream, 1200);

            // 1. Boot both nodes HEADLESS with ZERO official UI plugin loaded!
            await using var sender = await FullCandidateNode.OpenAsync(
                Path.Combine(root.FullName, "sender"), [fifthHub, sixthHub], clock, includeAudioSender: true);
            await using var receiver = await FullCandidateNode.OpenAsync(
                Path.Combine(root.FullName, "receiver"), [fifthHub, sixthHub], clock, includeAudioReceiver: true);
            await sender.InstallDuplexProbeAsync();
            await receiver.InstallDuplexProbeAsync();

            Assert.DoesNotContain(sender.Host.Declarations, d => d.Roles.Contains(PluginRole.Ui));
            Assert.DoesNotContain(receiver.Host.Declarations, d => d.Roles.Contains(PluginRole.Ui));

            // 2. Mount MinimalAlternateUiConsumer using ONLY public SDK 0.1.29 contracts + borrowed UI commands!
            var altUiId = PluginId.Parse("community.ui.minimal-alternate");
            MinimalAlternateUiPlugin? mountedUi = null;
            var altUiManifest = new PluginManifest
            {
                Id = altUiId,
                Publisher = "community.test",
                Version = "0.1.0",
                ApiRange = "^0.1.29",
                Roles = [PluginRole.Ui],
                ServiceDependencies =
                [
                    new(CapabilityId.Parse("peer.updates"), "^0.1.0"),
                    new(CapabilityId.Parse("session.updates"), "^0.1.0"),
                    new(CapabilityId.Parse("trust.directory"), "^0.1.0"),
                    new(CapabilityId.Parse("trust.updates"), "^0.1.0"),
                ],
            };
            sender.Host.RegisterExternal(new(altUiManifest, () => mountedUi = new MinimalAlternateUiPlugin(
                sender.ConnectionsUi, sender.PairingUi, sender.BusinessUi)));
            await sender.Host.ActivateExternalAsync(altUiId);
            Assert.NotNull(mountedUi);
            Assert.Equal(TrustProfileHealthState.Uninitialized, mountedUi!.ReadTrustView().Health);

            using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listening = receiver.ConnectionsUi.ListenAsync(fifthProvider, listenStop.Token);
            await fifthHub.WaitListeningAsync(receiver.LocalPeer, timeout.Token);

            try
            {
                // 3. Alternate UI drives Temporary mode selection + SAS pairing over 5th custom provider!
                mountedUi.Pairing.SetSelectedMode(ProtocolAuthorizationMode.Temporary);
                Assert.Equal(ProtocolAuthorizationMode.Temporary, mountedUi.Pairing.GetSnapshot().SelectedMode);

                var obsFifth = sender.ObservePeer(fifthProvider, receiver.LocalPeer, "Receiver-Fifth");
                var connectingSas = mountedUi.Pairing.ConnectSasObservationAsync(obsFifth, ProtocolAuthorizationMode.Temporary, timeout.Token);
                await WaitUntilCandidateAsync(() =>
                    mountedUi.Pairing.GetSnapshot().PendingSasPrompts.Count == 1 &&
                    receiver.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1,
                    timeout.Token);

                var senderPrompt = Assert.Single(mountedUi.Pairing.GetSnapshot().PendingSasPrompts);
                var receiverPrompt = Assert.Single(receiver.PairingUi.GetSnapshot().PendingSasPrompts);
                Assert.Equal(senderPrompt.VerificationDigits, receiverPrompt.VerificationDigits);
                await mountedUi.Pairing.ConfirmSasAsync(senderPrompt.PromptId, timeout.Token);
                await receiver.PairingUi.ConfirmSasAsync(receiverPrompt.PromptId, timeout.Token);

                var sessionSnap = await connectingSas;
                Assert.Equal(ProtocolSessionPhase.Authenticated, sessionSnap.Phase);
                await WaitUntilCandidateAsync(() => receiver.ConnectionsUi.GetSessions().Count == 1, timeout.Token);
                var receiverSessionSnap = Assert.Single(receiver.ConnectionsUi.GetSessions());

                // Correlate Temporary status + core.trust read-only view + Multi-Path over 6th custom provider!
                Assert.Single(mountedUi.Pairing.GetSnapshot().TemporaryAuthorizations, t => t.PeerId == receiver.LocalPeer && t.IsActive);
                Assert.Equal(TrustProfileHealthState.Uninitialized, mountedUi.ReadTrustView().Health);

                var acceptingSixth = receiver.PairingUi.AcceptSessionPathAsync(receiverSessionSnap.Binding.SessionId, backupProvider, timeout.Token);
                await sixthHub.WaitListeningAsync(receiver.LocalPeer, timeout.Token);
                var obsSixth = sender.ObservePeer(backupProvider, receiver.LocalPeer, "Receiver-Sixth");
                var attachedPath = await mountedUi.Pairing.AttachSessionPathAsync(sessionSnap.Binding.SessionId, obsSixth, timeout.Token);
                await acceptingSixth;
                Assert.Equal(2, attachedPath.PathAlias);

                await WaitUntilCandidateAsync(() =>
                    mountedUi.Pairing.GetSnapshot().SessionAuthorizations.Any(session =>
                        session.SessionId == sessionSnap.Binding.SessionId && session.ActivePaths.Count == 2) &&
                    mountedUi.LatestSessionDirectory?.Sessions.Count == 0,
                    timeout.Token);

                // 4. Start BOTH Duplex business + real AudioPlugin streaming over 5th/6th custom providers!
                await WaitUntilCandidateAsync(() =>
                    mountedUi.Connections.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer") &&
                    mountedUi.Connections.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "business.audio.receive") &&
                    receiver.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "business.audio.send"),
                    timeout.Token);

                var senderDuplexReq = await mountedUi.Business.PrepareAsync(CandidateDuplexPlugin.Declaration.Id, sessionSnap.Binding.SessionId, timeout.Token);
                var receiverDuplexReq = await receiver.BusinessUi.PrepareAsync(CandidateDuplexPlugin.Declaration.Id, receiverSessionSnap.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    mountedUi.Business.StartAsync(senderDuplexReq, timeout.Token),
                    receiver.BusinessUi.StartAsync(receiverDuplexReq, timeout.Token));

                var receiverAudioReq = await receiver.BusinessUi.PrepareAsync(AudioReceiverPlugin.Declaration.Id, receiverSessionSnap.Binding.SessionId, timeout.Token);
                var senderAudioReq = await mountedUi.Business.PrepareAsync(CandidateOpusSenderPlugin.Declaration.Id, sessionSnap.Binding.SessionId, timeout.Token);
                var receiverAudioStarting = receiver.BusinessUi.StartAsync(receiverAudioReq, timeout.Token);
                await mountedUi.Business.StartAsync(senderAudioReq, timeout.Token);
                await receiverAudioStarting;

                await sender.OpusSender!.EmitOpusFramesAsync(senderAudioReq.Id, frameCount: 15, timeout.Token);
                await WaitUntilCandidateAsync(() => (receiver.AudioReceiver!.GetMetrics(receiverAudioReq)?.DecodedFrames ?? 0) >= 6, timeout.Token);

                // 5. UnmountingUiDoesNotStopBusiness: deactivate/unmount Alternate UI plugin!
                //    Verify subscriptions stop cleanly while 0.2.0 Session + Duplex + Audio business keep running!
                await sender.Host.DeactivateExternalAsync(altUiId, timeout.Token);
                Assert.True(mountedUi.Released);
                Assert.DoesNotContain(sender.Host.Snapshots, s => s.Id == altUiId && s.State == PluginRuntimeState.Initialized);

                // Backend Session and Channels are 100% alive after UI unmount!
                Assert.Equal(ProtocolSessionPhase.Authenticated, Assert.Single(sender.ConnectionsUi.GetSessions()).Phase);
                var senderLane = sender.DuplexProbe!.Lanes[senderDuplexReq.Id];
                var receiverLane = receiver.DuplexProbe!.Lanes[receiverDuplexReq.Id];
                await using var rxEnum = receiverLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
                await senderLane.SendAsync("headless-after-ui-unmount"u8.ToArray(), timeout.Token);
                Assert.True(await rxEnum.MoveNextAsync());
                Assert.Equal("headless-after-ui-unmount", Encoding.UTF8.GetString(rxEnum.Current.Payload.Span));
                await rxEnum.DisposeAsync();

                long decodedBeforeMoreAudio = receiver.AudioReceiver!.GetMetrics(receiverAudioReq)!.DecodedFrames;
                await sender.OpusSender.EmitOpusFramesAsync(senderAudioReq.Id, frameCount: 10, timeout.Token);
                await WaitUntilCandidateAsync(
                    () => (receiver.AudioReceiver.GetMetrics(receiverAudioReq)?.DecodedFrames ?? 0) > decodedBeforeMoreAudio,
                    timeout.Token);

                // NC2-P12.3: Audio drop/stop/restart on multi-path (5th -> 6th) preserves shared Session & Duplex message flow!
                await fifthHub.SeverAllActiveConnectionsAsync();
                await WaitUntilCandidateAsync(() =>
                {
                    var senderPaths = sender.ConnectionsUi.GetSessions().Single().ActivePaths;
                    var receiverPaths = receiver.ConnectionsUi.GetSessions().Single().ActivePaths;
                    return senderPaths.Count == 1 && senderPaths[0].ProviderId == backupProvider &&
                           receiverPaths.Count == 1 && receiverPaths[0].ProviderId == backupProvider;
                }, timeout.Token);
                await sender.BusinessUi.StopAsync(senderAudioReq, timeout.Token);
                await receiver.BusinessUi.StopAsync(receiverAudioReq, timeout.Token);

                await using (var rxDuringAudioStop = receiverLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token))
                {
                    var nextDuringStop = rxDuringAudioStop.MoveNextAsync().AsTask();
                    await senderLane.SendAsync("duplex-survives-audio-stop"u8.ToArray(), timeout.Token);
                    Assert.True(await nextDuringStop);
                    Assert.Equal("duplex-survives-audio-stop", Encoding.UTF8.GetString(rxDuringAudioStop.Current.Payload.Span));
                }

                var receiverAudioReq2 = await receiver.BusinessUi.PrepareAsync(AudioReceiverPlugin.Declaration.Id, receiverSessionSnap.Binding.SessionId, timeout.Token);
                var senderAudioReq2 = await sender.BusinessUi.PrepareAsync(CandidateOpusSenderPlugin.Declaration.Id, sessionSnap.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    receiver.BusinessUi.StartAsync(receiverAudioReq2, timeout.Token),
                    sender.BusinessUi.StartAsync(senderAudioReq2, timeout.Token));
                await sender.OpusSender.EmitOpusFramesAsync(senderAudioReq2.Id, frameCount: 12, timeout.Token);
                await WaitUntilCandidateAsync(() => (receiver.AudioReceiver.GetMetrics(receiverAudioReq2)?.DecodedFrames ?? 0) >= 4, timeout.Token);

                await using (var rxDuringAudioRestart = receiverLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token))
                {
                    var nextDuringRestart = rxDuringAudioRestart.MoveNextAsync().AsTask();
                    await senderLane.SendAsync("duplex-survives-audio-restart"u8.ToArray(), timeout.Token);
                    Assert.True(await nextDuringRestart);
                    Assert.Equal("duplex-survives-audio-restart", Encoding.UTF8.GetString(rxDuringAudioRestart.Current.Payload.Span));
                }

                Assert.Equal(sessionSnap.Binding.SessionId, Assert.Single(sender.ConnectionsUi.GetSessions()).Binding.SessionId);

                await sender.BusinessUi.StopAsync(senderAudioReq2, timeout.Token);
                await receiver.BusinessUi.StopAsync(receiverAudioReq2, timeout.Token);
                await sender.BusinessUi.StopAsync(senderDuplexReq, timeout.Token);
                await receiver.BusinessUi.StopAsync(receiverDuplexReq, timeout.Token);
                Assert.True(await sender.ConnectionsUi.CloseIdleSessionAsync(sessionSnap.Binding.SessionId, timeout.Token));
            }
            finally
            {
                await listenStop.CancelAsync();
                try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    [Fact]
    public async Task ActiveDisconnectRevokesTemporaryAuthorizationWithoutBlockingFreshPairingAndPreservesLongTermReconnect()
    {
        Assert.True(Verified.Value);

        var root = Directory.CreateTempSubdirectory("modi-candidate-disconnect-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            var provider = TransportProviderId.Parse("transport.lan-test");
            var clock = new ControlledProtocolClock();
            var hub = new RoutedCandidateNetwork(provider, TransportDeliveryMode.ByteStream, 1200);

            await using var left = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "left"), [hub], clock);
            await using var right = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "right"), [hub], clock);

            using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listening = right.ConnectionsUi.ListenAsync(provider, listenStop.Token);
            await hub.WaitListeningAsync(right.LocalPeer, timeout.Token);

            try
            {
                // 1. Pair in Temporary mode via SAS, then actively disconnect -> revokes TemporaryAuthorization without blocking fresh pairing.
                var obsTemp = left.ObservePeer(provider, right.LocalPeer, "Right-Temp");
                var connectingTemp = left.PairingUi.ConnectSasObservationAsync(obsTemp, ProtocolAuthorizationMode.Temporary, timeout.Token);
                await WaitUntilCandidateAsync(() =>
                    left.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1 &&
                    right.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1, timeout.Token);
                await left.PairingUi.ConfirmSasAsync(left.PairingUi.GetSnapshot().PendingSasPrompts.Single().PromptId, timeout.Token);
                await right.PairingUi.ConfirmSasAsync(right.PairingUi.GetSnapshot().PendingSasPrompts.Single().PromptId, timeout.Token);
                var tempSnap = await connectingTemp;

                Assert.Single(left.PairingUi.GetSnapshot().TemporaryAuthorizations, t => t.PeerId == right.LocalPeer && t.IsActive);
                Assert.True(await left.PairingUi.DisconnectSessionAsync(tempSnap.Binding.SessionId, timeout.Token));

                await WaitUntilCandidateAsync(() =>
                    left.ConnectionsUi.GetSessions().Count == 0 &&
                    right.ConnectionsUi.GetSessions().Count == 0, timeout.Token);
                Assert.DoesNotContain(left.PairingUi.GetSnapshot().TemporaryAuthorizations, t => t.PeerId == right.LocalPeer && t.IsActive);
                Assert.DoesNotContain(left.Peers.GetSnapshot().Peers, p => p.Id == right.LocalPeer && p.Trust == PeerTrustState.Revoked);

                // Reconnect entry=4 is immediately denied after active disconnect of Temporary session.
                var obsDeniedReconnect = left.ObservePeer(provider, right.LocalPeer, "Right-Denied-Reconnect");
                await Assert.ThrowsAnyAsync<Exception>(() => left.ConnectionsUi.ConnectObservationAsync(obsDeniedReconnect, timeout.Token));

                // Fresh SAS Temporary pairing with the same peer still succeeds!
                var obsFresh = left.ObservePeer(provider, right.LocalPeer, "Right-Fresh");
                var connectingFresh = left.PairingUi.ConnectSasObservationAsync(obsFresh, ProtocolAuthorizationMode.Temporary, timeout.Token);
                await WaitUntilCandidateAsync(() =>
                    left.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1 &&
                    right.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1, timeout.Token);
                await left.PairingUi.ConfirmSasAsync(left.PairingUi.GetSnapshot().PendingSasPrompts.Single().PromptId, timeout.Token);
                await right.PairingUi.ConfirmSasAsync(right.PairingUi.GetSnapshot().PendingSasPrompts.Single().PromptId, timeout.Token);
                var freshSnap = await connectingFresh;
                Assert.Equal(ProtocolSessionPhase.Authenticated, freshSnap.Phase);
                Assert.True(await left.PairingUi.DisconnectSessionAsync(freshSnap.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() =>
                    left.ConnectionsUi.GetSessions().Count == 0 &&
                    right.ConnectionsUi.GetSessions().Count == 0, timeout.Token);

                // 2. Pair in LongTerm mode via SAS, actively disconnect -> closes Session while preserving LongTerm entry=4 reconnect!
                var obsLong = left.ObservePeer(provider, right.LocalPeer, "Right-LongTerm");
                var connectingLong = left.PairingUi.ConnectSasObservationAsync(obsLong, ProtocolAuthorizationMode.LongTerm, timeout.Token);
                await WaitUntilCandidateAsync(() =>
                    left.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1 &&
                    right.PairingUi.GetSnapshot().PendingSasPrompts.Count == 1, timeout.Token);
                await left.PairingUi.ConfirmSasAsync(left.PairingUi.GetSnapshot().PendingSasPrompts.Single().PromptId, timeout.Token);
                await right.PairingUi.ConfirmSasAsync(right.PairingUi.GetSnapshot().PendingSasPrompts.Single().PromptId, timeout.Token);
                var longSnap = await connectingLong;

                Assert.True(await left.PairingUi.DisconnectSessionAsync(longSnap.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() =>
                    left.ConnectionsUi.GetSessions().Count == 0 &&
                    right.ConnectionsUi.GetSessions().Count == 0, timeout.Token);

                var obsLongReconnect = left.ObservePeer(provider, right.LocalPeer, "Right-LongTerm-Reconnect");
                var reconnectedSnap = await left.ConnectionsUi.ConnectObservationAsync(obsLongReconnect, timeout.Token);
                Assert.Equal(ProtocolSessionPhase.Authenticated, reconnectedSnap.Phase);
                Assert.True(await left.PairingUi.DisconnectSessionAsync(reconnectedSnap.Binding.SessionId, timeout.Token));
            }
            finally
            {
                await listenStop.CancelAsync();
                try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    [Fact]
    public async Task ChannelProviderPolicy_AllowsAuthorizedSubset_AndRejectsUnauthorizedOrUndersizedProvider()
    {
        Assert.True(Verified.Value);

        var root = Directory.CreateTempSubdirectory("modi-candidate-channel-policy-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        try
        {
            var primaryProvider = TransportProviderId.Parse("transport.primary-test");
            var fifthProvider = TransportProviderId.Parse("transport.custom-fifth");
            var undersizedProvider = TransportProviderId.Parse("transport.undersized-test");
            var missingProvider = TransportProviderId.Parse("transport.unregistered");
            var clock = new ControlledProtocolClock();

            var primaryHub = new RoutedCandidateNetwork(primaryProvider, TransportDeliveryMode.ByteStream, 1200);
            var fifthHub = new RoutedCandidateNetwork(fifthProvider, TransportDeliveryMode.ByteStream, 1200);
            var undersizedHub = new RoutedCandidateNetwork(undersizedProvider, TransportDeliveryMode.Message, 200);

            await using var left = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "left"), [primaryHub, fifthHub, undersizedHub], clock);
            await using var right = await FullCandidateNode.OpenAsync(Path.Combine(root.FullName, "right"), [primaryHub, fifthHub, undersizedHub], clock);

            var undersizedProbe = new ProviderScopedChannelProbePlugin("candidate.probe.undersized", [undersizedProvider]);
            var missingProbe = new ProviderScopedChannelProbePlugin("candidate.probe.missing", [missingProvider]);
            var fifthLeftProbe = new ProviderScopedChannelProbePlugin("candidate.probe.fifth", [fifthProvider]);
            var fifthRightProbe = new ProviderScopedChannelProbePlugin("candidate.probe.fifth", [fifthProvider]);

            var capSvcL = new CandidateDuplexCapabilityService();
            var capSvcR = new CandidateDuplexCapabilityService();
            left.Host.RegisterExternal(new(CandidateDuplexCapabilityService.Declaration, () => capSvcL));
            right.Host.RegisterExternal(new(CandidateDuplexCapabilityService.Declaration, () => capSvcR));
            await left.Host.ActivateExternalAsync(CandidateDuplexCapabilityService.Declaration.Id);
            await right.Host.ActivateExternalAsync(CandidateDuplexCapabilityService.Declaration.Id);

            foreach (var p in new[] { undersizedProbe, missingProbe, fifthLeftProbe })
            {
                left.Host.RegisterExternal(new(p.Declaration, () => p));
                await left.Host.ActivateExternalAsync(p.Declaration.Id);
            }
            right.Host.RegisterExternal(new(fifthRightProbe.Declaration, () => fifthRightProbe));
            await right.Host.ActivateExternalAsync(fifthRightProbe.Declaration.Id);

            using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listening = right.ConnectionsUi.ListenAsync(primaryProvider, listenStop.Token);
            await primaryHub.WaitListeningAsync(right.LocalPeer, timeout.Token);

            try
            {
                var invitation = await right.ConnectionsUi.CreateInvitationAsync([primaryProvider], timeout.Token);
                ProtocolSessionSnapshot leftSnap;
                try
                {
                    var parsed = await left.ConnectionsUi.ReadInvitationAsync(invitation.Document.Presentation, timeout.Token);
                    leftSnap = await left.ConnectionsUi.ConnectInvitationAsync(invitation.Document.Presentation, Assert.Single(parsed.Endpoints), timeout.Token);
                }
                finally { await invitation.CloseAsync(CancellationToken.None); }

                await WaitUntilCandidateAsync(() =>
                    right.ConnectionsUi.GetSessions().Count == 1 &&
                    left.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer") &&
                    right.ConnectionsUi.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer"),
                    timeout.Token);
                var rightSnap = Assert.Single(right.ConnectionsUi.GetSessions());

                var acceptingFifth = right.PairingUi.AcceptSessionPathAsync(rightSnap.Binding.SessionId, fifthProvider, timeout.Token);
                await fifthHub.WaitListeningAsync(right.LocalPeer, timeout.Token);
                var obsFifth = left.ObservePeer(fifthProvider, right.LocalPeer, "Right-Fifth");
                await left.PairingUi.AttachSessionPathAsync(leftSnap.Binding.SessionId, obsFifth, timeout.Token);
                await acceptingFifth;

                // 1. Undersized (<296B) and unregistered providers are rejected with Unauthorized!
                var badSizeReq = await left.BusinessUi.PrepareAsync(undersizedProbe.Declaration.Id, leftSnap.Binding.SessionId, timeout.Token);
                var errSize = await Assert.ThrowsAsync<ServiceAccessException>(() => left.BusinessUi.StartAsync(badSizeReq, timeout.Token));
                Assert.Equal(PluginFailureCode.Unauthorized, errSize.Code);

                var missingReq = await left.BusinessUi.PrepareAsync(missingProbe.Declaration.Id, leftSnap.Binding.SessionId, timeout.Token);
                var errMissing = await Assert.ThrowsAsync<ServiceAccessException>(() => left.BusinessUi.StartAsync(missingReq, timeout.Token));
                Assert.Equal(PluginFailureCode.Unauthorized, errMissing.Code);

                // 2. Host-authorized subset [fifthProvider] succeeds and survives primaryHub drop cleanly!
                var okLeftReq = await left.BusinessUi.PrepareAsync(fifthLeftProbe.Declaration.Id, leftSnap.Binding.SessionId, timeout.Token);
                var okRightReq = await right.BusinessUi.PrepareAsync(fifthRightProbe.Declaration.Id, rightSnap.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    left.BusinessUi.StartAsync(okLeftReq, timeout.Token),
                    right.BusinessUi.StartAsync(okRightReq, timeout.Token));

                await primaryHub.SeverAllActiveConnectionsAsync();
                await WaitUntilCandidateAsync(() =>
                {
                    var paths = left.ConnectionsUi.GetSessions().Single().ActivePaths;
                    return paths.Count == 1 && paths[0].ProviderId == fifthProvider;
                }, timeout.Token);

                var leftLane = fifthLeftProbe.Lanes[okLeftReq.Id];
                var rightLane = fifthRightProbe.Lanes[okRightReq.Id];
                await using (var rxEnum = rightLane.ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token))
                {
                    var nextMsg = rxEnum.MoveNextAsync().AsTask();
                    await leftLane.SendAsync("scoped-fifth-ok"u8.ToArray(), timeout.Token);
                    Assert.True(await nextMsg);
                    Assert.Equal("scoped-fifth-ok", Encoding.UTF8.GetString(rxEnum.Current.Payload.Span));
                }

                // 3. Drop remaining active path -> zero-path teardown finishes without 30s hang!
                await fifthHub.SeverAllActiveConnectionsAsync();
                await Task.WhenAll(
                    left.BusinessUi.StopAsync(okLeftReq, timeout.Token),
                    right.BusinessUi.StopAsync(okRightReq, timeout.Token));
            }
            finally
            {
                await listenStop.CancelAsync();
                try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    private static async Task VerifyMultiPathIoOutcomesAsync()
    {
        byte[] instance = Enumerable.Repeat((byte)0x42, 16).ToArray();
        int mode = 0; // 0=ok, 1=partial, 2=cancel, 3=throw
        var io1 = new ProtocolHostIo(instance, 1, 10, (payload, _) => Task.FromResult(new TransportSendReceipt(payload.Length)), _ => Task.CompletedTask);
        var io2 = new ProtocolHostIo(instance, 2, 20, (payload, _) => mode switch
        {
            0 => Task.FromResult(new TransportSendReceipt(payload.Length)),
            1 => Task.FromResult(new TransportSendReceipt(payload.Length - 1)),
            2 => Task.FromCanceled<TransportSendReceipt>(new CancellationToken(canceled: true)),
            _ => Task.FromException<TransportSendReceipt>(new IOException("simulated send error")),
        }, _ => Task.CompletedTask);

        // Native transmit output (opcode=1): [32B envelope][opId:8B][alias:4B][gen:8B][len:4B][payload]
        static byte[] BuildSendOutput(byte[] inst, ulong gen, ulong opId, uint alias, ReadOnlySpan<byte> data)
        {
            byte[] buf = new byte[56 + data.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), 1);
            inst.CopyTo(buf.AsSpan(12, 16));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), checked((uint)(24 + data.Length)));
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), opId);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), alias);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(44, 8), gen);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), checked((uint)data.Length));
            data.CopyTo(buf.AsSpan(56));
            return buf;
        }

        for (int testMode = 0; testMode < 4; testMode++)
        {
            mode = testMode;
            byte[] sendOut = BuildSendOutput(instance, 20, checked((ulong)(100 + testMode)), 2, [1, 2, 3, 4]);
            await Assert.ThrowsAsync<InvalidDataException>(() => io1.CompleteAsync(sendOut, CancellationToken.None));
            byte[] receipt = await io2.CompleteAsync(sendOut, CancellationToken.None);
            Assert.Equal(11, BinaryPrimitives.ReadUInt16LittleEndian(receipt.AsSpan(2, 2)));
            byte expectedOutcome = testMode switch { 0 => 0, 1 => 1, 2 => 2, _ => 1 };
            Assert.Equal(expectedOutcome, receipt[48]);
        }
    }

    private sealed record SyntheticPakeVector(string RegistrationId, byte[] Parameters, byte[] Verifier, byte[] PasswordBytes);

    private static SyntheticPakeVector LoadSyntheticPakeVector()
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "pake-verifier-vector.json")));
        var root = doc.RootElement;
        byte[] parameters = Convert.FromHexString(root.GetProperty("parametersHex").GetString()!);
        byte[] verifier = Convert.FromHexString(root.GetProperty("verifierHex").GetString()!);
        byte[] password = Convert.FromHexString(root.GetProperty("passwordHex").GetString()!);
        return new(Convert.ToHexStringLower(parameters.AsSpan(0, 16)), parameters, verifier, password);
    }

    private static (Func<byte[], byte[]> Protect, Func<byte[], byte[]> Unprotect) CreateStaticProtection()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        return (
            plain =>
            {
                byte[] nonce = RandomNumberGenerator.GetBytes(12);
                byte[] cipher = new byte[plain.Length];
                byte[] tag = new byte[16];
                using var gcm = new AesGcm(key, 16);
                gcm.Encrypt(nonce, plain, cipher, tag);
                byte[] output = new byte[28 + cipher.Length];
                nonce.CopyTo(output, 0);
                tag.CopyTo(output, 12);
                cipher.CopyTo(output, 28);
                return output;
            },
            wrapped =>
            {
                byte[] plain = new byte[wrapped.Length - 28];
                using var gcm = new AesGcm(key, 16);
                gcm.Decrypt(wrapped.AsSpan(0, 12), wrapped.AsSpan(28), wrapped.AsSpan(12, 16), plain);
                return plain;
            });
    }

    private sealed class ControlledProtocolClock
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private long _offsetUs = 1_000_000L;
        private readonly DateTimeOffset _epoch = DateTimeOffset.UtcNow;

        public long NowUs => checked(Volatile.Read(ref _offsetUs) + (long)_sw.Elapsed.TotalMicroseconds);
        public ulong NowUInt64Us => checked((ulong)NowUs);
        public DateTimeOffset WallNow => _epoch.AddMicroseconds(NowUs);

        public void AdvanceMicroseconds(long deltaUs)
        {
            if (deltaUs < 0) throw new ArgumentOutOfRangeException(nameof(deltaUs));
            Interlocked.Add(ref _offsetUs, deltaUs);
        }

        public void AdvanceHours(int hours) => AdvanceMicroseconds(hours * 3600L * 1_000_000L);

        public void AdvanceTo(long targetUs)
        {
            while (true)
            {
                long current = NowUs;
                if (current >= targetUs) return;
                Interlocked.Add(ref _offsetUs, targetUs - current);
            }
        }
    }

    private sealed class RoutedCandidateNetwork(TransportProviderId provider, TransportDeliveryMode mode, int maxSendBytes)
    {
        private readonly object _gate = new();
        private readonly Dictionary<PeerId, RoutedPeerTransport> _listeners = [];
        private readonly List<SingleReaderPipeConnection> _connections = [];

        public TransportProviderDescriptor Descriptor { get; } = new(provider, mode, maxSendBytes);
        public volatile bool DropNextHandshakePacket;

        public IReadOnlyList<SingleReaderPipeConnection> Connections
        {
            get { lock (_gate) return _connections.ToArray(); }
        }

        public void Register(PeerId peer, RoutedPeerTransport? transport)
        {
            lock (_gate)
            {
                if (transport is null) _listeners.Remove(peer);
                else _listeners[peer] = transport;
            }
        }

        public async Task WaitListeningAsync(PeerId peer, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (_listeners.TryGetValue(peer, out var listener) && listener.IsListening)
                        return;
                }
                await Task.Delay(10, token);
            }
        }

        public async Task<ITransportConnection> ConnectToAsync(TransportEndpoint endpoint, CancellationToken token)
        {
            string raw = endpoint.Value;
            const string prefix = "peer:";
            int idx = raw.IndexOf(prefix, StringComparison.Ordinal);
            PeerId targetPeer = idx >= 0
                ? PeerId.Parse(raw[(idx + prefix.Length)..])
                : throw new IOException($"Invalid routed endpoint {raw}");

            RoutedPeerTransport? target;
            lock (_gate) _listeners.TryGetValue(targetPeer, out target);
            if (target is null || !target.IsListening) throw new IOException("Target peer is not listening");

            bool drop = DropNextHandshakePacket;
            if (drop) DropNextHandshakePacket = false;

            var client = new SingleReaderPipeConnection(Descriptor, dropOutgoingAfterFirst: drop);
            var server = new SingleReaderPipeConnection(Descriptor, dropOutgoingAfterFirst: false);
            client.Other = server;
            server.Other = client;
            lock (_gate)
            {
                _connections.Add(client);
                _connections.Add(server);
            }
            await target.EnqueueIncomingAsync(server, token);
            return client;
        }

        public async Task SeverAllActiveConnectionsAsync()
        {
            SingleReaderPipeConnection[] active;
            lock (_gate) active = _connections.ToArray();
            foreach (var conn in active)
                await conn.CloseAsync(CancellationToken.None);
        }
    }

    private sealed class RoutedPeerTransport(RoutedCandidateNetwork network, PeerId localPeer)
        : IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportPreparation
    {
        private System.Threading.Channels.Channel<ITransportConnection>? _incoming;
        public volatile bool IsListening;

        public PluginManifest Declaration { get; } = new()
        {
            Id = PluginId.Parse($"transport.routed.{network.Descriptor.Id.Value.Replace('.', '-')}.{localPeer.Value[..8]}"),
            Publisher = "community.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Transport],
        };

        public TransportProviderDescriptor Descriptor => network.Descriptor;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;

        public Task ReleaseAsync(CancellationToken token)
        {
            IsListening = false;
            network.Register(localPeer, null);
            _incoming?.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TransportEndpoint>> PrepareLocalEndpointsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TransportEndpoint>>(
                [TransportEndpoint.Parse($"routed://{network.Descriptor.Id.Value}/peer:{localPeer.Value}")]);

        public Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token) =>
            network.ConnectToAsync(request.Endpoint, token);

        public Task EnqueueIncomingAsync(ITransportConnection server, CancellationToken token) =>
            _incoming!.Writer.WriteAsync(server, token).AsTask();

        public async IAsyncEnumerable<ITransportConnection> AcceptAsync([EnumeratorCancellation] CancellationToken token)
        {
            var ch = AsyncChannel.CreateUnbounded<ITransportConnection>();
            _incoming = ch;
            IsListening = true;
            network.Register(localPeer, this);
            try
            {
                await foreach (var conn in ch.Reader.ReadAllAsync(token))
                    yield return conn;
            }
            finally
            {
                IsListening = false;
                network.Register(localPeer, null);
            }
        }
    }

    private sealed class SingleReaderPipeConnection(TransportProviderDescriptor descriptor, bool dropOutgoingAfterFirst)
        : ITransportConnection
    {
        private readonly System.Threading.Channels.Channel<byte[]> _inbound = AsyncChannel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        private int _activeReaders;
        private int _maxConcurrentReaders;
        private int _sentPackets;
        private volatile TransportConnectionState _state = TransportConnectionState.Connected;

        public SingleReaderPipeConnection Other { get; set; } = null!;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor => descriptor;
        public TransportConnectionState State => _state;
        public int MaxConcurrentReaders => Volatile.Read(ref _maxConcurrentReaders);

        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (_state != TransportConnectionState.Connected) throw new IOException("Connection closed");
            int packetIndex = Interlocked.Increment(ref _sentPackets);
            if (dropOutgoingAfterFirst && packetIndex >= 1)
            {
                await CloseAsync(CancellationToken.None);
                throw new IOException("Simulated handshake drop");
            }
            if (descriptor.DeliveryMode == TransportDeliveryMode.ByteStream && bytes.Length > 13)
            {
                await Other._inbound.Writer.WriteAsync(bytes[..13].ToArray(), token);
                await Other._inbound.Writer.WriteAsync(bytes[13..].ToArray(), token);
            }
            else
            {
                await Other._inbound.Writer.WriteAsync(bytes.ToArray(), token);
            }
            return new(bytes.Length);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            int nowReaders = Interlocked.Increment(ref _activeReaders);
            while (true)
            {
                int prevMax = Volatile.Read(ref _maxConcurrentReaders);
                if (nowReaders <= prevMax || Interlocked.CompareExchange(ref _maxConcurrentReaders, nowReaders, prevMax) == prevMax)
                    break;
            }
            if (nowReaders > 1)
            {
                Interlocked.Decrement(ref _activeReaders);
                throw new InvalidOperationException("Physical stream violated single-reader ownership!");
            }
            try
            {
                await foreach (var item in _inbound.Reader.ReadAllAsync(token))
                    yield return item;
            }
            finally
            {
                Interlocked.Decrement(ref _activeReaders);
            }
        }

        public Task CloseAsync(CancellationToken token)
        {
            _state = TransportConnectionState.Closed;
            _inbound.Writer.TryComplete();
            Other?._inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }
    }

    private sealed class RealCandidateProtocolPlugin(
        PeerId localPeer,
        ProductProtocolAdmissionAuthority authority,
        ControlledProtocolClock clock,
        Func<IReadOnlyList<TransportProviderDescriptor>>? transportProviders = null)
        : IPlugin, IProtocolControl, IProtocolAdmissionControl, IProtocolPairingControl
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("core.protocol"),
            Publisher = "modi.core",
            Version = "0.2.0",
            ApiRange = "*",
            Roles = [PluginRole.CoreService],
        };

        private readonly ProtocolInvitationIssuer _issuer = new(localPeer, authority.ReadPublicKey, () => clock.WallNow);
        private readonly HashSet<ProtocolIntegrationSession> _sessions = [];
        private readonly CancellationTokenSource _lifetime = new();
        private PluginInstanceId _owner;

        public Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            _owner = context.InstanceId;
            return Task.CompletedTask;
        }

        public async Task ReleaseAsync(CancellationToken token)
        {
            await _lifetime.CancelAsync();
            ProtocolIntegrationSession[] active;
            lock (_sessions) active = _sessions.ToArray();
            await Task.WhenAll(active.Select(s => s.CloseAsync(CancellationToken.None)));
        }

        public ProtocolAvailability GetSnapshot() => new("0.2.0-alpha.1", "candidate", "candidate",
        [
            new(CapabilityId.Parse("protocol.native-abi1"), "0.1.0"),
            new(CapabilityId.Parse("protocol.invitation-preview"), "0.1.0"),
            new(CapabilityId.Parse("protocol.invitations"), "0.1.0"),
            new(CapabilityId.Parse("protocol.qr-admission"), "0.1.0"),
            new(CapabilityId.Parse("protocol.admission"), "0.1.0"),
            new(CapabilityId.Parse("protocol.sessions"), "0.1.0"),
        ]);

        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding)
        {
            lock (_sessions) return _sessions.Any(s => s.IsCurrent(binding));
        }

        public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token) =>
            ProtocolIntegrationAdmission.AdmitCoreAsync(
                localPeer,
                _owner,
                authority,
                _issuer,
                () => clock.NowUInt64Us,
                () => clock.WallNow,
                s => { lock (_sessions) _sessions.Add(s); },
                s => { lock (_sessions) _sessions.Remove(s); },
                binding,
                usage,
                _lifetime.Token,
                token,
                transportProviders);

        public Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId peer, IReadOnlyList<ProtocolInvitationEndpoint> endpoints,
            DateTimeOffset expiresAt, IResourceScope resources, CancellationToken token) =>
            CreateInvitationAsync(peer, endpoints, expiresAt, ProtocolAuthorizationMode.LongTerm, resources, token);

        public Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId peer, IReadOnlyList<ProtocolInvitationEndpoint> endpoints,
            DateTimeOffset expiresAt, ProtocolAuthorizationMode mode, IResourceScope resources, CancellationToken token) =>
            Task.FromResult(_issuer.Issue(endpoints, expiresAt, resources, mode));

        public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token) =>
            Task.FromResult(ProtocolIntegrationAdmission.PreviewInvitation(presentation, clock.WallNow));
    }

    private sealed class FullCandidatePeerBridge(
        PeerDirectory peers,
        TransportRuntime transports,
        SessionDirectoryPlugin sessions,
        ConfirmedConnectionDispatcher dispatcher,
        ProductProtocolAdmissionAuthority authority,
        PeerId localPeer)
        : IPlugin, IPeerConnectionCommands, IPairingAdmissionCommands
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("core.client-connections"),
            Publisher = "modi.core",
            Version = "0.1.0",
            ApiRange = "^0.1.29",
            Roles = [PluginRole.CoreService],
            PackageDependencies = [new(ConfirmedConnectionDispatcher.Declaration.Id, "*"), new(PeerDirectoryPlugin.Declaration.Id, "*")],
        };

        private PluginInstanceId _caller;

        public Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            _caller = context.InstanceId;
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;

        public PeerDirectorySnapshot GetPeers() => peers.GetSnapshot();
        public IReadOnlyList<TransportProviderDescriptor> GetProviders() => transports.GetProviders();
        public IReadOnlyList<ProtocolSessionSnapshot> GetSessions() => sessions.GetProtocolSessions();

        public PairingAdmissionSnapshot GetSnapshot()
        {
            var projections = sessions.GetActiveSessionOwners()
                .Select(o =>
                {
                    var s = o.GetSnapshot();
                    return new SessionAuthorizationProjectionSnapshot(
                        s.Binding.SessionId, s.Binding.ExpectedPeer, s.Phase,
                        o.GetAuthorizationMode(), o.GetTemporaryDeadlineMonotonicUs(), s.ActivePaths);
                })
                .ToArray();
            return authority.CaptureSnapshot(projections);
        }

        public void SetSelectedMode(ProtocolAuthorizationMode mode) => authority.SetSelectedMode(mode);

        public Task<bool> CloseIdleSessionAsync(SessionId session, CancellationToken token) =>
            sessions.CloseIdleSessionAsync(session, token);

        public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token) =>
            dispatcher.ReadInvitationAsync(_caller, presentation, token);

        public async Task<ProtocolSessionSnapshot> ConnectObservationAsync(Guid observation, CancellationToken token)
        {
            var confirmation = peers.ConfirmTarget(_caller, observation);
            try
            {
                var session = await dispatcher.ConnectAsync(_caller, confirmation, token);
                if (session.GetLongTermPeer() is { } p) peers.RememberPeer(p, null);
                return session.GetSnapshot();
            }
            finally { peers.ClearTarget(_caller, confirmation); }
        }

        public async Task<ProtocolSessionSnapshot> ConnectSasObservationAsync(Guid observation, ProtocolAuthorizationMode mode, CancellationToken token)
        {
            var confirmation = peers.ConfirmTarget(_caller, observation);
            try
            {
                var session = await dispatcher.ConnectSasAsync(_caller, confirmation, mode, token);
                if (session.GetLongTermPeer() is { } p) peers.RememberPeer(p, null);
                return session.GetSnapshot();
            }
            finally { peers.ClearTarget(_caller, confirmation); }
        }

        public Task<bool> ConfirmSasAsync(Guid promptId, CancellationToken token) =>
            authority.RespondSasAsync(promptId, accept: true, token);

        public Task<bool> RejectSasAsync(Guid promptId, CancellationToken token) =>
            authority.RespondSasAsync(promptId, accept: false, token);

        public void ProvisionPakeVerifier(ReadOnlyMemory<byte> parameters, PakeVerifierSecret verifierRecord) =>
            authority.ProvisionPakeVerifier(parameters, verifierRecord);

        public PakeVerificationWindowSnapshot OpenPakeWindow(string registrationId, ProtocolAuthorizationMode allowedMode,
            int durationSeconds, int maxAttempts) =>
            authority.OpenPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts);

        public async Task<ProtocolSessionSnapshot> ConnectPakeObservationAsync(Guid observation, ReadOnlyMemory<byte> parameters,
            PakeSecretCode code, ProtocolAuthorizationMode mode, CancellationToken token)
        {
            var confirmation = peers.ConfirmTarget(_caller, observation);
            try
            {
                var session = await dispatcher.ConnectPakeAsync(_caller, confirmation, parameters, code, mode, token);
                if (session.GetLongTermPeer() is { } p) peers.RememberPeer(p, null);
                return session.GetSnapshot();
            }
            finally { peers.ClearTarget(_caller, confirmation); }
        }

        public async Task<ProtocolVerifiedPathSnapshot> AttachSessionPathAsync(SessionId session, Guid observation, CancellationToken token)
        {
            var confirmation = peers.ConfirmTarget(_caller, observation);
            try { return await dispatcher.AttachSessionPathAsync(_caller, session, confirmation, token); }
            finally { peers.ClearTarget(_caller, confirmation); }
        }

        public Task<ProtocolVerifiedPathSnapshot> AcceptSessionPathAsync(SessionId session, TransportProviderId provider, CancellationToken token) =>
            dispatcher.AcceptSessionPathAsync(_caller, session, provider, token);

        public Task<bool> DetachSessionPathAsync(SessionId session, ConnectionId connectionId, CancellationToken token) =>
            dispatcher.DetachSessionPathAsync(_caller, session, connectionId, token);

        public async Task<bool> DisconnectSessionAsync(SessionId session, CancellationToken token = default)
        {
            var owner = sessions.GetActiveSessionOwners()
                .FirstOrDefault(item => item.GetSnapshot().Binding.SessionId == session);
            if (owner is not null)
                authority.RevokeTemporaryPeer(owner.GetSnapshot().Binding.ExpectedPeer);
            return await sessions.CloseSessionAsync(session, token);
        }

        public async Task<ProtocolSessionSnapshot> ConnectInvitationAsync(string presentation, ProtocolInvitationEndpoint selected, CancellationToken token)
        {
            var confirmation = await dispatcher.ConfirmInvitationAsync(_caller, presentation, selected, token);
            try
            {
                var session = await dispatcher.ConnectInvitationAsync(_caller, confirmation, presentation, token);
                if (session.GetLongTermPeer() is { } p) peers.RememberPeer(p, null);
                return session.GetSnapshot();
            }
            finally { peers.ClearTarget(_caller, confirmation); }
        }

        public Task<IPeerInvitationLease> CreateInvitationAsync(IReadOnlyList<TransportProviderId> providers, CancellationToken token) =>
            CreateInvitationWithModeAsync(providers, ProtocolAuthorizationMode.LongTerm, token);

        public async Task<IPeerInvitationLease> CreateInvitationWithModeAsync(IReadOnlyList<TransportProviderId> providers,
            ProtocolAuthorizationMode mode, CancellationToken token)
        {
            var issued = await dispatcher.PrepareInvitationAsync(_caller, localPeer, providers, mode, token);
            return new Lease(issued);
        }

        public Task ListenAsync(TransportProviderId provider, CancellationToken token) =>
            dispatcher.ListenAsync(_caller, provider, (session, _) =>
            {
                if (session.GetLongTermPeer() is { } p) peers.RememberPeer(p, null);
                return Task.CompletedTask;
            }, token);

        public Task ForgetPeerAsync(PeerId peer, CancellationToken token)
        {
            authority.RevokeTemporaryPeer(peer);
            peers.RevokePeer(peer);
            return Task.CompletedTask;
        }

        private sealed class Lease(ConfirmedConnectionDispatcher.OwnedInvitation inner) : IPeerInvitationLease
        {
            public ProtocolInvitationDocument Document => inner.Document;
            public Task CloseAsync(CancellationToken token) => inner.DisposeAsync().AsTask();
        }
    }

    private sealed class CandidateOpusSenderPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("candidate.audio.opus-sender"),
            Publisher = "modi.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Business, PluginRole.CoreService],
            ProvidedCapabilities = [CapabilityId.Parse("business.audio.send")],
            ProvidedServices = [new(CapabilityId.Parse("business.audio.send"), "0.1.0")],
            RemoteRequirements = [new(CapabilityId.Parse("business.audio.receive"), "^0.1.0")],
            ServiceDependencies = [new(BusinessChannelServicesPlugin.FactoryCapability, "^0.1.0")],
        };

        private readonly Dictionary<BusinessInstanceId, IChannelLease> _lanes = [];

        public ProvidedService GetContract() => new(CapabilityId.Parse("business.audio.send"), "0.1.0");
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher) =>
            publisher.Publish<IBusinessCapability>(CapabilityId.Parse("business.audio.send"), _ => this);

        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context);

        private sealed class Instance(CandidateOpusSenderPlugin parent, IBusinessContext context) : IBusinessInstance
        {
            private IServiceLease<IChannelFactory>? _factory;
            private IChannelLease? _lane;
            public BusinessInstanceSnapshot Snapshot { get; private set; } =
                new(context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);

            public async Task StartAsync(CancellationToken token)
            {
                _factory = await context.Services.AcquireAsync<IChannelFactory>(BusinessChannelServicesPlugin.FactoryCapability, token);
                _lane = await _factory.Service.OpenAsync(
                    ChannelId.Parse("audio/primary"), CapabilityId.Parse("business.audio.send"), ChannelFlowDirection.SendOnly, token);
                await _lane.UpdateLocalPropertiesAsync(new([new("audio.route", "1")]), token);
                await foreach (var props in _lane.WatchPeerPropertiesAsync(token).WithCancellation(token))
                {
                    if (props.Values.SingleOrDefault(p => p.Name == "audio.route-ack")?.Value == "1")
                        break;
                }
                lock (parent._lanes) parent._lanes[context.Request.Id] = _lane;
                Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            }

            public async Task StopAsync(CancellationToken token)
            {
                lock (parent._lanes) parent._lanes.Remove(context.Request.Id);
                if (_lane != null) await _lane.ReleaseAsync(token);
                if (_factory != null) await _factory.DisposeAsync();
                Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
            }
        }

        public async Task EmitOpusFramesAsync(BusinessInstanceId id, int frameCount, CancellationToken token)
        {
            IChannelLease? lane;
            lock (_lanes) _lanes.TryGetValue(id, out lane);
            Assert.NotNull(lane);
#pragma warning disable CS0618
            var opus = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
            var pcm = new short[960];
            var packet = new byte[4096];
            for (int f = 0; f < frameCount; f++)
            {
                for (int s = 0; s < pcm.Length; s++)
                    pcm[s] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * (f * pcm.Length + s) / 48000.0) * 12000.0);
                int count = opus.Encode(pcm, 0, pcm.Length, packet, 0, packet.Length);
                await lane!.SendAsync(packet.AsMemory(0, count).ToArray(), token);
                await Task.Delay(8, token);
            }
#pragma warning restore CS0618
        }
    }

    private sealed class ProviderScopedChannelProbePlugin(string pluginId, IReadOnlyList<TransportProviderId> allowedProviders)
        : IPlugin, IBusinessPlugin
    {
        public PluginManifest Declaration { get; } = new()
        {
            Id = PluginId.Parse(pluginId),
            Publisher = "community.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Business],
            ProvidedCapabilities = [CapabilityId.Parse("sample.peer")],
            RemoteRequirements = [new(CapabilityId.Parse("sample.peer"), "^0.1.0")],
            ServiceDependencies = [new(BusinessChannelServicesPlugin.FactoryCapability, "^0.1.0")],
        };

        public Dictionary<BusinessInstanceId, IChannelMessageLease> Lanes { get; } = [];
        private readonly IReadOnlyList<TransportProviderId> _allowedProviders = allowedProviders;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context);

        private sealed class Instance(ProviderScopedChannelProbePlugin parent, IBusinessContext context) : IBusinessInstance
        {
            private IServiceLease<IChannelFactory>? _factory;
            private IChannelMessageLease? _lane;
            public BusinessInstanceSnapshot Snapshot { get; private set; } =
                new(context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);

            public async Task StartAsync(CancellationToken token)
            {
                _factory = await context.Services.AcquireAsync<IChannelFactory>(BusinessChannelServicesPlugin.FactoryCapability, token);
                _lane = await _factory.Service.OpenMessagesAsync(
                    ChannelId.Parse("sample/scoped"), CapabilityId.Parse("sample.peer"), ChannelFlowDirection.Duplex,
                    parent._allowedProviders, token);
                parent.Lanes[context.Request.Id] = _lane;
                Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            }

            public async Task StopAsync(CancellationToken token)
            {
                parent.Lanes.Remove(context.Request.Id);
                if (_lane != null) await _lane.ReleaseAsync(token);
                if (_factory != null) await _factory.DisposeAsync();
                Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
            }
        }
    }

    private sealed class CandidateDuplexCapabilityService : IPlugin, IServicePlugin, IBusinessCapability
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("candidate.sample.peer.capability"),
            Publisher = "community.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.CoreService],
            ProvidedServices = [new(CapabilityId.Parse("sample.peer"), "0.1.0")],
        };

        public ProvidedService GetContract() => new(CapabilityId.Parse("sample.peer"), "0.1.0");
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher) =>
            publisher.Publish<IBusinessCapability>(CapabilityId.Parse("sample.peer"), _ => this);
    }

    private sealed class MinimalAlternateUiPlugin(
        IPeerConnectionCommands connections,
        IPairingAdmissionCommands pairing,
        IBusinessInstanceCommands business)
        : IPlugin, IPeerSnapshotObserver, ISessionSnapshotObserver, ITrustSnapshotObserver
    {
        private IServiceLease<IPeerUpdates>? _peerUpdates;
        private IServiceLease<ISessionUpdates>? _sessionUpdates;
        private IServiceLease<ITrustDomainDirectory>? _trustDir;
        private IServiceLease<ITrustUpdates>? _trustUpdates;
        public IPeerConnectionCommands Connections => connections;
        public IPairingAdmissionCommands Pairing => pairing;
        public IBusinessInstanceCommands Business => business;
        public volatile SessionDirectorySnapshot? LatestSessionDirectory;
        public int ObservedTrustSnapshots;
        public volatile bool Released;

        public async Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            _peerUpdates = await context.Services.AcquireAsync<IPeerUpdates>(CapabilityId.Parse("peer.updates"), token);
            _sessionUpdates = await context.Services.AcquireAsync<ISessionUpdates>(CapabilityId.Parse("session.updates"), token);
            _trustDir = await context.Services.AcquireAsync<ITrustDomainDirectory>(CapabilityId.Parse("trust.directory"), token);
            _trustUpdates = await context.Services.AcquireAsync<ITrustUpdates>(CapabilityId.Parse("trust.updates"), token);
            _peerUpdates.Service.Subscribe(this);
            _sessionUpdates.Service.Subscribe(this);
            _trustUpdates.Service.Subscribe(this);
        }

        public TrustDomainViewSnapshot ReadTrustView() => _trustDir!.Service.GetSnapshot();
        public void OnSnapshot(PeerDirectorySnapshot snapshot) { }
        public void OnSnapshot(SessionDirectorySnapshot snapshot) => LatestSessionDirectory = snapshot;
        public void OnSnapshot(TrustDomainViewSnapshot snapshot) => Interlocked.Increment(ref ObservedTrustSnapshots);

        public async Task ReleaseAsync(CancellationToken token)
        {
            Released = true;
            if (_trustUpdates != null) await _trustUpdates.DisposeAsync();
            if (_trustDir != null) await _trustDir.DisposeAsync();
            if (_sessionUpdates != null) await _sessionUpdates.DisposeAsync();
            if (_peerUpdates != null) await _peerUpdates.DisposeAsync();
        }
    }

    private sealed class FullCandidateNode : IAsyncDisposable
    {
        private readonly Dictionary<TransportProviderId, PeerDirectory.Source> _sources = [];
        private long _obsSeq;
        public NextCoreStateStore Store { get; }
        public PeerId LocalPeer { get; }
        public PeerDirectory Peers { get; }
        public SessionRegistry SessionTopology { get; }
        public TransportRuntime Transports { get; }
        public SessionDirectoryPlugin Sessions { get; }
        public ConfirmedConnectionDispatcher Dispatcher { get; }
        public BusinessChannelServicesPlugin Channels { get; }
        public BusinessInstancesPlugin BusinessUi { get; }
        public FullCandidatePeerBridge Bridge { get; }
        public IPeerConnectionCommands ConnectionsUi => Bridge;
        public IPairingAdmissionCommands PairingUi => Bridge;
        public ITrustDomainDirectory TrustDirectory { get; }
        public ISessionDirectory SessionDirectoryView { get; }
        public PluginRuntimeHost Host { get; }
        public CandidateDuplexPlugin? DuplexProbe { get; private set; }
        public CandidateOpusSenderPlugin? OpusSender { get; }
        public CandidateAudioOutputPlatform? AudioPlatform { get; }
        public AudioReceiverPlugin? AudioReceiver { get; }

        private FullCandidateNode(
            NextCoreStateStore store,
            ProtectedLocalIdentity identity,
            IReadOnlyList<RoutedCandidateNetwork> networks,
            ControlledProtocolClock clock,
            (Func<byte[], byte[]> Protect, Func<byte[], byte[]> Unprotect) protection,
            bool includeAudioSender,
            bool includeAudioReceiver)
        {
            Store = store;
            LocalPeer = PeerId.Parse(store.GetSnapshot().LocalPeer);
            Peers = new PeerDirectory(() => clock.WallNow, new StatePeerMemoryStore(store));
            SessionTopology = new SessionRegistry(LocalPeer);
            SessionDirectoryView = SessionTopology.CreateView(PluginInstanceId.New());
            var pool = new ConnectionLeasePool(SessionTopology);
            var authority = new ProductProtocolAdmissionAuthority(
                store, identity, () => clock.NowUs, () => clock.WallNow, protection.Protect, protection.Unprotect);
            PluginRuntimeHost host = null!;
            Transports = new TransportRuntime(id => host.IsCurrentPlugin(id));
            var protocol = new RealCandidateProtocolPlugin(LocalPeer, authority, clock, () => Transports.GetProviders());
            Sessions = new SessionDirectoryPlugin(
                SessionTopology,
                pool,
                protocol,
                () => host.Snapshots.Single(s => s.Id == RealCandidateProtocolPlugin.Declaration.Id).InstanceId,
                (_, _) => Task.CompletedTask,
                async (session, scope, ct) => await session.PublishLocalCapabilitiesAsync(host.GetPublishedCapabilities, scope, ct));
            Dispatcher = new ConfirmedConnectionDispatcher(
                Peers, Transports, pool, Sessions, protocol,
                isCurrentCaller: id => host.IsCurrentPlugin(id),
                confirmInvitation: Peers.ConfirmInvitationTarget);
            Channels = new BusinessChannelServicesPlugin(
                id => host.IsCurrentPlugin(id),
                (owner, purpose, session) =>
                {
                    var snap = host.Snapshots.SingleOrDefault(s => s.InstanceId == owner && s.State == PluginRuntimeState.Initialized);
                    if (snap is null) return false;
                    var decl = host.Declarations.Single(d => d.Id == snap.Id);
                    return decl.ProvidedCapabilities.Contains(purpose) &&
                        decl.RemoteRequirements.All(req => session.PeerCapabilities.Count(
                            c => c.CapabilityId == req.CapabilityId && PluginVersionRange.Matches(req.ContractRange, c.ContractVersion)) == 1);
                },
                () => Transports.GetProviders());
            BusinessUi = new BusinessInstancesPlugin(() => host, Sessions, Channels, _ => false);
            Bridge = new FullCandidatePeerBridge(Peers, Transports, Sessions, Dispatcher, authority, LocalPeer);

            var trust = new TrustDomainService(
                store,
                Sessions.GetProtocolSessions,
                SessionTopology.GetSnapshot,
                Peers.GetSnapshot,
                seed => HostIdentityCrypto.PublicKey(seed),
                (seed, msg) => HostIdentityCrypto.Sign(seed, msg.Span));
            TrustDirectory = trust.CreateDirectoryView();

            var defs = new List<HostPluginDefinition>
            {
                new(RealCandidateProtocolPlugin.Declaration, () => protocol),
                new(PeerDirectoryPlugin.Declaration, () => new PeerDirectoryPlugin(Peers)),
                new(TransportRuntime.Declaration, () => Transports),
            };
            foreach (var net in networks)
            {
                var transport = new RoutedPeerTransport(net, LocalPeer);
                defs.Add(new(transport.Declaration, () => transport,
                    AttachNative: (p, res, t) => Transports.AttachAsync(transport.Declaration, p, res, t)));
            }
            defs.AddRange([
                new(SessionDirectoryPlugin.Declaration, () => Sessions),
                new(TrustCorePlugin.Declaration, () => new TrustCorePlugin(trust)),
                new(ConfirmedConnectionDispatcher.Declaration, () => Dispatcher),
                new(BusinessChannelServicesPlugin.Declaration, () => Channels),
                new(BusinessInstancesPlugin.Declaration, () => BusinessUi),
                new(FullCandidatePeerBridge.Declaration, () => Bridge),
            ]);

            if (includeAudioSender)
            {
                OpusSender = new CandidateOpusSenderPlugin();
                defs.Add(new(CandidateOpusSenderPlugin.Declaration, () => OpusSender));
            }
            if (includeAudioReceiver)
            {
                AudioPlatform = new CandidateAudioOutputPlatform();
                AudioReceiver = new AudioReceiverPlugin();
                defs.Add(new(CandidateAudioOutputPlatform.Declaration, () => AudioPlatform));
                defs.Add(new(AudioReceiverPlugin.Declaration, () => AudioReceiver));
            }

            Host = host = new PluginRuntimeHost(defs);
        }

        public static async Task<FullCandidateNode> OpenAsync(
            string profilePath,
            IReadOnlyList<RoutedCandidateNetwork> networks,
            ControlledProtocolClock clock,
            bool initializeTrustDomain = false,
            (Func<byte[], byte[]> Protect, Func<byte[], byte[]> Unprotect)? protection = null,
            bool includeAudioSender = false,
            bool includeAudioReceiver = false)
        {
            Directory.CreateDirectory(profilePath);
            var prot = protection ?? CreateStaticProtection();
            var identity = new ProtectedLocalIdentity(
                profilePath, prot.Protect, prot.Unprotect,
                seed => HostIdentityCrypto.PublicKey(seed),
                (seed, msg) => HostIdentityCrypto.Sign(seed, msg.Span));
            ProtectedLocalIdentity? trustRoot = initializeTrustDomain
                ? new ProtectedLocalIdentity(
                    profilePath, prot.Protect, prot.Unprotect,
                    seed => HostIdentityCrypto.PublicKey(seed),
                    (seed, msg) => HostIdentityCrypto.Sign(seed, msg.Span),
                    trustDomainRoot: true)
                : null;
            var store = NextCoreStateStore.OpenBound(profilePath, identity, key => HostIdentityCrypto.InitialPeerId(key), trustRoot);
            if (initializeTrustDomain && store.GetSnapshot().TrustDomain is null)
                store.CreateFirstTrustDomain();
            var node = new FullCandidateNode(store, identity, networks, clock, prot, includeAudioSender, includeAudioReceiver);
            await node.Host.InitializeAsync();
            return node;
        }

        public async Task InstallDuplexProbeAsync()
        {
            var capSvc = new CandidateDuplexCapabilityService();
            Host.RegisterExternal(new(CandidateDuplexCapabilityService.Declaration, () => capSvc));
            await Host.ActivateExternalAsync(CandidateDuplexCapabilityService.Declaration.Id);

            var probe = new CandidateDuplexPlugin();
            DuplexProbe = probe;
            Host.RegisterExternal(new(CandidateDuplexPlugin.Declaration, () => probe));
            await Host.ActivateExternalAsync(CandidateDuplexPlugin.Declaration.Id);
        }

        public Guid ObservePeer(TransportProviderId provider, PeerId targetPeer, string displayName)
        {
            if (!_sources.TryGetValue(provider, out var src))
                _sources[provider] = src = Peers.OpenSource(provider);
            long seq = Interlocked.Increment(ref _obsSeq);
            var ep = TransportEndpoint.Parse($"routed://{provider.Value}/peer:{targetPeer.Value}");
            src.Observe($"{targetPeer.Value[..12]}-{seq}", seq, ep, displayName, targetPeer);
            return Peers.GetSnapshot().Observations.Last(o => o.Provider == provider && o.Endpoint == ep).Id;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var src in _sources.Values) src.Dispose();
            await Host.ShutdownAsync(CancellationToken.None);
            Store.Dispose();
        }
    }
}
