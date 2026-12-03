using System.Reflection;
using System.Runtime.Loader;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ApprovedProtocolPluginTests
{
    [Fact]
    public async Task Unloadable_protocol_reports_failure_without_stopping_core_bootstrap()
    {
        var loader = new UnloadableProtocolContext();
        try
        {
            var adapter = loader.LoadFromAssemblyPath(typeof(ApprovedProtocolPlugin).Assembly.Location);
            var plugin = (IPlugin)Activator.CreateInstance(adapter.GetType(typeof(ApprovedProtocolPlugin).FullName!, throwOnError: true)!)!;
            var host = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => plugin)]);
            await host.InitializeAsync();
            Assert.True(host.CoreBootstrapSucceeded);
            var protocol = (IProtocolControl)plugin;
            var status = protocol.GetSnapshot();
            Assert.Equal(PluginFailureCode.Incompatible, status.Failure?.Code);
            Assert.Equal("APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED", status.Failure?.Diagnostic);
            Assert.Empty(status.SupportedFeatures);
            var usage = new ByteUsage(host.Snapshots.Single().InstanceId);
            var failure = await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() =>
                protocol.OpenSessionAsync(usage.Binding, usage, CancellationToken.None));
            Assert.Equal(status.Failure!.Diagnostic, failure.Code);
            Assert.Equal(0, usage.Sends + usage.Reads + usage.Releases);
            await host.ShutdownAsync(CancellationToken.None);
        }
        finally { loader.Unload(); }
    }

    private sealed class UnloadableProtocolContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) =>
            name.Name == "MoDi.Protocol" ? throw new FileLoadException("Test protocol dependency cannot be loaded") : null;
    }

    [Fact]
    public async Task Scoped_status_reader_cannot_cast_its_service_into_native_session_control()
    {
        var plugin = new ApprovedProtocolPlugin(); var reader = new StatusReader();
        var host = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => plugin)]);
        host.RegisterExternal(new(new PluginManifest { Id = PluginId.Parse("test.protocol-reader"), Publisher = "test.publisher", Version = "0.1.0",
            ApiRange = "^0.1.8", Roles = [PluginRole.Business], ServiceDependencies = [new(CapabilityId.Parse("protocol.status"), "^0.1.0")] }, () => reader));
        await host.InitializeAsync(); await host.ActivateExternalAsync(PluginId.Parse("test.protocol-reader"));
#if MODI_PROTOCOL_INTEGRATION
        Assert.Equal("0.2.0-alpha.1", reader.Status!.GetSnapshot().ArtifactVersion);
#else
        Assert.Equal("0.1.1", reader.Status!.GetSnapshot().ArtifactVersion);
#endif
        Assert.False(reader.Status is IHostControl);
        await host.DeactivateExternalAsync(PluginId.Parse("test.protocol-reader"), CancellationToken.None);
        Assert.Throws<ServiceAccessException>(() => reader.Status.GetSnapshot()); await host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Approved_old_profile_refuses_invitation_generation_and_parse_without_legacy_QR_fallback()
    {
        var plugin = new ApprovedProtocolPlugin(); var scope = new OwnedResourceScope();
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => plugin.CreateInvitationAsync(PeerId.Parse("local"), [], DateTimeOffset.UtcNow.AddMinutes(1), scope, default));
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => plugin.ReadInvitationAsync("old-or-untrusted-presentation", default));
        await scope.StopAsync(default);
    }
#if MODI_PROTOCOL_INTEGRATION
    [Fact]
    public async Task Candidate_issues_and_previews_an_invitation_for_the_owned_identity()
    {
        using var stream = typeof(ApprovedProtocolPlugin).Assembly.GetManifestResourceStream("integration-protocol-lifecycle.json")!;
        using var vectors = System.Text.Json.JsonDocument.Parse(stream);
        byte[] Vector(string name) => Convert.FromHexString(vectors.RootElement.GetProperty(name).GetString()!);
        var publicKey = Vector("identityPublicHex");
        var peer = Vector("identityInitialPeerHex");
        var local = PeerId.Parse(Convert.ToHexStringLower(peer));
        var plugin = new ApprovedProtocolPlugin(local, () => publicKey);
        var host = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => plugin)]);
        await host.InitializeAsync();
        try
        {
            var scope = new OwnedResourceScope().CreateChild();
            await using var invitationScope = scope;
            var endpoint = new ProtocolInvitationEndpoint(TransportProviderId.Parse("transport.usb"),
                TransportEndpoint.Parse("adb://fixture/tcp/12348"));
            var expiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
            var issued = await plugin.CreateInvitationAsync(local, [endpoint], expiresAt, scope.Resources, default);
            var issuedTarget = await plugin.ReadInvitationAsync(issued.Presentation, default);
            Assert.Equal(local, issuedTarget.ExpectedPeer);
            Assert.Equal(endpoint, Assert.Single(issuedTarget.Endpoints));
            Assert.Equal(issued.ExpiresAt, issuedTarget.ExpiresAt);
            await Assert.ThrowsAsync<ArgumentException>(() => plugin.CreateInvitationAsync(
                PeerId.Parse("foreign"), [endpoint], expiresAt, scope.Resources, default));
            var carrier = Vector("dynamicInvitationHex");
            publicKey.CopyTo(carrier, 37);
            peer.CopyTo(carrier, 1);
            long expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 120;
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(carrier.AsSpan(117), expires);
            string Presentation() => "modi://pair/1/" + Convert.ToBase64String(carrier).TrimEnd('=').Replace('+', '-').Replace('/', '_');

            var target = await plugin.ReadInvitationAsync(Presentation(), default);
            Assert.Equal(Convert.ToHexStringLower(peer), target.ExpectedPeer.Value);
            Assert.Equal("local-sample", Assert.Single(target.Endpoints).Endpoint.Value);
            Assert.Equal(expires, target.ExpiresAt.ToUnixTimeSeconds());
            Assert.False(plugin.IsCurrentAuthenticated(new(PeerId.Parse("local"), target.ExpectedPeer,
                SessionId.Parse("session"), ConnectionId.New(), ExecutionGeneration.From(1))));
            carrier[1] ^= 1;
            await Assert.ThrowsAsync<FormatException>(() => plugin.ReadInvitationAsync(Presentation(), default));
        }
        finally { await host.ShutdownAsync(CancellationToken.None); }
    }
