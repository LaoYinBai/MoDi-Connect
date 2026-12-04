using System.Diagnostics;
using System.Runtime.CompilerServices;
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
using MoDi.Desktop.Platform.Runtime;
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
    public async Task Candidate_integration_session_runs_real_audio_receive_pipeline_duplex_channel_and_companion_isolation(
        TransportDeliveryMode delivery)
    {
        Assert.True(Verified.Value);
        var root = Directory.CreateTempSubdirectory("modi-candidate-multichannel-");
        try
        {
            string leftPath = Path.Combine(root.FullName, "left");
            string rightPath = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(leftPath);
            var rightIdentity = OpenIdentity(rightPath);
            using var leftStore = OpenBound(leftPath, leftIdentity);
            using var rightStore = OpenBound(rightPath, rightIdentity);
            var leftPeer = PeerId.Parse(leftStore.GetSnapshot().LocalPeer);
            var rightPeer = PeerId.Parse(rightStore.GetSnapshot().LocalPeer);
            var clock = Stopwatch.StartNew();
            ulong NowUs() => checked((ulong)clock.Elapsed.TotalMicroseconds + 1);

            var provider = TransportProviderId.Parse("community.test");
            var descriptor = new TransportProviderDescriptor(provider, delivery, 1200);
            var leftWire = new DuplexCandidateWire(descriptor);
            var rightWire = new DuplexCandidateWire(descriptor);
            leftWire.Other = rightWire;
            rightWire.Other = leftWire;

            var qrScope = new OwnedResourceScope();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                var rightIssuer = new ProtocolInvitationIssuer(rightPeer, rightIdentity.ReadPublicKey, () => DateTimeOffset.UtcNow);
                var invitation = rightIssuer.Issue(
                    [new(provider, TransportEndpoint.Parse("fixture:candidate-multichannel"))],
                    DateTimeOffset.UtcNow.AddMinutes(2),
                    qrScope);

                var leftOwnerId = PluginInstanceId.New();
                var rightOwnerId = PluginInstanceId.New();
                var leftProtocol = new CandidateIntegrationControl(leftPeer, leftOwnerId, new ProductProtocolAdmissionAuthority(leftStore, leftIdentity), rightIssuer, NowUs);
                var rightProtocol = new CandidateIntegrationControl(rightPeer, rightOwnerId, new ProductProtocolAdmissionAuthority(rightStore, rightIdentity), rightIssuer, NowUs);

                var leftRegistry = new SessionRegistry(leftPeer);
                var rightRegistry = new SessionRegistry(rightPeer);
                var leftCompanionManager = new PluginCompanionCoordinator(leftProtocol.IsCurrentAuthenticated,
                    (_, _, _, _) => throw new InvalidOperationException("No download"), (_, _, _) => Task.FromResult(OperationResult.Success()));
                var rightCompanionManager = new PluginCompanionCoordinator(rightProtocol.IsCurrentAuthenticated,
                    (_, _, _, _) => throw new InvalidOperationException("No download"), (_, _, _) => Task.FromResult(OperationResult.Success()));
                var leftExchange = new PluginCompanionExchange(leftCompanionManager, leftProtocol.IsCurrentAuthenticated, TimeSpan.FromMilliseconds(15));
                var rightExchange = new PluginCompanionExchange(rightCompanionManager, rightProtocol.IsCurrentAuthenticated, TimeSpan.FromMilliseconds(15));

                try
                {
                    var leftPool = new ConnectionLeasePool(leftRegistry);
                    var rightPool = new ConnectionLeasePool(rightRegistry);
                    var leftSessions = new SessionDirectoryPlugin(leftRegistry, leftPool, leftProtocol, () => leftOwnerId,
                        async (b, ct) => { await leftExchange.CloseRouteAsync(b); await leftCompanionManager.RevokeBindingAsync(b, ct); });
                    var rightSessions = new SessionDirectoryPlugin(rightRegistry, rightPool, rightProtocol, () => rightOwnerId,
                        async (b, ct) => { await rightExchange.CloseRouteAsync(b); await rightCompanionManager.RevokeBindingAsync(b, ct); });

                    PluginRuntimeHost leftHost = null!, rightHost = null!;
                    var leftChannels = new BusinessChannelServicesPlugin(id => leftHost.IsCurrentPlugin(id), (_, _, s) => s.Phase == ProtocolSessionPhase.Authenticated);
                    var rightChannels = new BusinessChannelServicesPlugin(id => rightHost.IsCurrentPlugin(id), (_, _, s) => s.Phase == ProtocolSessionPhase.Authenticated);
                    var leftSample = new CandidateDuplexPlugin();
                    var rightSample = new CandidateDuplexPlugin();
                    var rightAudioPlatform = new CandidateAudioOutputPlatform();
                    var rightAudioReceiver = new AudioReceiverPlugin();

                    leftHost = new([
                        new(SessionDirectoryPlugin.Declaration, () => leftSessions),
                        new(BusinessChannelServicesPlugin.Declaration, () => leftChannels),
                        new(CandidateDuplexPlugin.Declaration, () => leftSample),
                    ]);
                    rightHost = new([
                        new(SessionDirectoryPlugin.Declaration, () => rightSessions),
                        new(BusinessChannelServicesPlugin.Declaration, () => rightChannels),
                        new(CandidateDuplexPlugin.Declaration, () => rightSample),
                        new(CandidateAudioOutputPlatform.Declaration, () => rightAudioPlatform),
                        new(AudioReceiverPlugin.Declaration, () => rightAudioReceiver),
                    ]);
                    await Task.WhenAll(leftHost.InitializeAsync(), rightHost.InitializeAsync());

                    try
                    {
                        var leftAdmissionBinding = new ProtocolAdmissionBinding(leftPeer, rightPeer, leftWire.Id, ExecutionGeneration.From(1), false);
                        var rightAdmissionBinding = new ProtocolAdmissionBinding(rightPeer, null, rightWire.Id, ExecutionGeneration.From(1), true);
                        var leftAdmissionUsage = new CandidateAdmissionUsage(leftWire, leftAdmissionBinding, invitation.Presentation);
                        var rightAdmissionUsage = new CandidateAdmissionUsage(rightWire, rightAdmissionBinding, null);
                        var admittingRight = rightProtocol.AdmitAsync(rightAdmissionBinding, rightAdmissionUsage, timeout.Token);
                        var admittingLeft = leftProtocol.AdmitAsync(leftAdmissionBinding, leftAdmissionUsage, timeout.Token);
                        var admissions = await Task.WhenAll(admittingLeft, admittingRight);
                        leftAdmissionUsage.Deactivate();
                        rightAdmissionUsage.Deactivate();

                        var sessionScope = new OwnedResourceScope();
                        var leftSession = await ProtocolSessionOwner.OpenAsync(leftRegistry, leftPool.Register(rightPeer, leftWire), rightPeer,
                            leftOwnerId, leftOwnerId, leftProtocol, sessionScope,
                            async (b, ct) => { await leftExchange.CloseRouteAsync(b); await leftCompanionManager.RevokeBindingAsync(b, ct); },
                            timeout.Token, admissions[0].BindSessionAsync);
                        var rightSession = await ProtocolSessionOwner.OpenAsync(rightRegistry, rightPool.Register(leftPeer, rightWire), leftPeer,
                            rightOwnerId, rightOwnerId, rightProtocol, sessionScope,
                            async (b, ct) => { await rightExchange.CloseRouteAsync(b); await rightCompanionManager.RevokeBindingAsync(b, ct); },
                            timeout.Token, admissions[1].BindSessionAsync);
                        await Task.WhenAll(admissions[0].CloseAsync(default), admissions[1].CloseAsync(default));

                        var capScope = new OwnedResourceScope();
                        try
                        {
                            Assert.Null(leftSession.GetCompanionSession());
                            Assert.Null(rightSession.GetCompanionSession());

                            await leftSession.PublishLocalCapabilitiesAsync(() =>
                            [
                                new(CapabilityId.Parse("business.audio.send"), "0.1.0"),
                                new(CapabilityId.Parse("sample.peer"), "0.1.0"),
                            ], capScope, timeout.Token);
                            await rightSession.PublishLocalCapabilitiesAsync(() =>
                            [
                                new(CapabilityId.Parse("business.audio.receive"), "0.1.0"),
                                new(CapabilityId.Parse("sample.peer"), "0.1.0"),
                            ], capScope, timeout.Token);

                            while (!leftSession.GetSnapshot().PeerCapabilities.Any(c => c.CapabilityId.Value == "plugin.install-coordination") ||
                                   !rightSession.GetSnapshot().PeerCapabilities.Any(c => c.CapabilityId.Value == "plugin.install-coordination"))
                                await Task.Delay(15, timeout.Token);

                            var leftComp = Assert.IsAssignableFrom<IProtocolCompanionSession>(leftSession.GetCompanionSession());
                            var rightComp = Assert.IsAssignableFrom<IProtocolCompanionSession>(rightSession.GetCompanionSession());
                            await leftExchange.AttachAsync(leftComp.Binding, leftComp, capScope);
                            await rightExchange.AttachAsync(rightComp.Binding, rightComp, capScope);

                            var compPlugin = PluginId.Parse("community.companion");
                            var compReq = new ProtocolCompanionRequest(leftComp.Binding, Guid.NewGuid(), compPlugin,
                                "https://github.com/community/plugin", [new(CapabilityId.Parse("sample.companion"), "^0.1.0", compPlugin)]);
                            await leftExchange.SendRequestAsync(compReq, timeout.Token);
                            while (!leftExchange.GetRemoteDecisions(leftComp.Binding).Any(d => d.Phase == PluginCompanionPhase.AwaitingConsent))
                                await Task.Delay(15, timeout.Token);

                            // Open Duplex sample/primary + real AudioReceiveInstance audio/primary on the same session.
                            var leftPeerInst = leftHost.CreateBusiness(CandidateDuplexPlugin.Declaration.Id, BusinessScope.ForPeer(rightPeer));
                            var rightPeerInst = rightHost.CreateBusiness(CandidateDuplexPlugin.Declaration.Id, BusinessScope.ForPeer(leftPeer));
                            using var bindLP = leftChannels.Bind(leftHost.Snapshots.Single(s => s.Id == CandidateDuplexPlugin.Declaration.Id).InstanceId,
                                new(leftPeerInst.Snapshot.Id, leftPeerInst.Snapshot.Scope, leftPeerInst.Snapshot.Generation), leftSession);
                            using var bindRP = rightChannels.Bind(rightHost.Snapshots.Single(s => s.Id == CandidateDuplexPlugin.Declaration.Id).InstanceId,
                                new(rightPeerInst.Snapshot.Id, rightPeerInst.Snapshot.Scope, rightPeerInst.Snapshot.Generation), rightSession);
                            await Task.WhenAll(leftPeerInst.StartAsync(), rightPeerInst.StartAsync());

                            var rightAudioInst = rightHost.CreateBusiness(AudioReceiverPlugin.Declaration.Id, BusinessScope.ForPeer(leftPeer));
                            var rightAudioReq = new BusinessInstanceRequest(rightAudioInst.Snapshot.Id, rightAudioInst.Snapshot.Scope, rightAudioInst.Snapshot.Generation);
                            using var bindRA = rightChannels.Bind(rightHost.Snapshots.Single(s => s.Id == AudioReceiverPlugin.Declaration.Id).InstanceId,
                                rightAudioReq, rightSession);
                            var startingAudio = rightAudioInst.StartAsync();

                            var senderReq = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(rightPeer), ExecutionGeneration.From(1));
                            var leftAudioLane = await leftSession.OpenChannelAsync(PluginInstanceId.New(), senderReq,
                                ChannelId.Parse("audio/primary"), CapabilityId.Parse("business.audio.send"), ChannelFlowDirection.SendOnly, capScope, timeout.Token);
                            await leftAudioLane.UpdateLocalPropertiesAsync(new([new("audio.route", "1")]), timeout.Token);
                            await foreach (var props in leftAudioLane.WatchPeerPropertiesAsync(timeout.Token).WithCancellation(timeout.Token))
                                if (props.Values.SingleOrDefault(p => p.Name == "audio.route-ack")?.Value == "1") break;
                            await startingAudio;

#pragma warning disable CS0618
                            var opus = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
                            var pcm = new short[960];
                            var packet = new byte[4096];
                            for (int f = 0; f < 10; f++)
                            {
                                for (int s = 0; s < pcm.Length; s++)
                                    pcm[s] = (short)(Math.Sin(2.0 * Math.PI * 440.0 * (f * pcm.Length + s) / 48000.0) * 12000);
                                int count = opus.Encode(pcm, 0, pcm.Length, packet, 0, packet.Length);
                                await leftAudioLane.SendAsync(packet.AsMemory(0, count).ToArray(), timeout.Token);
                            }
#pragma warning restore CS0618
                            await rightAudioPlatform.Speaker.First.Task.WaitAsync(timeout.Token);
                            var metrics = rightAudioReceiver.GetMetrics(rightAudioReq)!;
                            Assert.True(metrics.OutputReady);
                            Assert.True(metrics.IsReceiving);
                            Assert.True(metrics.Rms > 0.1);
                            Assert.True(metrics.DecodedFrames >= 5);

                            // Stop audio/primary; prove sample/primary Duplex channel stays open and delivers messages!
                            await leftAudioLane.ReleaseAsync(timeout.Token);
                            await rightAudioInst.StopAsync(timeout.Token);
                            Assert.Equal(0, leftWire.Closes);
                            Assert.Equal(ProtocolSessionPhase.Authenticated, leftSession.GetSnapshot().Phase);

                            byte[] afterAudio = "candidate-duplex-survives-audio-stop"u8.ToArray();
                            await leftSample.Lanes[leftPeerInst.Snapshot.Id].SendAsync(afterAudio, timeout.Token);
                            await using (var e = rightSample.Lanes[rightPeerInst.Snapshot.Id].ReceiveMessagesAsync(timeout.Token).GetAsyncEnumerator(timeout.Token))
                            {
                                Assert.True(await e.MoveNextAsync());
                                Assert.Equal(afterAudio, e.Current.MessagePayload());
                            }

                            await leftPeerInst.StopAsync(timeout.Token);
                            await rightPeerInst.StopAsync(timeout.Token);
                        }
                        finally
                        {
                            await leftExchange.CloseRouteAsync(leftSession.GetSnapshot().Binding);
                            await rightExchange.CloseRouteAsync(rightSession.GetSnapshot().Binding);
                            await capScope.StopAsync(default);
                            await Task.WhenAll(leftSession.CloseAsync(default), rightSession.CloseAsync(default));
                            await sessionScope.StopAsync(default);
                        }
                    }
                    finally { await Task.WhenAll(leftHost.ShutdownAsync(default), rightHost.ShutdownAsync(default)); }
                }
                finally
                {
                    await leftExchange.CloseAsync();
                    await rightExchange.CloseAsync();
                    await leftCompanionManager.DisposeAsync();
                    await rightCompanionManager.DisposeAsync();
                }
            }
            finally { await qrScope.StopAsync(default); }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class CandidateIntegrationControl(PeerId localPeer, PluginInstanceId owner, IProtocolAdmissionAuthority authority,
        ProtocolInvitationIssuer issuer, Func<ulong> now) : IProtocolControl, IProtocolAdmissionControl
    {
        private readonly HashSet<ProtocolIntegrationSession> _sessions = [];

        public ProtocolAvailability GetSnapshot() => new("0.2.0-alpha.1", "candidate", "candidate",
            [new(CapabilityId.Parse("protocol.admission"), "0.1.0"), new(CapabilityId.Parse("protocol.sessions"), "0.1.0")]);

        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding)
        {
            lock (_sessions) return _sessions.Any(s => s.IsCurrent(binding));
        }

        public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token) =>
            throw new NotSupportedException();

        public async Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token)
        {
            var reader = new ProtocolRecordReader(usage.Descriptor.DeliveryMode, Math.Min(65_575, usage.Descriptor.MaximumSendBytes), Inspect);
            await using var cursor = new ProtocolIntegrationSession.RecordCursor(reader, usage.ReceiveAsync, token, provisional: true);
            byte[]? firstOffer = null;
            byte[] logicalSession, pin, expected;
            string registration;
            string? presentation = null;
            long expiresAt = 0;

            if (binding.Incoming)
            {
                firstOffer = await cursor.TakeAsync();
                var offer = ProtocolSession.InspectIncomingOffer(firstOffer);
                logicalSession = offer.LogicalSession.ToArray();
                pin = offer.Invitation.ToArray();
                registration = Convert.ToHexStringLower(pin);
                expected = [];
            }
            else
            {
                presentation = ((IProtocolInvitationAdmissionUsage)usage).GetInvitationPresentation()!;
                var preview = ProtocolSession.InspectInvitationPresentation(presentation, checked((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()), 600);
                expiresAt = checked((long)preview.ExpiresUnixSeconds);
                logicalSession = Guid.NewGuid().ToByteArray(bigEndian: true);
                pin = new byte[48];
                preview.InvitationId.CopyTo(pin);
                preview.IdentityKey.CopyTo(pin.AsMemory(16));
                registration = Convert.ToHexStringLower(preview.InvitationId.Span);
                expected = Convert.FromHexString(binding.ExpectedPeer!.Value.Value);
            }

            byte[] instance = Guid.NewGuid().ToByteArray(bigEndian: true);
            byte[] localKey = authority.ReadPublicKey();
            var config = ProtocolHostSessionConfiguration.Encode(binding.Incoming, 1, 1, Convert.FromHexString(localPeer.Value),
                expected, logicalSession, instance, instance, localKey, pin, Guid.NewGuid().ToByteArray(bigEndian: true), Guid.NewGuid().ToByteArray(bigEndian: true));
            var handoff = new ProtocolUsageHandoff(usage.SendAsync);
            var io = new ProtocolHostIo(instance, 1, checked((ulong)binding.AttemptGeneration.Value), handoff.SendAsync, _ => handoff.ReleaseAsync());
            var state = new ProtocolHostSessionState(instance);
            var signer = new ProtocolHostSignature(io, instance, instance, (msg, _) => Task.FromResult(authority.Sign(localKey, msg)));
            var qr = new ProtocolHostQrPairing(io, registration, binding.ExpectedPeer, req =>
                binding.Incoming ? issuer.BorrowMaterial(req.RegistrationId) : ProtocolInvitationCarrier.BorrowScanMaterial(presentation!, DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                binding.Incoming ? req => issuer.Consume(req, (u, exp, wall) => authority.ConsumeInvitation(new(u.RegistrationId, u.Peer, u.Attempt, u.BindingDigest, exp), wall)) : null);
            var flow = new ProtocolHostAdmissionFlow(new(io, instance), state,
                req => authority.Evaluate(PeerId.Parse(Convert.ToHexStringLower(req.RemotePeer.Span))) is { } rev
                    ? new(Guid.NewGuid().ToByteArray(bigEndian: true), checked((ulong)rev), ulong.MaxValue, new byte[32]) : null,
                req =>
                {
                    var g = req.Prepared!;
                    var stage = authority.Stage(new(Convert.ToHexStringLower(instance), Convert.ToHexStringLower(req.LogicalSession.Span),
                        localPeer, PeerId.Parse(Convert.ToHexStringLower(req.RemotePeer.Span)), req.Algorithm,
                        Convert.ToHexStringLower(req.PublicKey.Span), Convert.ToHexStringLower(req.BindingDigest.Span),
                        Convert.ToHexStringLower(req.MechanismDigest.Span), Convert.ToHexStringLower(g.Authorization),
                        checked((long)g.Revision), g.DeadlineUs.ToString("x16"), Convert.ToHexStringLower(g.PermissionDigest)))!;
                    return () => state.BindLongTermAuthority(stage());
                });
            var native = ProtocolSession.Create(config);
            ProtocolIntegrationSession? session = null;
            var driver = new ProtocolHostDriver(io, signer, native.TryPoll,
                (cmd, at) => (int)native.DriveAsync(cmd, at, 32).GetAwaiter().GetResult().Status, now,
                (opcode, output, at, _) =>
                {
                    if (opcode == 3) return Task.FromResult<ProtocolHostReceipt?>(flow.Complete(output, at));
                    if (opcode is 5 or 6 or 8 or 11 or 12) return Task.FromResult(session!.ObserveChannel(opcode, output));
                    if (opcode == 10) { state.Observe(output, at); return Task.FromResult(session!.ObserveChannel(opcode, output)); }
                    state.Observe(output, at);
                    return Task.FromResult<ProtocolHostReceipt?>(null);
                }, beforePoll: () => state.MaintainAuthority(io, now()) ?? session?.ReleaseClosingChannelMessage(), qrPairing: qr);
            session = new(native, io, driver, state, handoff, reader, now, binding.Incoming, usage.Descriptor.Id.Value,
                s => { lock (_sessions) _sessions.Remove(s); });
            lock (_sessions) _sessions.Add(session);
            var path = io.AddPath(instance, binding.ConnectionId.Value, usage.Descriptor, [1], Guid.NewGuid().ToByteArray(bigEndian: true), 1);
            await session.AuthenticateAsync(path, firstOffer, cursor, token);
            return session.CreateHandoff(usage, owner);
        }
    }

    private sealed class CandidateDuplexPlugin : IPlugin, IBusinessPlugin
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("candidate.sample.peer"),
            Publisher = "community.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.Business],
            ProvidedCapabilities = [CapabilityId.Parse("sample.peer")],
            ServiceDependencies = [new(BusinessChannelServicesPlugin.FactoryCapability, "^0.1.0")],
        };

        public readonly Dictionary<BusinessInstanceId, IChannelMessageLease> Lanes = [];
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context);

        private sealed class Instance(CandidateDuplexPlugin parent, IBusinessContext context) : IBusinessInstance
        {
            private IServiceLease<IChannelFactory>? _factory;
            private IChannelMessageLease? _lane;
            public BusinessInstanceSnapshot Snapshot { get; private set; } =
                new(context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);
            public async Task StartAsync(CancellationToken token)
            {
                _factory = await context.Services.AcquireAsync<IChannelFactory>(BusinessChannelServicesPlugin.FactoryCapability, token);
                _lane = await _factory.Service.OpenMessagesAsync(ChannelId.Parse("sample/primary"), CapabilityId.Parse("sample.peer"), ChannelFlowDirection.Duplex, token);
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

    private sealed class CandidateAudioOutputPlatform : IPlugin, IServicePlugin
    {
        public static PluginManifest Declaration => new()
        {
            Id = PluginId.Parse("candidate.audio.platform"),
            Publisher = "modi.test",
            Version = "0.1.0",
            ApiRange = "*",
            Roles = [PluginRole.CoreService],
            ProvidedServices = [new(AudioReceiverPlugin.SpeakerOutput, "0.1.0"), new(AudioReceiverPlugin.CableOutput, "0.1.0")],
        };
        public Output Speaker { get; } = new();
        public Output Cable { get; } = new();
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher)
        {
            publisher.Publish<IAudioOutputFactory>(AudioReceiverPlugin.SpeakerOutput, _ => new Factory(Speaker));
            publisher.Publish<IAudioOutputFactory>(AudioReceiverPlugin.CableOutput, _ => new Factory(Cable));
        }
        private sealed class Factory(IAudioOutputLease lease) : IAudioOutputFactory
        {
            public Task<IAudioOutputLease> OpenAsync(CancellationToken token) => Task.FromResult(lease);
        }
        public sealed class Output : IAudioOutputLease
        {
            private bool _ready;
            public bool IsReady => _ready;
            public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Prepare() => _ready = true;
            public void Play() { }
            public void Stop() { }
            public void FeedPcm(ReadOnlySpan<float> pcm) => First.TrySetResult();
            public void Release() => _ready = false;
        }
    }

    private sealed class CandidateAdmissionUsage(DuplexCandidateWire wire, ProtocolAdmissionBinding binding, string? presentation)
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

    private sealed class DuplexCandidateWire(TransportProviderDescriptor descriptor) : ITransportConnection
    {
        private readonly System.Threading.Channels.Channel<byte[]> _inbound = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private volatile TransportConnectionState _state = TransportConnectionState.Connected;
        public DuplexCandidateWire Other { get; set; } = null!;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor => descriptor;
        public TransportConnectionState State => _state;
        public int Closes;

        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            if (_state != TransportConnectionState.Connected) throw new IOException("Closed");
            var bytes = payload.ToArray();
            if (descriptor.DeliveryMode == TransportDeliveryMode.ByteStream && bytes.Length > 11)
            {
                await Other._inbound.Writer.WriteAsync(bytes[..11], token);
                await Other._inbound.Writer.WriteAsync(bytes[11..], token);
            }
            else await Other._inbound.Writer.WriteAsync(bytes, token);
            return new(bytes.Length);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var item in _inbound.Reader.ReadAllAsync(token)) yield return item;
        }

        public Task CloseAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Closes);
            _state = TransportConnectionState.Closed;
            _inbound.Writer.TryComplete();
            Other._inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }
    }
}

file static class ChannelMessageExtensions
{
    public static byte[] MessagePayload(this ChannelMessage message) => message.Payload.ToArray();
}
