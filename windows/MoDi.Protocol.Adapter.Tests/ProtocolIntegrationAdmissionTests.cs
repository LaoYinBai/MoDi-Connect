#if MODI_PROTOCOL_INTEGRATION
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using MoDi.State;
using Xunit;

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
