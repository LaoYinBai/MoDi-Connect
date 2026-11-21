using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Fact]
    public async Task Windows_session_directory_binds_native_admission_and_releases_the_wire()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-session-");
        try
        {
            string leftPath = Path.Combine(root.FullName, "left");
            string rightPath = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(leftPath);
            var rightIdentity = OpenIdentity(rightPath);
            using var left = OpenBound(leftPath, leftIdentity);
            using var right = OpenBound(rightPath, rightIdentity);
            var wire = new HandoffWire();
            var remote = new AdmissionPeer(92, 1, right, rightIdentity, temporary: false);
            var localPeer = PeerId.Parse(left.GetSnapshot().LocalPeer);
            var protocolOwner = PluginInstanceId.New();
            var registry = new SessionRegistry(localPeer);
            ulong now = 1;
            var profile = new HandoffProfile(async (usage, bound, token) =>
            {
                var use = new ProtocolUsageHandoff(usage.SendAsync);
                var local = new AdmissionPeer(91, 0, left, leftIdentity, temporary: false, physicalUsage: use);
                await local.StartAsync(now, wire);
                await remote.StartAsync(now);
                bool confirmed = false;
                var localInput = new Queue<byte[]>();
                for (int turn = 0; turn < 64 && local.State.VerifiedPeer is null; turn++)
                {
                    token.ThrowIfCancellationRequested();
                    remote.MoveOutboundTo(wire.Inbound);
                    await foreach (var record in usage.ReceiveAsync(token)) localInput.Enqueue(record.ToArray());
                    await local.TurnAsync(localInput, ++now);
                    await remote.TurnAsync(wire.Outbound, now);
                    if (confirmed || local.Consent is null || remote.Consent is null) continue;
                    Assert.Equal(local.Consent.Digits, remote.Consent.Digits);
                    Assert.Empty(registry.GetSnapshot().Sessions);
                    await local.ConfirmAsync(now);
                    await remote.ConfirmAsync(now);
                    confirmed = true;
                }
                Assert.Equal(remote.Peer, local.State.VerifiedPeer);
                Assert.True(wire.Reads > 0 && wire.Sends > 0);
                return ProtocolAdmissionHandoff.FromNative(usage, protocolOwner, local.State, async (final, bindToken) =>
                {
                    Assert.False(usage.IsActive);
                    Assert.Equal(wire.Id, final.Binding.ConnectionId);
                    await use.TransferAsync(final.SendAsync, final.ReleaseAsync, bindToken);
                    int sendsBeforePublication = wire.Sends;
                    await local.PublishCapabilityAsync(++now);
                    Assert.True(wire.Sends > sendsBeforePublication);
                    var lease = new HandoffLease(final.Binding, local.State, () => local.StopAsync(now));
                    bound(lease);
                    return lease;
                }, () => local.StopAsync(now));
            });
            var directory = new SessionDirectoryPlugin(registry, new ConnectionLeasePool(registry), profile, () => protocolOwner);
            var host = new PluginRuntimeHost([new(SessionDirectoryPlugin.Declaration, () => directory)]);
            await host.InitializeAsync();
            try
            {
                var session = await directory.AdmitConnectionAsync(wire, remote.Peer, ExecutionGeneration.From(1), false, default)
                    .WaitAsync(TimeSpan.FromSeconds(10));
                var snapshot = session.GetSnapshot();
                Assert.Equal(ProtocolSessionPhase.Authenticated, snapshot.Phase);
                Assert.Equal(remote.Peer, snapshot.Binding.ExpectedPeer);
                Assert.Equal(remote.Peer, session.GetLongTermPeer());
                Assert.Equal(0, wire.Closes);
                left.Revoke(remote.Peer);
                Assert.Equal(ProtocolSessionPhase.Revoked, session.GetSnapshot().Phase);
                await session.CloseAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(1, wire.Closes);
                Assert.Equal(ProtocolSessionPhase.Closed, session.GetSnapshot().Phase);
            }
            finally
            {
                await host.ShutdownAsync(default);
                await remote.StopAsync(now);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class HandoffProfile(Func<IProtocolAdmissionUsage, Action<HandoffLease>, CancellationToken, Task<ProtocolAdmissionHandoff>> admit)
        : IProtocolControl, IProtocolAdmissionControl
    {
        private HandoffLease? _bound;

        public ProtocolAvailability GetSnapshot() => new("0.2.0-alpha.1", "candidate", "candidate",
            [new(CapabilityId.Parse("protocol.admission"), "0.1.0"), new(CapabilityId.Parse("protocol.sessions"), "0.1.0")]);
        public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) =>
            _bound?.GetSnapshot() is { Phase: ProtocolSessionPhase.Authenticated } current && current.Binding == binding;
        public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken token) =>
            throw new InvalidOperationException("Admission must retain the verified native instance");

        public async Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token)
        {
            Assert.Equal(binding, usage.Binding);
            return await admit(usage, lease => _bound = lease, token);
        }
    }

    private sealed class HandoffLease(ProtocolSessionBinding binding, ProtocolHostSessionState state, Func<Task> stop)
        : IProtocolSessionLease, IProtocolAuthorizationStatus
    {
        public ProtocolSessionSnapshot GetSnapshot() => new(binding, state.Phase, []);
        public ProtocolAuthorizationMode? GetCurrentAuthorizationMode(ProtocolSessionBinding changed) => changed == binding ? state.AuthorizationMode : null;
        public async IAsyncEnumerable<ProtocolSessionSnapshot> WatchAsync([EnumeratorCancellation] CancellationToken token)
        {
            yield return GetSnapshot();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
            CapabilityId purpose, ChannelFlowDirection direction, IResourceScope resources, CancellationToken token) =>
            throw new NotSupportedException("This fixture exercises physical admission and Session ownership");
        public Task CloseAsync(CancellationToken token) => stop().WaitAsync(token);
    }

    private sealed class HandoffWire : ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("community.test"), TransportDeliveryMode.Message, 1200);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        internal Queue<byte[]> Inbound { get; } = new();
        internal Queue<byte[]> Outbound { get; } = new();
        internal int Reads { get; private set; }
        internal int Sends { get; private set; }
        internal int Closes { get; private set; }
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Outbound.Enqueue(payload.ToArray());
            Sends++;
            return Task.FromResult(new TransportSendReceipt(payload.Length));
        }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            while (Inbound.TryDequeue(out var record))
            {
                token.ThrowIfCancellationRequested();
                Reads++;
                yield return record;
            }
        }
        public Task CloseAsync(CancellationToken token)
        {
            Closes++;
            State = TransportConnectionState.Closed;
            return Task.CompletedTask;
        }
    }
}
