#if MODI_PROTOCOL_INTEGRATION
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Desktop.Composition;
using MoDi.Peers;
using MoDi.Runtime;
using MoDi.Sessions;
using MoDi.State;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolIntegrationAdmissionTests
{
    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Issued_qr_admits_exact_native_sessions_on_both_hosts(TransportDeliveryMode mode)
    {
        var root = Directory.CreateTempSubdirectory("modi-integration-admission-");
        try
        {
            var crypto = ApprovedProtocolPlugin.GetIntegrationIdentityCrypto();
            var leftRoot = Path.Combine(root.FullName, "left");
            var rightRoot = Path.Combine(root.FullName, "right");
            var leftKey = TestIdentity(leftRoot, crypto);
            var rightKey = TestIdentity(rightRoot, crypto);
            using var leftState = NextCoreStateStore.OpenBound(leftRoot, leftKey, crypto.InitialPeerId);
            using var rightState = NextCoreStateStore.OpenBound(rightRoot, rightKey, crypto.InitialPeerId);
            var leftPeer = PeerId.Parse(leftState.GetSnapshot().LocalPeer);
            var rightPeer = PeerId.Parse(rightState.GetSnapshot().LocalPeer);
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);
            var left = new ApprovedProtocolPlugin(leftPeer, new Authority(leftState, leftKey), NowUs);
            var right = new ApprovedProtocolPlugin(rightPeer, new Authority(rightState, rightKey), NowUs);
            var leftHost = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => left)]);
            var rightHost = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => right)]);
            await leftHost.InitializeAsync();
            await rightHost.InitializeAsync();
            var invitationScope = new OwnedResourceScope();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var provider = TransportProviderId.Parse("community.test");
                var descriptor = new TransportProviderDescriptor(provider, mode, 1200);
                var invitation = await right.CreateInvitationAsync(rightPeer,
                    [new(provider, TransportEndpoint.Parse("fixture:qr"))], DateTimeOffset.UtcNow.AddMinutes(1),
                    invitationScope, timeout.Token);
                var connection = ConnectionId.New();
                var generation = ExecutionGeneration.From(1);
                var leftBinding = new ProtocolAdmissionBinding(leftPeer, rightPeer, connection, generation, false);
                var rightBinding = new ProtocolAdmissionBinding(rightPeer, null, connection, generation, true);
                var leftWire = new Wire(leftBinding, descriptor, invitation.Presentation);
                var rightWire = new Wire(rightBinding, descriptor, null);
                leftWire.Other = rightWire;
                rightWire.Other = leftWire;

                var accepting = right.AdmitAsync(rightBinding, rightWire, timeout.Token);
                var dialing = left.AdmitAsync(leftBinding, leftWire, timeout.Token);
                await Task.WhenAll(dialing, accepting);
                var leftAdmission = await dialing;
                var rightAdmission = await accepting;
                try
                {
                    Assert.Equal(rightPeer, leftAdmission.VerifiedPeer);
                    Assert.Equal(leftPeer, rightAdmission.VerifiedPeer);
                    Assert.True(Assert.Single(leftState.GetSnapshot().Admissions!).Confirmed);
                    Assert.True(Assert.Single(rightState.GetSnapshot().Admissions!).Confirmed);

                    var leftUsage = leftWire.Bind(leftHost.Snapshots.Single().InstanceId, rightPeer);
                    var rightUsage = rightWire.Bind(rightHost.Snapshots.Single().InstanceId, leftPeer);
                    var leftSession = await leftAdmission.BindSessionAsync(leftUsage.Binding, leftUsage, timeout.Token);
                    var rightSession = await rightAdmission.BindSessionAsync(rightUsage.Binding, rightUsage, timeout.Token);
                    try
                    {
                        Assert.True(left.IsCurrentAuthenticated(leftUsage.Binding));
                        Assert.True(right.IsCurrentAuthenticated(rightUsage.Binding));
                        await Assert.IsAssignableFrom<IProtocolLocalCapabilities>(leftSession).UpdateLocalCapabilitiesAsync(
                            [new(CapabilityId.Parse("business.audio.send"), "0.1.0")], timeout.Token);
                        await Assert.IsAssignableFrom<IProtocolLocalCapabilities>(rightSession).UpdateLocalCapabilitiesAsync(
                            [new(CapabilityId.Parse("business.audio.receive"), "0.1.0")], timeout.Token);
                        await Assert.IsAssignableFrom<IProtocolLocalCapabilities>(leftSession).UpdateLocalCapabilitiesAsync([], timeout.Token);
                        rightState.Revoke(leftPeer);
                        Assert.False(right.IsCurrentAuthenticated(rightUsage.Binding));
                    }
                    finally { await Task.WhenAll(leftSession.CloseAsync(default), rightSession.CloseAsync(default)); }

                    Assert.Equal(1, leftUsage.Releases);
                    Assert.Equal(1, rightUsage.Releases);
                }
                finally { await Task.WhenAll(leftAdmission.CloseAsync(default), rightAdmission.CloseAsync(default)); }

                var idleInput = new Wire(rightBinding with { ConnectionId = ConnectionId.New() }, descriptor, null);
                var waiting = right.AdmitAsync(idleInput.Binding, idleInput, timeout.Token);
                await idleInput.Reading.Task.WaitAsync(timeout.Token);
                await right.ReleaseAsync(timeout.Token);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
                Assert.True(idleInput.ReaderStopped.Task.IsCompletedSuccessfully);
            }
            finally
            {
                await invitationScope.StopAsync(default);
                await leftHost.ShutdownAsync(default);
                await rightHost.ShutdownAsync(default);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Durable_trust_persists_across_host_restart_for_explicit_and_retained_reconnect_and_rejects_revoked_peer(TransportDeliveryMode mode)
    {
        var root = Directory.CreateTempSubdirectory("modi-integration-reconnect-");
        try
        {
            var crypto = ApprovedProtocolPlugin.GetIntegrationIdentityCrypto();
            var leftRoot = Path.Combine(root.FullName, "left");
            var rightRoot = Path.Combine(root.FullName, "right");
            var leftProtection = TestProtection();
            var rightProtection = TestProtection();
            var provider = TransportProviderId.Parse("community.test");
            var endpoint = TransportEndpoint.Parse("fixture:reconnect");
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);
            var network = new SimulatedNetwork(provider, mode);

            PeerId leftPeer, rightPeer;
            string expectedLogicalSession;

            // Phase 1: QR admission (entry=1) + in-process TrustedReconnect via DurableRecoveryOperation (entry=4).
            {
                var leftKey = OpenProtectedIdentity(leftRoot, leftProtection, crypto);
                var rightKey = OpenProtectedIdentity(rightRoot, rightProtection, crypto);
                using var leftState = NextCoreStateStore.OpenBound(leftRoot, leftKey, crypto.InitialPeerId);
                using var rightState = NextCoreStateStore.OpenBound(rightRoot, rightKey, crypto.InitialPeerId);
                await using var leftHost = await PeerStack.StartAsync(leftState, leftKey, network, "business.audio.send", NowUs);
                await using var rightHost = await PeerStack.StartAsync(rightState, rightKey, network, "business.audio.receive", NowUs);
                leftPeer = leftHost.LocalPeer;
                rightPeer = rightHost.LocalPeer;

                var status = leftHost.Protocol.GetSnapshot();
                Assert.Null(status.Failure);
                Assert.Contains(status.SupportedFeatures, item => item.CapabilityId.Value == "protocol.admission" && item.ContractVersion == "0.1.0");
                Assert.Contains(status.SupportedFeatures, item => item.CapabilityId.Value == "protocol.sessions" && item.ContractVersion == "0.1.0");

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var accepted = System.Threading.Channels.Channel.CreateUnbounded<ProtocolSessionOwner>();
                var listening = rightHost.Connections.ListenAsync(rightHost.Caller, provider, (session, _) =>
                {
                    accepted.Writer.TryWrite(session);
                    return Task.CompletedTask;
                }, listenStop.Token);
                await rightHost.Transport.WaitListeningAsync(timeout.Token);

                var invitation = await rightHost.Connections.PrepareInvitationAsync(rightHost.Caller, rightPeer, [provider], timeout.Token);
                var qrConfirmation = await leftHost.Connections.ConfirmInvitationAsync(leftHost.Caller, invitation.Document.Presentation,
                    new(provider, endpoint), timeout.Token);
                var qrInitiator = await leftHost.Connections.ConnectInvitationAsync(leftHost.Caller, qrConfirmation,
                    invitation.Document.Presentation, timeout.Token);
                var qrResponder = await accepted.Reader.ReadAsync(timeout.Token);

                Assert.Equal(rightPeer, qrInitiator.GetLongTermPeer());
                Assert.Equal(leftPeer, qrResponder.GetLongTermPeer());
                leftHost.Peers.RememberPeer(rightPeer, "right");
                rightHost.Peers.RememberPeer(leftPeer, "left");
                await WaitCapabilitiesAsync(qrInitiator, "business.audio.receive", timeout.Token);
                await WaitCapabilitiesAsync(qrResponder, "business.audio.send", timeout.Token);

                var leftSaved = Assert.Single(leftState.GetSnapshot().Admissions!);
                var rightSaved = Assert.Single(rightState.GetSnapshot().Admissions!);
                Assert.True(leftSaved.Confirmed);
                Assert.True(rightSaved.Confirmed);
                Assert.Equal(leftSaved.LogicalSession, rightSaved.LogicalSession);
                expectedLogicalSession = leftSaved.LogicalSession;

                var retained = leftHost.Connections.RetainAuthenticatedTarget(leftHost.Caller, qrConfirmation, qrInitiator);
                leftHost.Peers.ClearTarget(leftHost.Caller, qrConfirmation);
                await invitation.DisposeAsync();
                await Task.WhenAll(qrInitiator.CloseAsync(default), qrResponder.CloseAsync(default));

                leftState.BeginManualRecovery("client.audio", rightPeer, provider);
                ProtocolSessionOwner? retainedInitiator = null;
                var recovery = new DurableRecoveryOperation(leftState, "client.audio",
                    () => leftHost.Peers.GetSnapshot().Peers.Any(p => p.Id == rightPeer && p.Trust == PeerTrustState.Remembered),
                    _ => Task.CompletedTask,
                    async ct =>
                    {
                        retainedInitiator = await leftHost.Connections.ConnectRetainedAsync(leftHost.Caller, retained, ct);
                        return retainedInitiator.GetSnapshot().Phase == ProtocolSessionPhase.Authenticated;
                    },
                    () => { }, TimeSpan.FromMilliseconds(20));
                Assert.True(await recovery.RunAsync().WaitAsync(timeout.Token));
                Assert.NotNull(retainedInitiator);
                Assert.Equal(ConnectionIntent.TrustedReconnect, leftHost.Transport.LastConnectRequest?.Intent);
                var retainedResponder = await accepted.Reader.ReadAsync(timeout.Token);
                Assert.Equal(rightPeer, retainedInitiator!.GetLongTermPeer());
                Assert.Equal(leftPeer, retainedResponder.GetLongTermPeer());
                await WaitCapabilitiesAsync(retainedInitiator, "business.audio.receive", timeout.Token);
                await WaitCapabilitiesAsync(retainedResponder, "business.audio.send", timeout.Token);

                await recovery.StopAsync();
                leftHost.Connections.ReleaseRetainedTarget(leftHost.Caller, retained);
                await Task.WhenAll(retainedInitiator.CloseAsync(default), retainedResponder.CloseAsync(default));
                await listenStop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
            }

            // Phase 2: Full host + NextCoreStateStore restart -> non-QR ExplicitTarget reconnect (entry=4) + revocation rejection.
            {
                var leftKey = OpenProtectedIdentity(leftRoot, leftProtection, crypto);
                var rightKey = OpenProtectedIdentity(rightRoot, rightProtection, crypto);
                using var leftState = NextCoreStateStore.OpenBound(leftRoot, leftKey, crypto.InitialPeerId);
                using var rightState = NextCoreStateStore.OpenBound(rightRoot, rightKey, crypto.InitialPeerId);
                Assert.Equal(expectedLogicalSession, Assert.Single(leftState.GetSnapshot().Admissions!).LogicalSession);
                Assert.Equal(expectedLogicalSession, Assert.Single(rightState.GetSnapshot().Admissions!).LogicalSession);

                await using var leftHost = await PeerStack.StartAsync(leftState, leftKey, network, "business.audio.send", NowUs);
                await using var rightHost = await PeerStack.StartAsync(rightState, rightKey, network, "business.audio.receive", NowUs);

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var accepted = System.Threading.Channels.Channel.CreateUnbounded<ProtocolSessionOwner>();
                var listening = rightHost.Connections.ListenAsync(rightHost.Caller, provider, (session, _) =>
                {
                    accepted.Writer.TryWrite(session);
                    return Task.CompletedTask;
                }, listenStop.Token);
                await rightHost.Transport.WaitListeningAsync(timeout.Token);

                var source = leftHost.Peers.OpenSource(provider);
                source.Observe("right", 1, endpoint, "Right Host", rightPeer, TimeSpan.FromMinutes(2));
                var explicitTarget = leftHost.Peers.ConfirmTarget(leftHost.Caller, leftHost.Peers.GetSnapshot().Observations.Single().Id);
                var reconnectedInitiator = await leftHost.Connections.ConnectAsync(leftHost.Caller, explicitTarget, timeout.Token);
                leftHost.Peers.ClearTarget(leftHost.Caller, explicitTarget);
                var reconnectedResponder = await accepted.Reader.ReadAsync(timeout.Token);

                Assert.Equal(ConnectionIntent.ExplicitTarget, leftHost.Transport.LastConnectRequest?.Intent);
                Assert.Equal(rightPeer, reconnectedInitiator.GetLongTermPeer());
                Assert.Equal(leftPeer, reconnectedResponder.GetLongTermPeer());
                Assert.Single(leftState.GetSnapshot().Admissions!);
                Assert.Single(rightState.GetSnapshot().Admissions!);
                await WaitCapabilitiesAsync(reconnectedInitiator, "business.audio.receive", timeout.Token);
                await WaitCapabilitiesAsync(reconnectedResponder, "business.audio.send", timeout.Token);

                // Live revocation immediately withdraws reconnected session authority on responder.
                rightHost.Peers.RevokePeer(leftPeer);
                Assert.False(rightHost.Protocol.IsCurrentAuthenticated(reconnectedResponder.GetSnapshot().Binding));
                Assert.Equal(ProtocolSessionPhase.Revoked, reconnectedResponder.GetSnapshot().Phase);
                await Task.WhenAll(reconnectedInitiator.CloseAsync(default), reconnectedResponder.CloseAsync(default));

                // Subsequent entry=4 reconnect from left is rejected by right because leftPeer is revoked on right.
                var rejectedByResponder = leftHost.Peers.ConfirmTarget(leftHost.Caller, leftHost.Peers.GetSnapshot().Observations.Single().Id);
                await Assert.ThrowsAnyAsync<Exception>(() => leftHost.Connections.ConnectAsync(leftHost.Caller, rejectedByResponder, timeout.Token));
                leftHost.Peers.ClearTarget(leftHost.Caller, rejectedByResponder);
                Assert.False(accepted.Reader.TryRead(out _));

                // Revoking rightPeer locally on left also rejects outgoing entry=4 reconnect before authentication.
                leftHost.Peers.RevokePeer(rightPeer);
                var rejectedLocally = leftHost.Peers.ConfirmTarget(leftHost.Caller, leftHost.Peers.GetSnapshot().Observations.Single().Id);
                await Assert.ThrowsAnyAsync<Exception>(() => leftHost.Connections.ConnectAsync(leftHost.Caller, rejectedLocally, timeout.Token));
                leftHost.Peers.ClearTarget(leftHost.Caller, rejectedLocally);

                for (var attempt = 0; attempt < 50 && rightHost.Connections.GetListenerFailures().Count < 2; attempt++)
                    await Task.Delay(20, timeout.Token);
                Assert.Equal(2, rightHost.Connections.GetListenerFailures().Count);

                await listenStop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listening);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task WaitCapabilitiesAsync(ProtocolSessionOwner session, string expectedCapability, CancellationToken token)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (session.GetSnapshot().PeerCapabilities.Any(item => item.CapabilityId.Value == expectedCapability))
                return;
            await Task.Delay(25, token);
        }
        Assert.Contains(session.GetSnapshot().PeerCapabilities, item => item.CapabilityId.Value == expectedCapability);
    }

    private static byte[] TestProtection()
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.GenerateKey();
        return aes.Key;
    }

    private static ProtectedLocalIdentity OpenProtectedIdentity(string root, byte[] key, ApprovedProtocolPlugin.IdentityCrypto crypto)
    {
        Directory.CreateDirectory(root);
        byte[] Transform(byte[] bytes, bool encrypt)
        {
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            return encrypt
                ? aes.EncryptCbc(bytes, new byte[16], System.Security.Cryptography.PaddingMode.PKCS7)
                : aes.DecryptCbc(bytes, new byte[16], System.Security.Cryptography.PaddingMode.PKCS7);
        }
        return new ProtectedLocalIdentity(root, bytes => Transform(bytes, true), bytes => Transform(bytes, false), crypto.PublicKey, crypto.Sign);
    }

    private sealed class SimulatedNetwork(TransportProviderId provider, TransportDeliveryMode mode)
    {
        private PeerTransport? _listener;
        internal readonly TransportProviderDescriptor Descriptor = new(provider, mode, 1200);
        internal void RegisterListener(PeerTransport? transport) => Volatile.Write(ref _listener, transport);
        internal PeerTransport RequireListener() => Volatile.Read(ref _listener) ?? throw new IOException("No active listener");
    }

    private sealed class PeerStack : IAsyncDisposable
    {
        internal PeerId LocalPeer { get; }
        internal PluginInstanceId Caller { get; } = PluginInstanceId.New();
        internal PeerDirectory Peers { get; }
        internal ApprovedProtocolPlugin Protocol { get; }
        internal PeerTransport Transport { get; }
        internal SessionDirectoryPlugin Sessions { get; }
        internal ConfirmedConnectionDispatcher Connections { get; }
        internal PluginRuntimeHost Host { get; }

        private PeerStack(NextCoreStateStore state, ProtectedLocalIdentity identity, SimulatedNetwork network, string localCapability, Func<ulong> nowUs)
        {
            LocalPeer = PeerId.Parse(state.GetSnapshot().LocalPeer);
            Peers = new PeerDirectory(memory: new StatePeerMemoryStore(state));
            var registry = new SessionRegistry(LocalPeer);
            var pool = new ConnectionLeasePool(registry);
            Protocol = new ApprovedProtocolPlugin(LocalPeer, new ProductProtocolAdmissionAuthority(state, identity), nowUs);
            Host = null!;
            var transports = new TransportRuntime(id => id == Caller || Host.IsCurrentPlugin(id));
            Sessions = new SessionDirectoryPlugin(registry, pool, Protocol,
                () => Host.Snapshots.Single(entry => entry.Id.Value == "core.protocol").InstanceId,
                sessionAuthenticated: (session, scope, ct) => session.PublishLocalCapabilitiesAsync(
                    () => [new(CapabilityId.Parse(localCapability), "0.1.0")], scope, ct));
            Connections = new ConfirmedConnectionDispatcher(Peers, transports, pool, Sessions, Protocol,
                id => id == Caller || Host.IsCurrentPlugin(id), Peers.ConfirmInvitationTarget);
            Transport = new PeerTransport(network);
            var transportManifest = new PluginManifest
            {
                Id = PluginId.Parse("test.transport"), Publisher = "modi.test", Version = "0.1.0",
                ApiRange = "*", Roles = [PluginRole.Transport],
            };
            Host = new PluginRuntimeHost([
                new(ApprovedProtocolPlugin.Declaration, () => Protocol),
                new(TransportRuntime.Declaration, () => transports),
                new(SessionDirectoryPlugin.Declaration, () => Sessions),
                new(ConfirmedConnectionDispatcher.Declaration, () => Connections),
                new(transportManifest, () => Transport, AttachNative: (p, c, t) => transports.AttachAsync(transportManifest, p, c, t)),
            ]);
        }

        internal static async Task<PeerStack> StartAsync(NextCoreStateStore state, ProtectedLocalIdentity identity,
            SimulatedNetwork network, string localCapability, Func<ulong> nowUs)
        {
            var stack = new PeerStack(state, identity, network, localCapability, nowUs);
            await stack.Host.InitializeAsync();
            return stack;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.ShutdownAsync(default);
            Peers.Close();
        }
    }

    private sealed class PeerTransport(SimulatedNetwork network) : IPlugin, ITransport, ITransportConnector, ITransportPreparation, ITransportListener
    {
        private System.Threading.Channels.Channel<ITransportConnection>? _incoming;
        private TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TransportProviderDescriptor Descriptor => network.Descriptor;
        internal TransportConnectRequest? LastConnectRequest { get; private set; }
        internal Task WaitListeningAsync(CancellationToken token) => _listening.Task.WaitAsync(token);
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token)
        {
            network.RegisterListener(null);
            _incoming?.Writer.TryComplete();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<TransportEndpoint>> PrepareLocalEndpointsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TransportEndpoint>>([TransportEndpoint.Parse("fixture:reconnect")]);

        public async IAsyncEnumerable<ITransportConnection> AcceptAsync([EnumeratorCancellation] CancellationToken token)
        {
            var channel = System.Threading.Channels.Channel.CreateUnbounded<ITransportConnection>();
            _incoming = channel;
            network.RegisterListener(this);
            _listening.TrySetResult();
            try
            {
                await foreach (var wire in channel.Reader.ReadAllAsync(token))
                    yield return wire;
            }
            finally
            {
                network.RegisterListener(null);
                _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token)
        {
            LastConnectRequest = request;
            var listener = network.RequireListener();
            var client = new DuplexConnection(network.Descriptor);
            var server = new DuplexConnection(network.Descriptor);
            client.Other = server;
            server.Other = client;
            await listener._incoming!.Writer.WriteAsync(server, token);
            return client;
        }
    }

    private sealed class DuplexConnection(TransportProviderDescriptor descriptor) : ITransportConnection
    {
        private readonly System.Threading.Channels.Channel<byte[]> _inbound = System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        internal DuplexConnection Other { get; set; } = null!;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor => descriptor;
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;

        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            if (State != TransportConnectionState.Connected) throw new IOException("Connection closed");
            if (descriptor.DeliveryMode == TransportDeliveryMode.ByteStream && bytes.Length > 11)
            {
                await Other._inbound.Writer.WriteAsync(bytes[..11].ToArray(), token);
                await Other._inbound.Writer.WriteAsync(bytes[11..].ToArray(), token);
            }
            else
            {
                await Other._inbound.Writer.WriteAsync(bytes.ToArray(), token);
            }
            return new(bytes.Length);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var chunk in _inbound.Reader.ReadAllAsync(token))
                yield return chunk;
        }

        public Task CloseAsync(CancellationToken token)
        {
            State = TransportConnectionState.Closed;
            _inbound.Writer.TryComplete();
            Other._inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }
    }

    private static ProtectedLocalIdentity TestIdentity(string root, ApprovedProtocolPlugin.IdentityCrypto crypto)
    {
        Directory.CreateDirectory(root);
        using var protection = System.Security.Cryptography.Aes.Create();
        protection.GenerateKey();
        var key = protection.Key;
        byte[] Transform(byte[] bytes, bool encrypt)
        {
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            return encrypt
                ? aes.EncryptCbc(bytes, new byte[16], System.Security.Cryptography.PaddingMode.PKCS7)
                : aes.DecryptCbc(bytes, new byte[16], System.Security.Cryptography.PaddingMode.PKCS7);
        }
        var identity = new ProtectedLocalIdentity(root, bytes => Transform(bytes, true),
            bytes => Transform(bytes, false), crypto.PublicKey, crypto.Sign);
        return identity;
    }

    private sealed class Authority(NextCoreStateStore store, ProtectedLocalIdentity identity) : IProtocolAdmissionAuthority
    {
        public byte[] ReadPublicKey() => identity.ReadPublicKey();
        public byte[] Sign(byte[] key, ReadOnlyMemory<byte> exactMessage) => identity.Sign(key, exactMessage);
        public bool ConsumeInvitation(ProtocolInvitationUse use, long now) => store.TryConsumeQrInvitation(
            new(use.Id, use.VerifiedPeer.Value, use.Attempt, use.BindingDigest, 1, use.ExpiresAtUnixSeconds), now);
        public long? Evaluate(PeerId peer) => 1;
        public Func<Func<bool>> Stage(ProtocolAdmissionEvidence evidence)
        {
            var pending = store.StageLongTermAdmission(new(evidence.Instance, evidence.LogicalSession,
                evidence.LocalPeer.Value, evidence.VerifiedPeer.Value, evidence.IdentityAlgorithm, evidence.PublicKey,
                evidence.BindingDigest, evidence.MechanismDigest, evidence.Authorization, evidence.Revision,
                evidence.Deadline, evidence.PermissionDigest, false));
            return () =>
            {
                store.ConfirmLongTermAdmission(pending);
                return () => store.IsCurrentConfirmedAdmission(pending);
            };
        }
    }

    private sealed class Wire(ProtocolAdmissionBinding binding, TransportProviderDescriptor descriptor, string? invitation)
        : IProtocolInvitationAdmissionUsage
    {
        private readonly Channel<byte[]> _received = System.Threading.Channels.Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        public Wire Other { get; set; } = null!;
        internal TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReaderStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProtocolAdmissionBinding Binding => binding;
        public TransportProviderDescriptor Descriptor => descriptor;
        public bool IsActive { get; private set; } = true;
        public string? GetInvitationPresentation() => IsActive ? invitation : null;

        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> record, CancellationToken token)
        {
            if (descriptor.DeliveryMode == TransportDeliveryMode.ByteStream)
            {
                await Other._received.Writer.WriteAsync(record[..11].ToArray(), token);
                await Other._received.Writer.WriteAsync(record[11..].ToArray(), token);
            }
            else await Other._received.Writer.WriteAsync(record.ToArray(), token);
            return new(record.Length);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            Reading.TrySetResult();
            try
            {
                await foreach (var record in _received.Reader.ReadAllAsync(token)) yield return record;
            }
            finally { ReaderStopped.TrySetResult(); }
        }

        internal BoundUsage Bind(PluginInstanceId owner, PeerId verified)
        {
            IsActive = false;
            return new(this, owner, new(binding.LocalPeer, verified, SessionId.Parse(Guid.NewGuid().ToString("N")),
                binding.ConnectionId, binding.AttemptGeneration));
        }
    }

    private sealed class BoundUsage(Wire wire, PluginInstanceId owner, ProtocolSessionBinding binding) : IProtocolConnectionUsage
    {
        private int _releases;
        internal int Releases => Volatile.Read(ref _releases);
        public PluginInstanceId OwnerId => owner;
        public ProtocolSessionBinding Binding => binding;
        public TransportProviderDescriptor Descriptor => wire.Descriptor;
        public bool IsActive => Releases == 0;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> record, CancellationToken token) => wire.SendAsync(record, token);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => wire.ReceiveAsync(token);
        public Task ReleaseAsync(CancellationToken token)
        {
            Interlocked.Increment(ref _releases);
            return Task.CompletedTask;
        }
    }
}
#endif
