#if MODI_PROTOCOL_INTEGRATION
using System.Diagnostics;
using System.Threading.Channels;
using Concentus.Enums;
using Concentus.Structs;
using MoDi.App.Contracts;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Desktop.Composition;
using MoDi.Peers;
using MoDi.Plugin.Hosting;
using MoDi.Plugins.Audio.Business;
using MoDi.Plugins.Audio.Output;
using MoDi.Runtime;
using MoDi.Sessions;
using MoDi.State;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolIntegrationMultiChannelTests
{
    [Theory]
    [InlineData(TransportDeliveryMode.Message)]
    [InlineData(TransportDeliveryMode.ByteStream)]
    public async Task Multi_channel_duplex_companion_and_real_opus_audio_coexist_and_stopping_audio_keeps_other_channel_lease(
        TransportDeliveryMode mode)
    {
        var root = Directory.CreateTempSubdirectory("modi-integration-multichannel-");
        try
        {
            var crypto = ApprovedProtocolPlugin.GetIntegrationIdentityCrypto();
            var leftRoot = Path.Combine(root.FullName, "left");
            var rightRoot = Path.Combine(root.FullName, "right");
            var leftKey = CreateIdentity(leftRoot, crypto);
            var rightKey = CreateIdentity(rightRoot, crypto);
            using var leftState = NextCoreStateStore.OpenBound(leftRoot, leftKey, crypto.InitialPeerId);
            using var rightState = NextCoreStateStore.OpenBound(rightRoot, rightKey, crypto.InitialPeerId);
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);
            var provider = TransportProviderId.Parse("community.test");
            var endpoint = TransportEndpoint.Parse("fixture:multichannel");
            var network = new SimulatedNetwork(provider, mode);

            await using var leftStack = await MultiChannelStack.StartAsync(leftState, leftKey, network, sender: true, NowUs);
            await using var rightStack = await MultiChannelStack.StartAsync(rightState, rightKey, network, sender: false, NowUs);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var listenStop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var accepted = System.Threading.Channels.Channel.CreateUnbounded<ProtocolSessionOwner>();
            var listening = rightStack.Connections.ListenAsync(rightStack.Caller, provider, (session, _) =>
            {
                accepted.Writer.TryWrite(session);
                return Task.CompletedTask;
            }, listenStop.Token);
            await rightStack.Transport.WaitListeningAsync(timeout.Token);

            var invitation = await rightStack.Connections.PrepareInvitationAsync(
                rightStack.Caller, rightStack.LocalPeer, [provider], timeout.Token);
            var confirmation = await leftStack.Connections.ConfirmInvitationAsync(
                leftStack.Caller, invitation.Document.Presentation, new(provider, endpoint), timeout.Token);
            var leftSession = await leftStack.Connections.ConnectInvitationAsync(
                leftStack.Caller, confirmation, invitation.Document.Presentation, timeout.Token);
            var rightSession = await accepted.Reader.ReadAsync(timeout.Token);

            Exception? bodyFailure = null;
            try
            {
                // Before capability publication, plugin.install-coordination 0.1.0 is not yet negotiated.
                Assert.Null(leftSession.GetCompanionSession());
                Assert.Null(rightSession.GetCompanionSession());

                var leftCapScope = new OwnedResourceScope();
                var rightCapScope = new OwnedResourceScope();
                try
                {
                    await leftSession.PublishLocalCapabilitiesAsync(() =>
                    [
                        new(CapabilityId.Parse("business.audio.send"), "0.1.0"),
                        new(CapabilityId.Parse("sample.peer"), "0.1.0"),
                    ], leftCapScope, timeout.Token);
                    await rightSession.PublishLocalCapabilitiesAsync(() =>
                    [
                        new(CapabilityId.Parse("business.audio.receive"), "0.1.0"),
                        new(CapabilityId.Parse("sample.peer"), "0.1.0"),
                    ], rightCapScope, timeout.Token);

                    await WaitCapabilityAsync(leftSession, "business.audio.receive", timeout.Token);
                    await WaitCapabilityAsync(leftSession, "sample.peer", timeout.Token);
                    await WaitCapabilityAsync(leftSession, "plugin.install-coordination", timeout.Token);
                    await WaitCapabilityAsync(rightSession, "business.audio.send", timeout.Token);
                    await WaitCapabilityAsync(rightSession, "sample.peer", timeout.Token);
                    await WaitCapabilityAsync(rightSession, "plugin.install-coordination", timeout.Token);

                    // 1. Companion Session (IProtocolCompanionSession + PluginCompanionExchange) bidirectional verification.
                    var leftCompanion = Assert.IsAssignableFrom<IProtocolCompanionSession>(leftSession.GetCompanionSession());
                    var rightCompanion = Assert.IsAssignableFrom<IProtocolCompanionSession>(rightSession.GetCompanionSession());
                    Assert.Equal(leftSession.GetSnapshot().Binding, leftCompanion.Binding);
                    Assert.Equal(rightSession.GetSnapshot().Binding, rightCompanion.Binding);

                    await leftStack.CompanionExchange.AttachAsync(leftCompanion.Binding, leftCompanion, leftCapScope);
                    await rightStack.CompanionExchange.AttachAsync(rightCompanion.Binding, rightCompanion, rightCapScope);

                    var companionPlugin = PluginId.Parse("community.companion");
                    var requestLeftToRight = new ProtocolCompanionRequest(
                        leftCompanion.Binding,
                        Guid.NewGuid(),
                        companionPlugin,
                        "https://github.com/community/plugin",
                        [new(CapabilityId.Parse("sample.companion"), "^0.1.0", companionPlugin)]);
                    await leftStack.CompanionExchange.SendRequestAsync(requestLeftToRight, timeout.Token);
                    await WaitUntilAsync(async () => (await rightStack.CompanionManager.GetSnapshotsAsync(timeout.Token)).Count == 1, timeout.Token);
                    await WaitUntilAsync(() => Task.FromResult(
                        leftStack.CompanionExchange.GetRemoteDecisions(leftCompanion.Binding).Any(d =>
                            d.RequestId == requestLeftToRight.RequestId && d.Phase == PluginCompanionPhase.AwaitingConsent)), timeout.Token);
                    await rightStack.CompanionManager.RespondAsync(requestLeftToRight.RequestId, accepted: false, timeout.Token);
                    await WaitUntilAsync(() => Task.FromResult(
                        leftStack.CompanionExchange.GetRemoteDecisions(leftCompanion.Binding).Any(d =>
                            d.RequestId == requestLeftToRight.RequestId && d.Phase == PluginCompanionPhase.Declined)), timeout.Token);

                    var requestRightToLeft = new ProtocolCompanionRequest(
                        rightCompanion.Binding,
                        Guid.NewGuid(),
                        companionPlugin,
                        "https://github.com/community/reverse-plugin",
                        [new(CapabilityId.Parse("sample.reverse"), "^0.1.0", companionPlugin)]);
                    await rightStack.CompanionExchange.SendRequestAsync(requestRightToLeft, timeout.Token);
                    await WaitUntilAsync(() => Task.FromResult(
                        rightStack.CompanionExchange.GetRemoteDecisions(rightCompanion.Binding).Any(d =>
                            d.RequestId == requestRightToLeft.RequestId && d.Phase == PluginCompanionPhase.AwaitingConsent)), timeout.Token);

                    // 2. Open concurrent Duplex SDK channel ("sample/primary", "sample.peer") AND real Opus audio ("audio/primary").
                    var leftPeerBusiness = leftStack.Host.CreateBusiness(SamplePeerPlugin.Id, BusinessScope.ForPeer(rightStack.LocalPeer));
                    var rightPeerBusiness = rightStack.Host.CreateBusiness(SamplePeerPlugin.Id, BusinessScope.ForPeer(leftStack.LocalPeer));
                    using var bindLeftPeer = leftStack.Channels.Bind(leftStack.PeerPluginInstance, RequestOf(leftPeerBusiness), leftSession);
                    using var bindRightPeer = rightStack.Channels.Bind(rightStack.PeerPluginInstance, RequestOf(rightPeerBusiness), rightSession);
                    await Task.WhenAll(leftPeerBusiness.StartAsync(), rightPeerBusiness.StartAsync());

                    var leftDuplex = leftStack.PeerPlugin.GetLane(leftPeerBusiness.Snapshot.Id);
                    var rightDuplex = rightStack.PeerPlugin.GetLane(rightPeerBusiness.Snapshot.Id);

                    var rightAudioBusiness = rightStack.Host.CreateBusiness(AudioReceiverPlugin.Declaration.Id, BusinessScope.ForPeer(leftStack.LocalPeer));
                    using var bindRightAudio = rightStack.Channels.Bind(rightStack.AudioPluginInstance, RequestOf(rightAudioBusiness), rightSession);
                    var rightAudioStarting = rightAudioBusiness.StartAsync();

                    var leftAudioBusiness = leftStack.Host.CreateBusiness(SyntheticAudioSenderPlugin.Id, BusinessScope.ForPeer(rightStack.LocalPeer));
                    using var bindLeftAudio = leftStack.Channels.Bind(leftStack.AudioSenderInstance, RequestOf(leftAudioBusiness), leftSession);
                    await leftAudioBusiness.StartAsync();
                    await rightAudioStarting;

                    // Feed synthetic 48 kHz 440 Hz sine PCM -> Concentus Opus -> 0.2.0 audio/primary -> AudioReceiveInstance!
                    await leftStack.AudioSender.SendSineFramesAsync(leftAudioBusiness.Snapshot.Id, frameCount: 12, timeout.Token);
                    await rightStack.AudioPlatform.Speaker.FirstFrame.Task.WaitAsync(timeout.Token);

                    var audioMetrics = rightStack.AudioReceiver.GetMetrics(RequestOf(rightAudioBusiness));
                    Assert.NotNull(audioMetrics);
                    Assert.True(audioMetrics.ReceivedPackets >= 6, $"Expected >=6 packets, got {audioMetrics.ReceivedPackets}");
                    Assert.True(audioMetrics.DecodedFrames >= 6, $"Expected >=6 decoded frames, got {audioMetrics.DecodedFrames}");
                    Assert.True(audioMetrics.Rms > 0.1, $"Expected audible normalized sine RMS > 0.1, got {audioMetrics.Rms}");
                    Assert.True(audioMetrics.OutputReady);
                    Assert.True(audioMetrics.IsReceiving);

                    // Verify concurrent Duplex channel properties + bidirectional sequenced messages while audio is active.
                    await leftDuplex.UpdateLocalPropertiesAsync(new([new("sample.role", "initiator")]), timeout.Token);
                    await rightDuplex.UpdateLocalPropertiesAsync(new([new("sample.role", "responder")]), timeout.Token);
                    var rightSeenProps = await ReadFirstPropertyAsync(rightDuplex, timeout.Token);
                    var leftSeenProps = await ReadFirstPropertyAsync(leftDuplex, timeout.Token);
                    Assert.Equal("initiator", rightSeenProps.Values.Single(p => p.Name == "sample.role").Value);
                    Assert.Equal("responder", leftSeenProps.Values.Single(p => p.Name == "sample.role").Value);

                    byte[] ping1 = "duplex-ping-while-audio-running"u8.ToArray();
                    byte[] pong1 = "duplex-pong-while-audio-running"u8.ToArray();
                    await leftDuplex.SendAsync(ping1, timeout.Token);
                    await rightDuplex.SendAsync(pong1, timeout.Token);
                    var gotPing1 = await ReadSingleMessageAsync(rightDuplex, timeout.Token);
                    var gotPong1 = await ReadSingleMessageAsync(leftDuplex, timeout.Token);
                    Assert.Equal(ping1, gotPing1.Payload.ToArray());
                    Assert.Equal(ChannelSequence.From(1, 64), gotPing1.Sequence);
                    Assert.Equal(pong1, gotPong1.Payload.ToArray());
                    Assert.Equal(ChannelSequence.From(1, 64), gotPong1.Sequence);

                    // 3. Shared-Session Isolation: stop audio/primary on both sides; Session + sample/primary Duplex + Companion stay alive!
                    await leftAudioBusiness.StopAsync(timeout.Token);
                    await rightAudioBusiness.StopAsync(timeout.Token);
                    Assert.Equal(ProtocolSessionPhase.Authenticated, leftSession.GetSnapshot().Phase);
                    Assert.Equal(ProtocolSessionPhase.Authenticated, rightSession.GetSnapshot().Phase);
                    Assert.Null(leftStack.CompanionExchange.GetFailure(leftCompanion.Binding));
                    Assert.Null(rightStack.CompanionExchange.GetFailure(rightCompanion.Binding));

                    byte[] ping2 = "duplex-ping-after-audio-stopped"u8.ToArray();
                    byte[] pong2 = "duplex-pong-after-audio-stopped"u8.ToArray();
                    await leftDuplex.SendAsync(ping2, timeout.Token);
                    await rightDuplex.SendAsync(pong2, timeout.Token);
                    var gotPing2 = await ReadSingleMessageAsync(rightDuplex, timeout.Token);
                    var gotPong2 = await ReadSingleMessageAsync(leftDuplex, timeout.Token);
                    Assert.Equal(ping2, gotPing2.Payload.ToArray());
                    Assert.Equal(ChannelSequence.From(2, 64), gotPing2.Sequence);
                    Assert.Equal(pong2, gotPong2.Payload.ToArray());
                    Assert.Equal(ChannelSequence.From(2, 64), gotPong2.Sequence);

                    await leftStack.CompanionManager.RespondAsync(requestRightToLeft.RequestId, accepted: false, timeout.Token);
                    await WaitUntilAsync(() => Task.FromResult(
                        rightStack.CompanionExchange.GetRemoteDecisions(rightCompanion.Binding).Any(d =>
                            d.RequestId == requestRightToLeft.RequestId && d.Phase == PluginCompanionPhase.Declined)), timeout.Token);

                    await leftPeerBusiness.StopAsync(timeout.Token);
                    await rightPeerBusiness.StopAsync(timeout.Token);
                }
                finally
                {
                    try { await leftStack.CompanionExchange.CloseRouteAsync(leftSession.GetSnapshot().Binding).WaitAsync(TimeSpan.FromSeconds(2)); } catch when (bodyFailure != null) { }
                    try { await rightStack.CompanionExchange.CloseRouteAsync(rightSession.GetSnapshot().Binding).WaitAsync(TimeSpan.FromSeconds(2)); } catch when (bodyFailure != null) { }
                    try { await leftCapScope.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(2)); } catch when (bodyFailure != null) { }
                    try { await rightCapScope.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(2)); } catch when (bodyFailure != null) { }
                }
            }
            catch (Exception error)
            {
                bodyFailure = error;
                throw;
            }
            finally
            {
                try { await invitation.DisposeAsync(); } catch when (bodyFailure != null) { }
                try { await Task.WhenAll(leftSession.CloseAsync(default), rightSession.CloseAsync(default)).WaitAsync(TimeSpan.FromSeconds(3)); } catch when (bodyFailure != null) { }
                await listenStop.CancelAsync();
                try { await listening.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch { }
            }
        }
        finally { try { root.Delete(recursive: true); } catch { } }
    }

    private static BusinessInstanceRequest RequestOf(BusinessInstanceController controller) =>
        new(controller.Snapshot.Id, controller.Snapshot.Scope, controller.Snapshot.Generation);

    private static async Task WaitCapabilityAsync(ProtocolSessionOwner session, string capability, CancellationToken token)
    {
        while (!session.GetSnapshot().PeerCapabilities.Any(item => item.CapabilityId.Value == capability))
            await Task.Delay(15, token);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, CancellationToken token)
    {
        while (!await predicate()) await Task.Delay(15, token);
    }

    private static async Task<ChannelProperties> ReadFirstPropertyAsync(IChannelMessageLease lease, CancellationToken token)
    {
        await using var enumerator = lease.WatchPeerPropertiesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await enumerator.MoveNextAsync());
        return enumerator.Current;
    }

    private static async Task<ChannelMessage> ReadSingleMessageAsync(IChannelMessageLease lease, CancellationToken token)
    {
        await using var enumerator = lease.ReceiveMessagesAsync(token).GetAsyncEnumerator(token);
        Assert.True(await enumerator.MoveNextAsync());
        return enumerator.Current;
    }

    private static ProtectedLocalIdentity CreateIdentity(string root, ApprovedProtocolPlugin.IdentityCrypto crypto)
    {
        Directory.CreateDirectory(root);
        return new(root, bytes => bytes.Select(b => (byte)(b ^ 0x5A)).ToArray(),
            bytes => bytes.Select(b => (byte)(b ^ 0x5A)).ToArray(), crypto.PublicKey, crypto.Sign);
    }

    private sealed class MultiChannelStack : IAsyncDisposable
    {
        public PeerId LocalPeer { get; }
        public PluginInstanceId Caller { get; } = PluginInstanceId.New();
        public PeerDirectory Peers { get; }
        public ApprovedProtocolPlugin Protocol { get; }
        public PluginRuntimeHost Host { get; }
        public TransportRuntime Transports { get; }
        public SessionDirectoryPlugin Sessions { get; }
        public ConfirmedConnectionDispatcher Connections { get; }
        public BusinessChannelServicesPlugin Channels { get; }
        public PluginCompanionCoordinator CompanionManager { get; }
        public PluginCompanionExchange CompanionExchange { get; }
        public SamplePeerPlugin PeerPlugin { get; } = new();
        public SyntheticAudioSenderPlugin AudioSender { get; } = new();
        public AudioReceiverPlugin AudioReceiver { get; } = new();
        public TestAudioOutputPlatformPlugin AudioPlatform { get; } = new();
        public PeerTransport Transport { get; }

        public PluginInstanceId PeerPluginInstance => Host.Snapshots.Single(s => s.Id == SamplePeerPlugin.Id).InstanceId;
        public PluginInstanceId AudioSenderInstance => Host.Snapshots.Single(s => s.Id == SyntheticAudioSenderPlugin.Id).InstanceId;
        public PluginInstanceId AudioPluginInstance => Host.Snapshots.Single(s => s.Id == AudioReceiverPlugin.Declaration.Id).InstanceId;

        private MultiChannelStack(NextCoreStateStore state, ProtectedLocalIdentity identity, SimulatedNetwork network, bool sender, Func<ulong> nowUs)
        {
            LocalPeer = PeerId.Parse(state.GetSnapshot().LocalPeer);
            Peers = new(memory: new StatePeerMemoryStore(state));
            var registry = new SessionRegistry(LocalPeer);
            var pool = new ConnectionLeasePool(registry);
            Protocol = new(LocalPeer, new ProductProtocolAdmissionAuthority(state, identity), nowUs);
            CompanionManager = new(Protocol.IsCurrentAuthenticated,
                (_, _, _, _) => throw new InvalidOperationException("No download without consent"),
                (_, _, _) => Task.FromResult(OperationResult.Success()));
            CompanionExchange = new(CompanionManager, Protocol.IsCurrentAuthenticated, TimeSpan.FromMilliseconds(15));

            PluginRuntimeHost host = null!;
            Transports = new(id => id == Caller || host.IsCurrentPlugin(id));
            Sessions = new(registry, pool, Protocol,
                () => host.Snapshots.Single(s => s.Id.Value == "core.protocol").InstanceId,
                async (binding, token) =>
                {
                    await CompanionExchange.CloseRouteAsync(binding);
                    await CompanionManager.RevokeBindingAsync(binding, token);
                });
            Connections = new(Peers, Transports, pool, Sessions, Protocol,
                id => id == Caller || host.IsCurrentPlugin(id), Peers.ConfirmInvitationTarget);
            Channels = new(id => host.IsCurrentPlugin(id), (_, purpose, snapshot) =>
                purpose.Value is "sample.peer" or "business.audio.send" or "business.audio.receive" &&
                snapshot.Phase == ProtocolSessionPhase.Authenticated);
            Transport = new(network);

            var transportManifest = new PluginManifest
            {
                Id = PluginId.Parse("test.transport"),
                Publisher = "modi.test",
                Version = "0.1.0",
                ApiRange = "*",
                Roles = [PluginRole.Transport],
            };
            var definitions = new List<HostPluginDefinition>
            {
                new(ApprovedProtocolPlugin.Declaration, () => Protocol),
                new(TransportRuntime.Declaration, () => Transports),
                new(SessionDirectoryPlugin.Declaration, () => Sessions),
                new(ConfirmedConnectionDispatcher.Declaration, () => Connections),
                new(BusinessChannelServicesPlugin.Declaration, () => Channels),
                new(SamplePeerPlugin.Declaration, () => PeerPlugin),
                new(transportManifest, () => Transport, AttachNative: (p, c, t) => Transports.AttachAsync(transportManifest, p, c, t)),
            };
            if (sender)
                definitions.Add(new(SyntheticAudioSenderPlugin.Declaration, () => AudioSender));
            else
            {
                definitions.Add(new(TestAudioOutputPlatformPlugin.Declaration, () => AudioPlatform));
                definitions.Add(new(AudioReceiverPlugin.Declaration, () => AudioReceiver));
            }
            host = new(definitions);
            Host = host;
        }

        public static async Task<MultiChannelStack> StartAsync(NextCoreStateStore state, ProtectedLocalIdentity identity,
            SimulatedNetwork network, bool sender, Func<ulong> nowUs)
        {
            var stack = new MultiChannelStack(state, identity, network, sender, nowUs);
            await stack.Host.InitializeAsync();
            return stack;
        }

        public async ValueTask DisposeAsync()
        {
            try { await CompanionExchange.CloseAsync(); }
            finally
            {
                try { await CompanionManager.DisposeAsync(); }
                finally
                {
                    try { await Host.ShutdownAsync(default); }
                    finally { Peers.Close(); }
                }
            }
        }
    }

    private sealed class SamplePeerPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability
    {
        public static PluginId Id => PluginId.Parse("community.sample.peer");
        public static CapabilityId Capability => CapabilityId.Parse("sample.peer");
        public static PluginManifest Declaration => new()
        {
            Id = Id,
            Publisher = "community.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Business],
            ProvidedCapabilities = [Capability],
            ProvidedServices = [new(Capability, "0.1.0")],
            ServiceDependencies = [new(BusinessChannelServicesPlugin.FactoryCapability, "^0.1.0")],
            RemoteRequirements = [new(Capability, "^0.1.0")],
        };

        private readonly Dictionary<BusinessInstanceId, IChannelMessageLease> _lanes = [];
        public ProvidedService GetContract() => new(Capability, "0.1.0");
        public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IBusinessCapability>(Capability, _ => this);
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IChannelMessageLease GetLane(BusinessInstanceId id) => _lanes[id];

        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context);

        private sealed class Instance(SamplePeerPlugin parent, IBusinessContext context) : IBusinessInstance
        {
            private IServiceLease<IChannelFactory>? _factory;
            private IChannelMessageLease? _lane;
            public BusinessInstanceSnapshot Snapshot { get; private set; } =
                new(context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);

            public async Task StartAsync(CancellationToken token)
            {
                _factory = await context.Services.AcquireAsync<IChannelFactory>(BusinessChannelServicesPlugin.FactoryCapability, token);
                _lane = await _factory.Service.OpenMessagesAsync(ChannelId.Parse("sample/primary"), Capability, ChannelFlowDirection.Duplex, token);
                parent._lanes[context.Request.Id] = _lane;
                Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            }

            public async Task StopAsync(CancellationToken token)
            {
                parent._lanes.Remove(context.Request.Id);
                if (_lane != null) await _lane.ReleaseAsync(token);
                if (_factory != null) await _factory.DisposeAsync();
                Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
            }
        }
    }

    private sealed class SyntheticAudioSenderPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability
    {
        public static PluginId Id => PluginId.Parse("test.audio.sender");
        public static CapabilityId Capability => CapabilityId.Parse("business.audio.send");
        public static PluginManifest Declaration => new()
        {
            Id = Id,
            Publisher = "modi.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Business],
            ProvidedCapabilities = [Capability],
            ProvidedServices = [new(Capability, "0.1.0")],
            ServiceDependencies = [new(BusinessChannelServicesPlugin.FactoryCapability, "^0.1.0")],
            RemoteRequirements = [new(CapabilityId.Parse("business.audio.receive"), "^0.1.0")],
        };

        private readonly Dictionary<BusinessInstanceId, IChannelLease> _lanes = [];
        public ProvidedService GetContract() => new(Capability, "0.1.0");
        public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IBusinessCapability>(Capability, _ => this);
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;

        public async Task SendSineFramesAsync(BusinessInstanceId id, int frameCount, CancellationToken token)
        {
            var lane = _lanes[id];
#pragma warning disable CS0618
            var encoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
            var pcm = new short[960];
            var encoded = new byte[4096];
            for (int frame = 0; frame < frameCount; frame++)
            {
                for (int sample = 0; sample < pcm.Length; sample++)
                {
                    double phase = 2.0 * Math.PI * 440.0 * (frame * pcm.Length + sample) / 48000.0;
                    pcm[sample] = (short)(Math.Sin(phase) * 12000);
                }
                int length = encoder.Encode(pcm, 0, pcm.Length, encoded, 0, encoded.Length);
                await lane.SendAsync(encoded.AsMemory(0, length).ToArray(), token);
            }
#pragma warning restore CS0618
        }

        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context);

        private sealed class Instance(SyntheticAudioSenderPlugin parent, IBusinessContext context) : IBusinessInstance
        {
            private IServiceLease<IChannelFactory>? _factory;
            private IChannelLease? _lane;
            public BusinessInstanceSnapshot Snapshot { get; private set; } =
                new(context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);

            public async Task StartAsync(CancellationToken token)
            {
                _factory = await context.Services.AcquireAsync<IChannelFactory>(BusinessChannelServicesPlugin.FactoryCapability, token);
                _lane = await _factory.Service.OpenAsync(ChannelId.Parse("audio/primary"), Capability, ChannelFlowDirection.SendOnly, token);
                await _lane.UpdateLocalPropertiesAsync(new([new("audio.route", "1")]), token);
                await foreach (var props in _lane.WatchPeerPropertiesAsync(token).WithCancellation(token))
                {
                    if (props.Values.SingleOrDefault(p => p.Name == "audio.route-ack")?.Value == "1")
                        break;
                }
                parent._lanes[context.Request.Id] = _lane;
                Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            }

            public async Task StopAsync(CancellationToken token)
            {
                parent._lanes.Remove(context.Request.Id);
                if (_lane != null) await _lane.ReleaseAsync(token);
                if (_factory != null) await _factory.DisposeAsync();
                Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
            }
        }
    }

    private sealed class TestAudioOutputPlatformPlugin : IPlugin, IServicePlugin
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("test.audio.platform"),
            Publisher = "modi.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.CoreService],
            ProvidedServices =
            [
                new(AudioReceiverPlugin.SpeakerOutput, "0.1.0"),
                new(AudioReceiverPlugin.CableOutput, "0.1.0"),
            ],
        };

        public TestOutput Speaker { get; } = new();
        public TestOutput Cable { get; } = new();

        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher)
        {
            publisher.Publish<IAudioOutputFactory>(AudioReceiverPlugin.SpeakerOutput, _ => new OutputFactory(Speaker));
            publisher.Publish<IAudioOutputFactory>(AudioReceiverPlugin.CableOutput, _ => new OutputFactory(Cable));
        }

        private sealed class OutputFactory(IAudioOutputLease output) : IAudioOutputFactory
        {
            public Task<IAudioOutputLease> OpenAsync(CancellationToken token) => Task.FromResult(output);
        }

        public sealed class TestOutput : IAudioOutputLease
        {
            private bool _prepared, _released;
            public bool IsReady => _prepared && !_released;
            public TaskCompletionSource FirstFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Prepare() { _released = false; return _prepared = true; }
            public void Play() { }
            public void Stop() { }
            public void FeedPcm(ReadOnlySpan<float> pcm) => FirstFrame.TrySetResult();
            public void Release() { _released = true; _prepared = false; }
        }
    }

    private sealed class SimulatedNetwork(TransportProviderId provider, TransportDeliveryMode mode)
    {
        public TransportProviderDescriptor Descriptor { get; } = new(provider, mode, 1200);
        private PeerTransport? _listener;
        public void SetListener(PeerTransport? transport) => Volatile.Write(ref _listener, transport);
        public PeerTransport RequireListener() => Volatile.Read(ref _listener) ?? throw new IOException("No active listener");
    }

    private sealed class PeerTransport(SimulatedNetwork network) : IPlugin, ITransport, ITransportConnector, ITransportPreparation, ITransportListener
    {
        private System.Threading.Channels.Channel<ITransportConnection>? _incoming;
        private TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TransportProviderDescriptor Descriptor => network.Descriptor;

        public Task WaitListeningAsync(CancellationToken token) => _listening.Task.WaitAsync(token);
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token)
        {
            network.SetListener(null);
            _incoming?.Writer.TryComplete();
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<TransportEndpoint>> PrepareLocalEndpointsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<TransportEndpoint>>([TransportEndpoint.Parse("fixture:multichannel")]);

        public async IAsyncEnumerable<ITransportConnection> AcceptAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            var channel = System.Threading.Channels.Channel.CreateUnbounded<ITransportConnection>();
            _incoming = channel;
            network.SetListener(this);
            _listening.TrySetResult();
            try
            {
                await foreach (var connection in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    yield return connection;
            }
            finally
            {
                network.SetListener(null);
                _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token)
        {
            var listener = network.RequireListener();
            var client = new DuplexWire(network.Descriptor);
            var server = new DuplexWire(network.Descriptor);
            client.Other = server;
            server.Other = client;
            await listener._incoming!.Writer.WriteAsync(server, token);
            return client;
        }
    }

    private sealed class DuplexWire(TransportProviderDescriptor descriptor) : ITransportConnection
    {
        private readonly System.Threading.Channels.Channel<byte[]> _inbound = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private volatile TransportConnectionState _state = TransportConnectionState.Connected;
        public DuplexWire Other { get; set; } = null!;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor => descriptor;
        public TransportConnectionState State => _state;

        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            if (_state != TransportConnectionState.Connected) throw new IOException("Connection closed");
            var bytes = payload.ToArray();
            if (descriptor.DeliveryMode == TransportDeliveryMode.ByteStream && bytes.Length > 13)
            {
                await Other._inbound.Writer.WriteAsync(bytes[..13], token);
                await Other._inbound.Writer.WriteAsync(bytes[13..], token);
            }
            else
                await Other._inbound.Writer.WriteAsync(bytes, token);
            return new(bytes.Length);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var item in _inbound.Reader.ReadAllAsync(token).ConfigureAwait(false))
                yield return item;
        }

        public Task CloseAsync(CancellationToken token)
        {
            _state = TransportConnectionState.Closed;
            _inbound.Writer.TryComplete();
            Other._inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }
    }
}
#endif
