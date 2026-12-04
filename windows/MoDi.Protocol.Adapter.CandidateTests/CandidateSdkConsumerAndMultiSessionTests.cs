using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Concentus.Enums;
using Concentus.Structs;
using AsyncChannel = System.Threading.Channels.Channel;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Desktop.Composition;
using MoDi.Plugin.Hosting;
using MoDi.Plugins.Audio.Business;
using MoDi.Protocol;
using MoDi.Runtime;
using MoDi.Sessions;
using MoDi.State;
using Xunit;
using PeerDirectory = MoDi.Peers.PeerDirectory;
using PeerDirectoryPlugin = MoDi.Peers.PeerDirectoryPlugin;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Candidate_public_ui_commands_run_sample_peer_plugin_and_enforce_idle_close_guards(
        TransportDeliveryMode delivery)
    {
        Assert.True(Verified.Value);
        Assert.Equal("0.1.28", PluginApiMetadata.Version);
        Assert.Equal(1, PluginApiMetadata.AbiEpoch);

        var root = Directory.CreateTempSubdirectory("modi-candidate-sdk-consumer-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var provider = TransportProviderId.Parse("community.test");
            var endpoint = TransportEndpoint.Parse("fixture:sdk-consumer");
            var network = new CandidateConsumerNetwork(provider, delivery);
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);

            await using var left = await PublicConsumerNode.OpenAsync(Path.Combine(root.FullName, "left"), network, NowUs);
            await using var right = await PublicConsumerNode.OpenAsync(Path.Combine(root.FullName, "right"), network, NowUs);

            await left.InstallSamplePluginsAsync(timeout.Token);
            await right.InstallSamplePluginsAsync(timeout.Token);

            // Public UI consumer contracts only: IPeerConnectionCommands + IBusinessInstanceCommands.
            IPeerConnectionCommands leftConnections = left.ConnectionsUi;
            IPeerConnectionCommands rightConnections = right.ConnectionsUi;
            IBusinessInstanceCommands leftBusiness = left.BusinessUi;
            IBusinessInstanceCommands rightBusiness = right.BusinessUi;

            Assert.Contains(leftConnections.GetProviders(), item => item.Id == provider && item.DeliveryMode == delivery);

            // 1. Without an authenticated session, starting sample.peer via host or fabricated session fails explicitly.
            var blocked = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                var unauthenticated = left.Host.CreateBusiness(PluginId.Parse("sample.peer"), BusinessScope.ForPeer(right.LocalPeer));
                try { await unauthenticated.StartAsync(); }
                finally { await unauthenticated.StopAsync(CancellationToken.None); }
            });
            Assert.True(blocked is ServiceAccessException or ProtocolCapabilityUnavailableException or NotSupportedException);

            // 2. Local sample.local business runs independently of peer sessions.
            var localRequest = await leftBusiness.PrepareAsync(PluginId.Parse("sample.local"), null, timeout.Token);
            Assert.Equal(BusinessInstanceState.Running, (await leftBusiness.StartAsync(localRequest, timeout.Token)).State);

            // 3. Authorize listener, create & read QR invitation, and connect via IPeerConnectionCommands.
            using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var listening = rightConnections.ListenAsync(provider, listenStop.Token);
            await right.Transport.WaitListeningAsync(timeout.Token);

            var invitation = await rightConnections.CreateInvitationAsync([provider], timeout.Token);
            try
            {
                var parsed = await leftConnections.ReadInvitationAsync(invitation.Document.Presentation, timeout.Token);
                Assert.Equal(right.LocalPeer, parsed.ExpectedPeer);
                var selected = Assert.Single(parsed.Endpoints);

                var leftSnapshot = await leftConnections.ConnectInvitationAsync(
                    invitation.Document.Presentation, selected, timeout.Token);
                Assert.Equal(ProtocolSessionPhase.Authenticated, leftSnapshot.Phase);

                await WaitUntilCandidateAsync(() => rightConnections.GetSessions().Count == 1, timeout.Token);
                var rightSnapshot = Assert.Single(rightConnections.GetSessions());
                Assert.Equal(ProtocolSessionPhase.Authenticated, rightSnapshot.Phase);

                // Wait for published sample.peer 0.1.0 capability negotiation across the 0.2.0 session.
                using (var capWait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
                {
                    capWait.CancelAfter(TimeSpan.FromSeconds(4));
                    await WaitUntilCandidateAsync(() =>
                        leftConnections.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer" && c.ContractVersion == "0.1.0") &&
                        rightConnections.GetSessions().Single().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer" && c.ContractVersion == "0.1.0"),
                        capWait.Token);
                }

                // 4. Start real SamplePlugins PeerPlugin on both sides via public IBusinessInstanceCommands!
                var leftPeerReq = await leftBusiness.PrepareAsync(PluginId.Parse("sample.peer"), leftSnapshot.Binding.SessionId, timeout.Token);
                var rightPeerReq = await rightBusiness.PrepareAsync(PluginId.Parse("sample.peer"), rightSnapshot.Binding.SessionId, timeout.Token);
                await Task.WhenAll(
                    leftBusiness.StartAsync(leftPeerReq, timeout.Token),
                    rightBusiness.StartAsync(rightPeerReq, timeout.Token));

                await WaitUntilCandidateAsync(() =>
                    left.ReadPeerPluginReceivedCount() >= 1 &&
                    right.ReadPeerPluginReceivedCount() >= 1 &&
                    left.ReadPeerPluginState() == "verified" &&
                    right.ReadPeerPluginState() == "verified",
                    timeout.Token);

                // 5. CloseIdleSessionAsync refuses to close while sample.peer owns an active channel/binding!
                Assert.False(await leftConnections.CloseIdleSessionAsync(leftSnapshot.Binding.SessionId, timeout.Token));

                // Stop sample.peer cleanly; sample.local remains Running and idle session now closes!
                Assert.Equal(BusinessInstanceState.Released, (await leftBusiness.StopAsync(leftPeerReq, timeout.Token)).State);
                Assert.Equal(BusinessInstanceState.Released, (await rightBusiness.StopAsync(rightPeerReq, timeout.Token)).State);
                Assert.Contains(leftBusiness.GetSnapshots(), s => s.Id == localRequest.Id && s.State == BusinessInstanceState.Running);

                Assert.True(await leftConnections.CloseIdleSessionAsync(leftSnapshot.Binding.SessionId, timeout.Token));
                await WaitUntilCandidateAsync(() => rightConnections.GetSessions().Count == 0, timeout.Token);

                Assert.Equal(BusinessInstanceState.Released, (await leftBusiness.StopAsync(localRequest, timeout.Token)).State);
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

    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Candidate_shared_physical_connection_multiplexes_multiple_sessions_with_slow_path_isolation(
        TransportDeliveryMode delivery)
    {
        Assert.True(Verified.Value);
        var root = Directory.CreateTempSubdirectory("modi-candidate-shared-multisession-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var provider = TransportProviderId.Parse("community.shared");
            var descriptor = new TransportProviderDescriptor(provider, delivery, 1200);
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);

            await using var pipe = new SharedPhysicalMultiplexer(descriptor);
            pipe.Start(timeout.Token);

            // Two independent peers/sessions sharing ONE physical byte pipe & ONE ProtocolRecordReader per side!
            var leftAId = OpenIdentity(Path.Combine(root.FullName, "leftA"));
            var rightAId = OpenIdentity(Path.Combine(root.FullName, "rightA"));
            using var leftAStore = OpenBound(Path.Combine(root.FullName, "leftA"), leftAId);
            using var rightAStore = OpenBound(Path.Combine(root.FullName, "rightA"), rightAId);

            var leftBId = OpenIdentity(Path.Combine(root.FullName, "leftB"));
            var rightBId = OpenIdentity(Path.Combine(root.FullName, "rightB"));
            using var leftBStore = OpenBound(Path.Combine(root.FullName, "leftB"), leftBId);
            using var rightBStore = OpenBound(Path.Combine(root.FullName, "rightB"), rightBId);

            await using var pairA = await SharedSessionPair.EstablishAsync(
                leftAStore, leftAId, rightAStore, rightAId, pipe, slowDelayMs: 0, includeAudioReceiver: true, NowUs, timeout.Token);
            await using var pairB = await SharedSessionPair.EstablishAsync(
                leftBStore, leftBId, rightBStore, rightBId, pipe, slowDelayMs: 8, includeAudioReceiver: false, NowUs, timeout.Token);

            // Verify exactly ONE physical reader per side and zero physical wire closes.
            Assert.Equal(1, pipe.LeftPhysicalReaders);
            Assert.Equal(1, pipe.RightPhysicalReaders);
            Assert.Equal(0, pipe.PhysicalCloses);
            Assert.NotEqual(pairA.LeftSession.GetSnapshot().Binding.SessionId, pairB.LeftSession.GetSnapshot().Binding.SessionId);

            // Inject an unrelated/unknown ContextAlias record on the shared wire; router drops it safely.
            await pipe.InjectUnrelatedRecordOnRightAsync(timeout.Token);

            // Verify Companion Session exchange on Session A alongside Duplex + Audio + Session B!
            var aCompanionLeft = Assert.IsAssignableFrom<IProtocolCompanionSession>(pairA.LeftSession.GetCompanionSession());
            var aCompanionRight = Assert.IsAssignableFrom<IProtocolCompanionSession>(pairA.RightSession.GetCompanionSession());
            var companionReq = new ProtocolCompanionRequest(
                aCompanionLeft.Binding, Guid.NewGuid(), PluginId.Parse("sample.peer"),
                "https://github.com/community/sdk-samples",
                [new(CapabilityId.Parse("sample.peer"), "^0.1.0", PluginId.Parse("sample.peer"))]);
            var receiveCompanion = ReadFirstCompanionAsync(aCompanionRight, timeout.Token);
            await aCompanionLeft.SendRequestAsync(companionReq, timeout.Token);
            var receivedCompanion = Assert.IsType<ProtocolCompanionRequest>(await receiveCompanion);
            Assert.Equal(companionReq.RequestId, receivedCompanion.RequestId);

            // Open multi-channel (Duplex + Opus audio) on fast Session A, and Duplex on slow Session B in parallel!
            var aLeftPeer = pairA.LeftHost.CreateBusiness(CandidateDuplexPlugin.Declaration.Id, BusinessScope.ForPeer(pairA.RightPeer));
            var aRightPeer = pairA.RightHost.CreateBusiness(CandidateDuplexPlugin.Declaration.Id, BusinessScope.ForPeer(pairA.LeftPeer));
            using var bindALeft = pairA.LeftChannels.Bind(pairA.LeftSampleInstance, new(aLeftPeer.Snapshot.Id, aLeftPeer.Snapshot.Scope, aLeftPeer.Snapshot.Generation), pairA.LeftSession);
            using var bindARight = pairA.RightChannels.Bind(pairA.RightSampleInstance, new(aRightPeer.Snapshot.Id, aRightPeer.Snapshot.Scope, aRightPeer.Snapshot.Generation), pairA.RightSession);

            var bLeftPeer = pairB.LeftHost.CreateBusiness(CandidateDuplexPlugin.Declaration.Id, BusinessScope.ForPeer(pairB.RightPeer));
            var bRightPeer = pairB.RightHost.CreateBusiness(CandidateDuplexPlugin.Declaration.Id, BusinessScope.ForPeer(pairB.LeftPeer));
            using var bindBLeft = pairB.LeftChannels.Bind(pairB.LeftSampleInstance, new(bLeftPeer.Snapshot.Id, bLeftPeer.Snapshot.Scope, bLeftPeer.Snapshot.Generation), pairB.LeftSession);
            using var bindBRight = pairB.RightChannels.Bind(pairB.RightSampleInstance, new(bRightPeer.Snapshot.Id, bRightPeer.Snapshot.Scope, bRightPeer.Snapshot.Generation), pairB.RightSession);

            await Task.WhenAll(aLeftPeer.StartAsync(), aRightPeer.StartAsync(), bLeftPeer.StartAsync(), bRightPeer.StartAsync());

            var aLeftLane = pairA.LeftSample.Lanes[aLeftPeer.Snapshot.Id];
            var aRightLane = pairA.RightSample.Lanes[aRightPeer.Snapshot.Id];
            var bLeftLane = pairB.LeftSample.Lanes[bLeftPeer.Snapshot.Id];
            var bRightLane = pairB.RightSample.Lanes[bRightPeer.Snapshot.Id];

            // Open real AudioReceiverPlugin on Session A simultaneously!
            var aAudioBiz = pairA.RightHost.CreateBusiness(AudioReceiverPlugin.Declaration.Id, BusinessScope.ForPeer(pairA.LeftPeer));
            var aAudioReq = new BusinessInstanceRequest(aAudioBiz.Snapshot.Id, aAudioBiz.Snapshot.Scope, aAudioBiz.Snapshot.Generation);
            using var bindAAudio = pairA.RightChannels.Bind(pairA.RightAudioInstance, aAudioReq, pairA.RightSession);
            var startingAudio = aAudioBiz.StartAsync();

            var audioSenderScope = new OwnedResourceScope();
            var aAudioTx = await pairA.LeftSession.OpenChannelAsync(
                pairA.LeftSampleInstance,
                new(BusinessInstanceId.New(), BusinessScope.ForPeer(pairA.RightPeer), ExecutionGeneration.From(1)),
                ChannelId.Parse("audio/primary"),
                CapabilityId.Parse("business.audio.send"),
                ChannelFlowDirection.SendOnly,
                audioSenderScope,
                timeout.Token);
            await aAudioTx.UpdateLocalPropertiesAsync(new([new("audio.route", "1")]), timeout.Token);
            await startingAudio;

            // Slow Session B sends 2 delayed frames in parallel while fast Session A sends 8 Duplex messages + 8 Opus frames + Companion request!
            var slowTask = Task.Run(async () =>
            {
                await bLeftLane.SendAsync("session-b-slow-1"u8.ToArray(), timeout.Token);
                await bRightLane.SendAsync("session-b-slow-ack"u8.ToArray(), timeout.Token);
                var gotB1 = await ReadSingleCandidateMessageAsync(bRightLane, timeout.Token);
                var gotBAck = await ReadSingleCandidateMessageAsync(bLeftLane, timeout.Token);
                Assert.Equal("session-b-slow-1"u8.ToArray(), gotB1.Payload.ToArray());
                Assert.Equal(ChannelSequence.From(1, 64), gotB1.Sequence);
                Assert.Equal("session-b-slow-ack"u8.ToArray(), gotBAck.Payload.ToArray());
                Assert.Equal(ChannelSequence.From(1, 64), gotBAck.Sequence);
            }, timeout.Token);

            var fastStopwatch = Stopwatch.StartNew();
            for (ulong i = 1; i <= 8; i++)
            {
                byte[] payload = System.Text.Encoding.UTF8.GetBytes($"session-a-fast-{i}");
                await aLeftLane.SendAsync(payload, timeout.Token);
                var received = await ReadSingleCandidateMessageAsync(aRightLane, timeout.Token);
                Assert.Equal(payload, received.Payload.ToArray());
                Assert.Equal(ChannelSequence.From(i, 64), received.Sequence);
            }
            fastStopwatch.Stop();

#pragma warning disable CS0618
            var opusEncoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
            var pcm = new short[960];
            for (int s = 0; s < pcm.Length; s++) pcm[s] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * s / 48000.0) * 12000);
            var opusBuf = new byte[1024];
            for (int f = 0; f < 8; f++)
            {
                int encoded = opusEncoder.Encode(pcm, 0, pcm.Length, opusBuf, 0, opusBuf.Length);
                await aAudioTx.SendAsync(opusBuf.AsMemory(0, encoded), timeout.Token);
                await Task.Delay(12, timeout.Token);
            }
#pragma warning restore CS0618
            await pairA.RightAudioPlatform!.Speaker.First.Task.WaitAsync(timeout.Token);
            var audioMetrics = pairA.RightAudioReceiver!.GetMetrics(aAudioReq);
            Assert.NotNull(audioMetrics);
            Assert.True(audioMetrics.IsReceiving);

            await slowTask;

            // Close Session B completely; shared physical wire stays open and Session A continues delivering Sequence 9!
            await bLeftPeer.StopAsync(timeout.Token);
            await bRightPeer.StopAsync(timeout.Token);
            await pairB.DisposeAsync();

            Assert.Equal(0, pipe.PhysicalCloses);
            Assert.Equal(ProtocolSessionPhase.Authenticated, pairA.LeftSession.GetSnapshot().Phase);
            Assert.Equal(ProtocolSessionPhase.Authenticated, pairA.RightSession.GetSnapshot().Phase);

            byte[] postClose = "session-a-after-b-closed"u8.ToArray();
            await aLeftLane.SendAsync(postClose, timeout.Token);
            var gotPostClose = await ReadSingleCandidateMessageAsync(aRightLane, timeout.Token);
            Assert.Equal(postClose, gotPostClose.Payload.ToArray());
            Assert.Equal(ChannelSequence.From(9, 64), gotPostClose.Sequence);

            await aAudioTx.ReleaseAsync(timeout.Token);
            await audioSenderScope.StopAsync(timeout.Token);
            await aAudioBiz.StopAsync(timeout.Token);
            await aLeftPeer.StopAsync(timeout.Token);
            await aRightPeer.StopAsync(timeout.Token);
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    private static async Task WaitUntilCandidateAsync(Func<bool> predicate, CancellationToken token)
    {
        while (!predicate()) await Task.Delay(15, token);
    }

    private static async Task<ChannelMessage> ReadSingleCandidateMessageAsync(IChannelMessageLease lease, CancellationToken token)
    {
        await foreach (var item in lease.ReceiveMessagesAsync(token)) return item;
        throw new EndOfStreamException("Expected channel message");
    }

    private static async Task<ProtocolCompanionEvent> ReadFirstCompanionAsync(IProtocolCompanionSession companion, CancellationToken token)
    {
        await foreach (var item in companion.ReceiveEventsAsync(token)) return item;
        throw new EndOfStreamException("Expected companion event");
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "version.json"))) return dir.FullName;
        var gitDir = Environment.GetEnvironmentVariable("GIT_CONFIG_VALUE_0");
        if (!string.IsNullOrWhiteSpace(gitDir) && File.Exists(Path.Combine(gitDir, "version.json"))) return gitDir;
        throw new DirectoryNotFoundException("Repository root not found");
    }

    private sealed class PublicConsumerNode : IAsyncDisposable
    {
        public PeerId LocalPeer { get; }
        public NextCoreStateStore Store { get; }
        public ProtectedLocalIdentity Identity { get; }
        public PeerDirectory Peers { get; }
        public TransportRuntime Transports { get; }
        public SessionDirectoryPlugin Sessions { get; }
        public ConfirmedConnectionDispatcher Dispatcher { get; }
        public BusinessChannelServicesPlugin Channels { get; }
        public BusinessInstancesPlugin BusinessUi { get; }
        public IPeerConnectionCommands ConnectionsUi { get; }
        public CandidateFullProtocolControl Protocol { get; }
        public CandidateConsumerTransport Transport { get; }
        public SessionRegistry SessionTopology { get; }
        public TrustDomainService Trust { get; }
        public PluginRuntimeHost Host { get; }
        private readonly string _profilePath;
        private readonly Dictionary<PluginId, ManagedPluginLoad> _loads = [];
        private IPlugin? _peerPluginInstance;

        private PublicConsumerNode(string profilePath, NextCoreStateStore store, ProtectedLocalIdentity identity,
            CandidateConsumerNetwork network, Func<ulong> nowUs)
        {
            _profilePath = profilePath;
            Store = store;
            Identity = identity;
            LocalPeer = PeerId.Parse(store.GetSnapshot().LocalPeer);
            Peers = new PeerDirectory();
            PluginRuntimeHost host = null!;
            PluginInstanceId ProtocolOwner() => host.Snapshots.Single(s => s.Id == CandidateFullProtocolControl.Declaration.Id).InstanceId;
            Protocol = new CandidateFullProtocolControl(LocalPeer, ProtocolOwner, new ProductProtocolAdmissionAuthority(store, identity), nowUs);
            var registry = new SessionRegistry(LocalPeer);
            SessionTopology = registry;
            var pool = new ConnectionLeasePool(registry);
            bool IsCurrent(PluginInstanceId id) => host.IsCurrentPlugin(id);
            Transports = new TransportRuntime(IsCurrent);
            Sessions = new SessionDirectoryPlugin(
                registry, pool, Protocol,
                ProtocolOwner,
                sessionAuthenticated: (session, scope, ct) => session.PublishLocalCapabilitiesAsync(host.GetPublishedCapabilities, scope, ct));
            Dispatcher = new ConfirmedConnectionDispatcher(Peers, Transports, pool, Sessions, Protocol, IsCurrent, Peers.ConfirmInvitationTarget);
            Channels = new BusinessChannelServicesPlugin(IsCurrent, (owner, purpose, snap) =>
            {
                var entry = host.Snapshots.SingleOrDefault(s => s.InstanceId == owner && s.State == PluginRuntimeState.Initialized);
                var manifest = entry == null ? null : host.Declarations.SingleOrDefault(d => d.Id == entry.Id);
                return manifest != null && manifest.ProvidedCapabilities.Contains(purpose) &&
                    manifest.RemoteRequirements.All(req => snap.PeerCapabilities.Count(c =>
                        c.CapabilityId == req.CapabilityId && PluginVersionRange.Matches(req.ContractRange, c.ContractVersion)) == 1);
            });
            BusinessUi = new BusinessInstancesPlugin(() => host, Sessions, Channels, _ => false);
            var connectionsPlugin = new PublicPeerConnectionsBridge(Peers, Transports, Sessions, Dispatcher, LocalPeer);
            ConnectionsUi = connectionsPlugin;
            Transport = new CandidateConsumerTransport(network, LocalPeer);
            Trust = new TrustDomainService(store, Sessions.GetProtocolSessions, registry.GetSnapshot, Peers.GetSnapshot);

            host = new PluginRuntimeHost([
                new(CandidateFullProtocolControl.Declaration, () => Protocol),
                new(PeerDirectoryPlugin.Declaration, () => new PeerDirectoryPlugin(Peers)),
                new(TransportRuntime.Declaration, () => Transports),
                new(SessionDirectoryPlugin.Declaration, () => Sessions),
                new(TrustCorePlugin.Declaration, () => new TrustCorePlugin(Trust)),
                new(ConfirmedConnectionDispatcher.Declaration, () => Dispatcher),
                new(BusinessChannelServicesPlugin.Declaration, () => Channels),
                new(BusinessInstancesPlugin.Declaration, () => BusinessUi),
                new(PublicPeerConnectionsBridge.Declaration, () => connectionsPlugin),
                new(Transport.Declaration, () => Transport, AttachNative: (p, ctx, t) => Transports.AttachAsync(Transport.Declaration, p, ctx, t)),
            ]);
            Host = host;
        }

        public static async Task<PublicConsumerNode> OpenAsync(string path, CandidateConsumerNetwork network, Func<ulong> nowUs)
        {
            Directory.CreateDirectory(path);
            var identity = OpenIdentity(path);
            var store = OpenBound(path, identity);
            var node = new PublicConsumerNode(path, store, identity, network, nowUs);
            await node.Host.InitializeAsync();
            return node;
        }

        public async Task InstallSamplePluginsAsync(CancellationToken token)
        {
            var packagesDir = Environment.GetEnvironmentVariable("MODI_WINDOWS_SAMPLE_PACKAGES");
            var protectedIds = Host.Snapshots.Where(s => s.Protected).Select(s => s.Id).ToArray();
            if (!string.IsNullOrWhiteSpace(packagesDir) && Directory.Exists(packagesDir))
            {
                var store = new PluginInventoryStore(Path.Combine(_profilePath, "plugins"), "windows-managed");
                var source = PluginSource.Parse("https://github.com/community/sdk-samples");
                var manager = new PluginInstallationManager(Host, store, (prepared, _) =>
                {
                    var policy = new PluginAdmissionPolicy(PluginApiMetadata.Version, Host.Declarations, protectedIds, [], []);
                    Assert.Empty(policy.Check(prepared.Package.Declaration.Manifest));
                    return Task.CompletedTask;
                }, prepared =>
                {
                    var decl = prepared.Package.Declaration;
                    var snap = ManagedPackageSnapshot.Capture(Path.Combine(prepared.InventoryDirectory, "payload"), decl.Files);
                    return new(decl.Manifest, () =>
                    {
                        var loaded = ManagedPluginLoad.Create(snap, decl.EntryAssembly, decl.EntryType);
                        Assert.NotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(loaded.Plugin.GetType().Assembly));
                        _loads[decl.Manifest.Id] = loaded;
                        if (decl.Manifest.Id.Value == "sample.peer") _peerPluginInstance = loaded.Plugin;
                        return loaded.Plugin;
                    }, ct => _loads[decl.Manifest.Id].ReleasePluginAsync(ct), ct => _loads[decl.Manifest.Id].UnloadAsync(ct));
                });

                foreach (var name in new[] { "provider", "local", "peer" })
                {
                    var bytes = await File.ReadAllBytesAsync(Path.Combine(packagesDir, name + ".zip"), token);
                    var pkg = VerifiedPluginPackage.Read(bytes, Convert.ToHexString(SHA256.HashData(bytes)), "windows-managed");
                    var prepared = store.Prepare(pkg, source);
                    var review = ManagedPackageRiskReviewer.Review(prepared);
                    Assert.Equal(PackageRiskStatus.NoKnownRisk, review.Status);
                    await manager.InstallAsync(pkg, source, review, token);
                }
                return;
            }

            string samplesDir = Path.Combine(FindRepoRoot(), "examples", "plugins", "windows");
            foreach (var (file, create) in new (string, Func<IPlugin>)[]
            {
                ("provider.json", () => new MoDi.Samples.ProviderPlugin()),
                ("local.json", () => new MoDi.Samples.LocalPlugin()),
                ("peer.json", () => { var p = new MoDi.Samples.PeerPlugin(); _peerPluginInstance = p; return p; }),
            })
            {
                var manifest = ParseSampleManifest(Path.Combine(samplesDir, file));
                var policy = new PluginAdmissionPolicy(PluginApiMetadata.Version, Host.Declarations, protectedIds, [], []);
                Assert.Empty(policy.Check(manifest));
                Host.RegisterExternal(new(manifest, create));
                await Host.ActivateExternalAsync(manifest.Id);
            }
        }

        public int ReadPeerPluginReceivedCount() =>
            _peerPluginInstance?.GetType().GetProperty("ReceivedMessages")?.GetValue(_peerPluginInstance) as int? ?? 0;

        public string? ReadPeerPluginState() =>
            _peerPluginInstance?.GetType().GetProperty("VerifiedPeerState")?.GetValue(_peerPluginInstance) as string;

        private static PluginManifest ParseSampleManifest(string manifestPath)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            var root = doc.RootElement;
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.NameEquals("files"))
                    {
                        writer.WritePropertyName("files");
                        writer.WriteStartArray();
                        writer.WriteStartObject();
                        writer.WriteString("path", "MoDi.Sample.Plugins.dll");
                        writer.WriteNumber("size", 1024);
                        writer.WriteString("sha256", new string('a', 64));
                        writer.WriteEndObject();
                        writer.WriteEndArray();
                    }
                    else prop.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return PluginPackageDeclaration.Parse(ms.ToArray()).Manifest;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.ShutdownAsync(CancellationToken.None);
            foreach (var load in _loads.Values) await load.UnloadAsync(CancellationToken.None);
            Store.Dispose();
        }
    }

    private sealed class PublicPeerConnectionsBridge(
        PeerDirectory peers,
        TransportRuntime transports,
        SessionDirectoryPlugin sessions,
        ConfirmedConnectionDispatcher dispatcher,
        PeerId localPeer) : IPlugin, IPeerConnectionCommands
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("candidate.client-connections"),
            Publisher = "modi.core",
            Version = "0.1.0",
            ApiRange = "^0.1.26",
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
        public Task<bool> CloseIdleSessionAsync(SessionId session, CancellationToken token) => sessions.CloseIdleSessionAsync(session, token);
        public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token) =>
            dispatcher.ReadInvitationAsync(_caller, presentation, token);
        public async Task<ProtocolSessionSnapshot> ConnectObservationAsync(Guid observation, CancellationToken token)
        {
            var confirmation = peers.ConfirmTarget(_caller, observation);
            try { return (await dispatcher.ConnectAsync(_caller, confirmation, token)).GetSnapshot(); }
            finally { peers.ClearTarget(_caller, confirmation); }
        }
        public async Task<ProtocolSessionSnapshot> ConnectInvitationAsync(string presentation, ProtocolInvitationEndpoint selected, CancellationToken token)
        {
            var confirmation = await dispatcher.ConfirmInvitationAsync(_caller, presentation, selected, token);
            try { return (await dispatcher.ConnectInvitationAsync(_caller, confirmation, presentation, token)).GetSnapshot(); }
            finally { peers.ClearTarget(_caller, confirmation); }
        }
        public async Task<IPeerInvitationLease> CreateInvitationAsync(IReadOnlyList<TransportProviderId> providers, CancellationToken token)
        {
            var issued = await dispatcher.PrepareInvitationAsync(_caller, localPeer, providers, token);
            return new InvitationLease(issued);
        }
        public Task ListenAsync(TransportProviderId provider, CancellationToken token) =>
            dispatcher.ListenAsync(_caller, provider, (_, _) => Task.CompletedTask, token);
        public Task ForgetPeerAsync(PeerId peer, CancellationToken token) { peers.RevokePeer(peer); return Task.CompletedTask; }

        private sealed class InvitationLease(ConfirmedConnectionDispatcher.OwnedInvitation inner) : IPeerInvitationLease
        {
            public ProtocolInvitationDocument Document => inner.Document;
            public Task CloseAsync(CancellationToken token) => inner.DisposeAsync().AsTask();
        }
    }

    private sealed class CandidateFullProtocolControl(
        PeerId localPeer,
        Func<PluginInstanceId> owner,
        IProtocolAdmissionAuthority authority,
        Func<ulong> now) : IPlugin, IProtocolControl, IProtocolAdmissionControl, IProtocolPairingControl
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("core.protocol"),
            Publisher = "modi.core",
            Version = "0.2.0",
            ApiRange = "*",
            Roles = [PluginRole.CoreService],
        };

        private readonly ProtocolInvitationIssuer _issuer = new(localPeer, authority.ReadPublicKey, () => DateTimeOffset.UtcNow);
        private CandidateIntegrationControl? _inner;

        public Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            _inner = new CandidateIntegrationControl(localPeer, owner(), authority, _issuer, now);
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;

        public ProtocolAvailability GetSnapshot() => new("0.2.0-alpha.1", "candidate", "candidate",
        [
            new(CapabilityId.Parse("protocol.invitations"), "0.1.0"),
            new(CapabilityId.Parse("protocol.qr-admission"), "0.1.0"),
            new(CapabilityId.Parse("protocol.admission"), "0.1.0"),
            new(CapabilityId.Parse("protocol.sessions"), "0.1.0"),
        ]);

        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) => _inner?.IsCurrentAuthenticated(binding) == true;
        public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token) =>
            _inner!.AdmitAsync(binding, usage, token);
        public Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId peer, IReadOnlyList<ProtocolInvitationEndpoint> endpoints,
            DateTimeOffset expiresAt, IResourceScope resources, CancellationToken token) =>
            Task.FromResult(_issuer.Issue(endpoints, expiresAt, resources));
        public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token)
        {
            var preview = ProtocolSession.InspectInvitationPresentation(presentation, checked((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()), 600);
            var targetPeer = PeerId.Parse(Convert.ToHexStringLower(preview.TargetPeer.Span));
            var endpoints = preview.Hints.Select(h => new ProtocolInvitationEndpoint(
                TransportProviderId.Parse(System.Text.Encoding.UTF8.GetString(h.Provider.Span)),
                TransportEndpoint.Parse(System.Text.Encoding.UTF8.GetString(h.Endpoint.Span)))).ToArray();
            return Task.FromResult(new ProtocolInvitationTarget(targetPeer, endpoints, DateTimeOffset.FromUnixTimeSeconds(checked((long)preview.ExpiresUnixSeconds))));
        }
    }

    private sealed class CandidateConsumerNetwork(TransportProviderId provider, TransportDeliveryMode mode)
    {
        public TransportProviderDescriptor Descriptor { get; } = new(provider, mode, 1200);
        public System.Threading.Channels.Channel<DuplexCandidateWire> Pending { get; } = AsyncChannel.CreateUnbounded<DuplexCandidateWire>();
    }

    private sealed class CandidateConsumerTransport(CandidateConsumerNetwork network, PeerId owner)
        : IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportPreparation
    {
        private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PluginManifest Declaration { get; } = new()
        {
            Id = PluginId.Parse("transport.consumer." + owner.Value[..8]),
            Publisher = "community.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Transport],
        };
        public TransportProviderDescriptor Descriptor => network.Descriptor;
        public Task WaitListeningAsync(CancellationToken token) => _listening.Task.WaitAsync(token);
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public Task<IReadOnlyList<TransportEndpoint>> PrepareLocalEndpointsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TransportEndpoint>>([TransportEndpoint.Parse("fixture:sdk-consumer")]);
        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token)
        {
            var client = new DuplexCandidateWire(Descriptor);
            var server = new DuplexCandidateWire(Descriptor);
            client.Other = server;
            server.Other = client;
            await network.Pending.Writer.WriteAsync(server, token);
            return client;
        }
        public async IAsyncEnumerable<ITransportConnection> AcceptAsync([EnumeratorCancellation] CancellationToken token)
        {
            _listening.TrySetResult();
            await foreach (var conn in network.Pending.Reader.ReadAllAsync(token)) yield return conn;
        }
    }

    private sealed class SharedPhysicalMultiplexer(TransportProviderDescriptor descriptor) : IAsyncDisposable
    {
        private readonly System.Threading.Channels.Channel<ReadOnlyMemory<byte>> _leftToRightWire = AsyncChannel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly System.Threading.Channels.Channel<ReadOnlyMemory<byte>> _rightToLeftWire = AsyncChannel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly SemaphoreSlim _leftWriteLock = new(1, 1);
        private readonly SemaphoreSlim _rightWriteLock = new(1, 1);
        private readonly object _routeLock = new();
        private readonly ProtocolRecordRoutes<VirtualMuxConnection> _leftRoutes = new(16);
        private readonly ProtocolRecordRoutes<VirtualMuxConnection> _rightRoutes = new(16);
        private readonly Dictionary<string, List<byte[]>> _leftEarly = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<byte[]>> _rightEarly = new(StringComparer.Ordinal);
        private readonly System.Threading.Channels.Channel<VirtualMuxConnection> _rightIncoming = AsyncChannel.CreateUnbounded<VirtualMuxConnection>();
        private CancellationTokenSource? _cts;
        private Task? _leftReaderTask, _rightReaderTask;
        public int LeftPhysicalReaders;
        public int RightPhysicalReaders;
        public int PhysicalCloses;
        public TransportProviderDescriptor Descriptor => descriptor;

        public void Start(CancellationToken testToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
            _leftReaderTask = Task.Run(() => PumpPhysicalSideAsync(_rightToLeftWire, _leftRoutes, _leftEarly, acceptIncoming: false,
                () => Interlocked.Increment(ref LeftPhysicalReaders), _cts.Token));
            _rightReaderTask = Task.Run(() => PumpPhysicalSideAsync(_leftToRightWire, _rightRoutes, _rightEarly, acceptIncoming: true,
                () => Interlocked.Increment(ref RightPhysicalReaders), _cts.Token));
        }

        public VirtualMuxConnection OpenClientVirtualConnection(int slowDelayMs) =>
            new(this, isLeft: true, slowDelayMs);

        public ValueTask<VirtualMuxConnection> AcceptServerVirtualConnectionAsync(CancellationToken token) =>
            _rightIncoming.Reader.ReadAsync(token);

        public async Task InjectUnrelatedRecordOnRightAsync(CancellationToken token)
        {
            using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "lifecycle.json")));
            var record = Convert.FromHexString(vectors.RootElement.GetProperty("framingRecordHex").GetString()!);
            record[8] ^= 0x5A;
            await _leftWriteLock.WaitAsync(token);
            try { await _leftToRightWire.Writer.WriteAsync(record, token); }
            finally { _leftWriteLock.Release(); }
        }

        private async Task PumpPhysicalSideAsync(
            System.Threading.Channels.Channel<ReadOnlyMemory<byte>> inboundWire,
            ProtocolRecordRoutes<VirtualMuxConnection> routes,
            Dictionary<string, List<byte[]>> earlyBuffer,
            bool acceptIncoming,
            Action onReaderStarted,
            CancellationToken token)
        {
            onReaderStarted();
            var reader = new ProtocolRecordReader(descriptor.DeliveryMode, Math.Min(65_575, descriptor.MaximumSendBytes), Inspect);
            try
            {
                await foreach (var record in reader.ReadAsync(inboundWire.Reader.ReadAllAsync(token), token))
                {
                    var hint = ProtocolSession.InspectRecord(record, stream: false);
                    if (hint.Status != NativeStatus.Ok) continue;
                    var alias = hint.ContextAlias.ToArray();
                    VirtualMuxConnection? newServer = null;
                    lock (_routeLock)
                    {
                        var target = routes.Find(alias);
                        if (target == null && acceptIncoming)
                        {
                            var offer = ProtocolSession.InspectIncomingOffer(record);
                            if (offer.Status == NativeStatus.Ok)
                            {
                                target = newServer = new VirtualMuxConnection(this, isLeft: false, slowDelayMs: 0);
                                target.TrackRoute(routes.Register(alias, target));
                            }
                        }
                        if (target != null)
                        {
                            target.TryDeliver(record);
                        }
                        else if (earlyBuffer.Count < 16)
                        {
                            string key = Convert.ToHexStringLower(alias);
                            if (!earlyBuffer.TryGetValue(key, out var list))
                                earlyBuffer[key] = list = [];
                            if (list.Count < 16) list.Add(record);
                        }
                    }
                    if (newServer != null) await _rightIncoming.Writer.WriteAsync(newServer, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        internal async Task WriteToPhysicalWireAsync(bool isLeft, byte[] bytes, CancellationToken token)
        {
            var gate = isLeft ? _leftWriteLock : _rightWriteLock;
            var wire = isLeft ? _leftToRightWire : _rightToLeftWire;
            await gate.WaitAsync(token);
            try
            {
                if (descriptor.DeliveryMode == TransportDeliveryMode.ByteStream && bytes.Length > 13)
                {
                    await wire.Writer.WriteAsync(bytes.AsMemory(0, 13), token);
                    await wire.Writer.WriteAsync(bytes.AsMemory(13), token);
                }
                else await wire.Writer.WriteAsync(bytes, token);
            }
            finally { gate.Release(); }
        }

        internal void RegisterOutboundRouteIfNeeded(VirtualMuxConnection sender, bool isLeft, ReadOnlySpan<byte> bytes)
        {
            var hint = ProtocolSession.InspectRecord(bytes, stream: false);
            if (hint.Status != NativeStatus.Ok) return;
            var alias = hint.ContextAlias.ToArray();
            lock (_routeLock)
            {
                var routes = isLeft ? _leftRoutes : _rightRoutes;
                var early = isLeft ? _leftEarly : _rightEarly;
                if (routes.Find(alias) == null)
                {
                    sender.TrackRoute(routes.Register(alias, sender));
                    if (early.Remove(Convert.ToHexStringLower(alias), out var buffered))
                    {
                        foreach (var item in buffered) sender.TryDeliver(item);
                    }
                }
            }
        }

        internal void UnregisterRoutes(VirtualMuxConnection conn, bool isLeft)
        {
            lock (_routeLock)
            {
                var routes = isLeft ? _leftRoutes : _rightRoutes;
                foreach (var route in conn.TakeRoutes()) routes.Remove(route);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref PhysicalCloses);
            if (_cts != null) await _cts.CancelAsync();
            _leftToRightWire.Writer.TryComplete();
            _rightToLeftWire.Writer.TryComplete();
            if (_leftReaderTask != null) try { await _leftReaderTask; } catch { }
            if (_rightReaderTask != null) try { await _rightReaderTask; } catch { }
            _cts?.Dispose();
        }
    }

    private sealed class VirtualMuxConnection(SharedPhysicalMultiplexer mux, bool isLeft, int slowDelayMs) : ITransportConnection
    {
        private readonly System.Threading.Channels.Channel<ReadOnlyMemory<byte>> _inbound = AsyncChannel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly List<ProtocolRecordRoutes<VirtualMuxConnection>.Route> _routes = [];
        private volatile TransportConnectionState _state = TransportConnectionState.Connected;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor => mux.Descriptor;
        public TransportConnectionState State => _state;

        public void TrackRoute(ProtocolRecordRoutes<VirtualMuxConnection>.Route route)
        {
            lock (_routes) _routes.Add(route);
        }

        public ProtocolRecordRoutes<VirtualMuxConnection>.Route[] TakeRoutes()
        {
            lock (_routes) { var copy = _routes.ToArray(); _routes.Clear(); return copy; }
        }

        public void TryDeliver(byte[] record)
        {
            if (_state == TransportConnectionState.Connected) _inbound.Writer.TryWrite(record);
        }

        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            if (_state != TransportConnectionState.Connected) throw new IOException("Virtual mux connection closed");
            var bytes = payload.ToArray();
            mux.RegisterOutboundRouteIfNeeded(this, isLeft, bytes);
            if (slowDelayMs > 0) await Task.Delay(slowDelayMs, token);
            await mux.WriteToPhysicalWireAsync(isLeft, bytes, token);
            return new(bytes.Length);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var item in _inbound.Reader.ReadAllAsync(token)) yield return item;
        }

        public Task CloseAsync(CancellationToken token)
        {
            _state = TransportConnectionState.Closed;
            mux.UnregisterRoutes(this, isLeft);
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }
    }

    private sealed class SharedSessionPair : IAsyncDisposable
    {
        public PeerId LeftPeer { get; }
        public PeerId RightPeer { get; }
        public PluginRuntimeHost LeftHost { get; }
        public PluginRuntimeHost RightHost { get; }
        public BusinessChannelServicesPlugin LeftChannels { get; }
        public BusinessChannelServicesPlugin RightChannels { get; }
        public CandidateDuplexPlugin LeftSample { get; }
        public CandidateDuplexPlugin RightSample { get; }
        public PluginInstanceId LeftSampleInstance { get; }
        public PluginInstanceId RightSampleInstance { get; }
        public PluginInstanceId RightAudioInstance { get; }
        public CandidateAudioOutputPlatform? RightAudioPlatform { get; }
        public AudioReceiverPlugin? RightAudioReceiver { get; }
        public ProtocolSessionOwner LeftSession { get; }
        public ProtocolSessionOwner RightSession { get; }
        private readonly OwnedResourceScope _sessionScope;
        private readonly OwnedResourceScope _capScope;
        private readonly OwnedResourceScope _qrScope;

        private SharedSessionPair(
            PeerId leftPeer, PeerId rightPeer,
            PluginRuntimeHost leftHost, PluginRuntimeHost rightHost,
            BusinessChannelServicesPlugin leftChannels, BusinessChannelServicesPlugin rightChannels,
            CandidateDuplexPlugin leftSample, CandidateDuplexPlugin rightSample,
            PluginInstanceId leftSampleInstance, PluginInstanceId rightSampleInstance, PluginInstanceId rightAudioInstance,
            CandidateAudioOutputPlatform? rightAudioPlatform, AudioReceiverPlugin? rightAudioReceiver,
            ProtocolSessionOwner leftSession, ProtocolSessionOwner rightSession,
            OwnedResourceScope sessionScope, OwnedResourceScope capScope, OwnedResourceScope qrScope)
        {
            LeftPeer = leftPeer; RightPeer = rightPeer;
            LeftHost = leftHost; RightHost = rightHost;
            LeftChannels = leftChannels; RightChannels = rightChannels;
            LeftSample = leftSample; RightSample = rightSample;
            LeftSampleInstance = leftSampleInstance; RightSampleInstance = rightSampleInstance; RightAudioInstance = rightAudioInstance;
            RightAudioPlatform = rightAudioPlatform; RightAudioReceiver = rightAudioReceiver;
            LeftSession = leftSession; RightSession = rightSession;
            _sessionScope = sessionScope; _capScope = capScope; _qrScope = qrScope;
        }

        public static async Task<SharedSessionPair> EstablishAsync(
            NextCoreStateStore leftStore, ProtectedLocalIdentity leftId,
            NextCoreStateStore rightStore, ProtectedLocalIdentity rightId,
            SharedPhysicalMultiplexer mux, int slowDelayMs, bool includeAudioReceiver,
            Func<ulong> nowUs, CancellationToken token)
        {
            var leftPeer = PeerId.Parse(leftStore.GetSnapshot().LocalPeer);
            var rightPeer = PeerId.Parse(rightStore.GetSnapshot().LocalPeer);
            var qrScope = new OwnedResourceScope();
            var issuer = new ProtocolInvitationIssuer(rightPeer, rightId.ReadPublicKey, () => DateTimeOffset.UtcNow);
            var invitation = issuer.Issue([new(mux.Descriptor.Id, TransportEndpoint.Parse("fixture:shared"))],
                DateTimeOffset.UtcNow.AddMinutes(2), qrScope);

            var leftOwner = PluginInstanceId.New();
            var rightOwner = PluginInstanceId.New();
            var leftProto = new CandidateIntegrationControl(leftPeer, leftOwner, new ProductProtocolAdmissionAuthority(leftStore, leftId), issuer, nowUs);
            var rightProto = new CandidateIntegrationControl(rightPeer, rightOwner, new ProductProtocolAdmissionAuthority(rightStore, rightId), issuer, nowUs);

            var leftReg = new SessionRegistry(leftPeer);
            var rightReg = new SessionRegistry(rightPeer);
            var leftPool = new ConnectionLeasePool(leftReg);
            var rightPool = new ConnectionLeasePool(rightReg);
            var leftSessions = new SessionDirectoryPlugin(leftReg, leftPool, leftProto, () => leftOwner);
            var rightSessions = new SessionDirectoryPlugin(rightReg, rightPool, rightProto, () => rightOwner);

            PluginRuntimeHost leftHost = null!, rightHost = null!;
            var leftChannels = new BusinessChannelServicesPlugin(id => leftHost.IsCurrentPlugin(id), (_, _, s) => s.Phase == ProtocolSessionPhase.Authenticated);
            var rightChannels = new BusinessChannelServicesPlugin(id => rightHost.IsCurrentPlugin(id), (_, _, s) => s.Phase == ProtocolSessionPhase.Authenticated);
            var leftSample = new CandidateDuplexPlugin();
            var rightSample = new CandidateDuplexPlugin();
            CandidateAudioOutputPlatform? audioPlatform = includeAudioReceiver ? new() : null;
            AudioReceiverPlugin? audioReceiver = includeAudioReceiver ? new() : null;

            leftHost = new([
                new(SessionDirectoryPlugin.Declaration, () => leftSessions),
                new(BusinessChannelServicesPlugin.Declaration, () => leftChannels),
                new(CandidateDuplexPlugin.Declaration, () => leftSample),
            ]);
            var rightDefs = new List<HostPluginDefinition>
            {
                new(SessionDirectoryPlugin.Declaration, () => rightSessions),
                new(BusinessChannelServicesPlugin.Declaration, () => rightChannels),
                new(CandidateDuplexPlugin.Declaration, () => rightSample),
            };
            if (includeAudioReceiver)
            {
                rightDefs.Add(new(CandidateAudioOutputPlatform.Declaration, () => audioPlatform!));
                rightDefs.Add(new(AudioReceiverPlugin.Declaration, () => audioReceiver!));
            }
            rightHost = new(rightDefs);
            await Task.WhenAll(leftHost.InitializeAsync(), rightHost.InitializeAsync());

            var clientWire = mux.OpenClientVirtualConnection(slowDelayMs);
            var acceptingServer = mux.AcceptServerVirtualConnectionAsync(token).AsTask();

            var leftAdmBinding = new ProtocolAdmissionBinding(leftPeer, rightPeer, clientWire.Id, ExecutionGeneration.From(1), false);
            var leftAdmUsage = new MuxAdmissionUsage(clientWire, leftAdmBinding, invitation.Presentation);
            var admittingLeft = leftProto.AdmitAsync(leftAdmBinding, leftAdmUsage, token);

            var serverWire = await acceptingServer;
            var rightAdmBinding = new ProtocolAdmissionBinding(rightPeer, null, serverWire.Id, ExecutionGeneration.From(1), true);
            var rightAdmUsage = new MuxAdmissionUsage(serverWire, rightAdmBinding, null);
            var admittingRight = rightProto.AdmitAsync(rightAdmBinding, rightAdmUsage, token);

            var admissions = await Task.WhenAll(admittingLeft, admittingRight);
            leftAdmUsage.Deactivate();
            rightAdmUsage.Deactivate();

            var sessionScope = new OwnedResourceScope();
            var capScope = new OwnedResourceScope();
            var leftSession = await ProtocolSessionOwner.OpenAsync(leftReg, leftPool.Register(rightPeer, clientWire), rightPeer,
                leftOwner, leftOwner, leftProto, sessionScope, (_, _) => Task.CompletedTask, token, admissions[0].BindSessionAsync);
            var rightSession = await ProtocolSessionOwner.OpenAsync(rightReg, rightPool.Register(leftPeer, serverWire), leftPeer,
                rightOwner, rightOwner, rightProto, sessionScope, (_, _) => Task.CompletedTask, token, admissions[1].BindSessionAsync);
            await Task.WhenAll(admissions[0].CloseAsync(default), admissions[1].CloseAsync(default));

            var pair = new SharedSessionPair(
                leftPeer, rightPeer, leftHost, rightHost, leftChannels, rightChannels, leftSample, rightSample,
                leftHost.Snapshots.Single(s => s.Id == CandidateDuplexPlugin.Declaration.Id).InstanceId,
                rightHost.Snapshots.Single(s => s.Id == CandidateDuplexPlugin.Declaration.Id).InstanceId,
                includeAudioReceiver ? rightHost.Snapshots.Single(s => s.Id == AudioReceiverPlugin.Declaration.Id).InstanceId : default,
                audioPlatform, audioReceiver, leftSession, rightSession, sessionScope, capScope, qrScope);

            await leftSession.PublishLocalCapabilitiesAsync(() =>
                includeAudioReceiver
                    ? [new(CapabilityId.Parse("business.audio.send"), "0.1.0"), new(CapabilityId.Parse("sample.peer"), "0.1.0")]
                    : [new(CapabilityId.Parse("sample.peer"), "0.1.0")],
                pair._capScope, token);
            await rightSession.PublishLocalCapabilitiesAsync(() =>
                includeAudioReceiver
                    ? [new(CapabilityId.Parse("business.audio.receive"), "0.1.0"), new(CapabilityId.Parse("sample.peer"), "0.1.0")]
                    : [new(CapabilityId.Parse("sample.peer"), "0.1.0")],
                pair._capScope, token);

            await WaitUntilCandidateAsync(() =>
                leftSession.GetSnapshot().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer") &&
                rightSession.GetSnapshot().PeerCapabilities.Any(c => c.CapabilityId.Value == "sample.peer") &&
                leftSession.GetSnapshot().PeerCapabilities.Any(c => c.CapabilityId.Value == "plugin.install-coordination"),
                token);

            await qrScope.StopAsync(default);
            return pair;
        }

        private bool _disposed;
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await _capScope.StopAsync(default);
            await _qrScope.StopAsync(default);
            await Task.WhenAll(LeftSession.CloseAsync(default), RightSession.CloseAsync(default));
            await _sessionScope.StopAsync(default);
            await Task.WhenAll(LeftHost.ShutdownAsync(default), RightHost.ShutdownAsync(default));
        }

        private sealed class MuxAdmissionUsage(VirtualMuxConnection wire, ProtocolAdmissionBinding binding, string? presentation)
            : IProtocolAdmissionUsage, IProtocolInvitationAdmissionUsage
        {
            private volatile bool _active = true;
            public ProtocolAdmissionBinding Binding => binding;
            public TransportProviderDescriptor Descriptor => wire.Descriptor;
            public bool IsActive => _active && wire.State == TransportConnectionState.Connected;
            public string? GetInvitationPresentation() => _active ? presentation : null;
            public void Deactivate() => _active = false;
            public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) => wire.SendAsync(payload, token);
            public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => wire.ReceiveAsync(token);
        }
    }
}