#endif

    private sealed class StatusReader : IPlugin
    {
        public IProtocolStatus? Status;
        public async Task InitializeAsync(IPluginContext context, CancellationToken token) =>
            Status = (await context.Services.AcquireAsync<IProtocolStatus>(CapabilityId.Parse("protocol.status"), token)).Service;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }
    [Fact]
    public async Task Actual_approved_binary_bootstraps_but_cannot_grant_nextcore_authentication_or_channels()
    {
        var plugin = new ApprovedProtocolPlugin();
        var host = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => plugin)]);
        await host.InitializeAsync();
        var status = plugin.GetSnapshot();
        Assert.True(host.CoreBootstrapSucceeded);
        Assert.Equal(40, status.SourceCommit.Length);
#if MODI_PROTOCOL_INTEGRATION
        Assert.Equal("0.2.0-alpha.1", status.ArtifactVersion);
        Assert.Equal(new[] { "protocol.native-abi1", "protocol.invitation-preview" },
            status.SupportedFeatures.Select(feature => feature.CapabilityId.Value));
#else
        Assert.Equal("0.1.1", status.ArtifactVersion);
        Assert.Equal("310b3342525c97967da9b9d487c1d815601d30be9e00b24890d335b203383236", status.VectorSha256);
#endif
        Assert.DoesNotContain(status.SupportedFeatures, feature => feature.CapabilityId.Value == "protocol.peer-binding");
        var usage = new ByteUsage(host.Snapshots.Single().InstanceId);
        Assert.False(plugin.IsCurrentAuthenticated(usage.Binding));
        var failure = await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => plugin.OpenSessionAsync(usage.Binding, usage, CancellationToken.None));
        Assert.Equal("APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION", failure.Code);
        Assert.Equal(0, usage.Sends); Assert.Equal(0, usage.Reads); Assert.Equal(0, usage.Releases);
        await usage.ReleaseAsync(CancellationToken.None); Assert.Equal(1, usage.Releases);
        await host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Wrong_peer_or_connection_generation_is_rejected_without_touching_its_byte_usage()
    {
        var plugin = new ApprovedProtocolPlugin(); var host = new PluginRuntimeHost([new(ApprovedProtocolPlugin.Declaration, () => plugin)]);
        await host.InitializeAsync(); var usage = new ByteUsage(host.Snapshots.Single().InstanceId);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.OpenSessionAsync(usage.Binding with { ExpectedPeer = PeerId.Parse("unrelated") }, usage, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.OpenSessionAsync(usage.Binding with { ConnectionGeneration = ExecutionGeneration.From(2) }, usage, CancellationToken.None));
        var other = new ByteUsage(PluginInstanceId.New());
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.OpenSessionAsync(other.Binding, other, CancellationToken.None));
        Assert.Equal(0, usage.Sends + usage.Reads + usage.Releases); await host.ShutdownAsync(CancellationToken.None);
    }
    private sealed class ByteUsage(PluginInstanceId owner) : IProtocolConnectionUsage
    {
        public PluginInstanceId OwnerId { get; } = owner;
        public ProtocolSessionBinding Binding { get; } = new(PeerId.Parse("local"), PeerId.Parse("remote"), SessionId.Parse("session"), ConnectionId.New(), ExecutionGeneration.From(1));
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("community.test"), TransportDeliveryMode.Message, 4096);
        public bool IsActive => Releases == 0;
        public int Sends, Reads, Releases;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) { Sends++; return Task.FromResult(new TransportSendReceipt(bytes.Length)); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { Reads++; await Task.CompletedTask; yield break; }
        public Task ReleaseAsync(CancellationToken token) { Releases++; return Task.CompletedTask; }
    }
}
