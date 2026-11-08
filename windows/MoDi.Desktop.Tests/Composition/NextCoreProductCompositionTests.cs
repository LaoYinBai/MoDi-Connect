using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Sessions;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Tests.TestDoubles;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;

public sealed class NextCoreProductCompositionTests
{
    [Fact]
    public async Task Shutdown_cancels_initializing_plugin_before_joining_product_initialization()
    {
        var temp = TempDirectory.Create(); var product = NextCoreProductComposition.Open(temp.Path);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manifest = new PluginManifest { Id = PluginId.Parse("test.cancel-start"), Publisher = "test", Version = "0.1.0", ApiRange = "*", Roles = [PluginRole.CoreService] };
        product.Host.RegisterExternal(new(manifest, () => new WaitingPlugin(entered)), activateAtStartup: true);
        var initializing = product.InitializeAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { await product.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(3)); await initializing; }
        finally { await product.Host.ShutdownAsync(default); await product.ShutdownAsync(default); temp.Dispose(); }
    }
    private sealed class WaitingPlugin(TaskCompletionSource entered) : IPlugin
    {
        public async Task InitializeAsync(IPluginContext context, CancellationToken token) { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task Product_registers_actual_protected_audio_and_refuses_unbound_start_before_opening_output()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        await product.InitializeAsync(default);
        Assert.Contains(product.Host.Snapshots, item => item.Id.Value == "builtin.business.audio" && item.Protected && item.State == MoDi.Runtime.PluginRuntimeState.Initialized);
        Assert.Contains(product.Host.GetPublishedCapabilities(), item => item.CapabilityId.Value == "business.audio.receive" && item.ContractVersion == "0.1.0");
        var audio = product.Host.CreateBusiness(PluginId.Parse("builtin.business.audio"), BusinessScope.ForPeer(PeerId.Parse("not-connected")));
        await Assert.ThrowsAnyAsync<Exception>(() => audio.StartAsync()); await audio.StopAsync(default);
        Assert.Equal(0, product.AudioPlatform.CreatedUsages);
        Assert.Empty(product.Sessions.GetSnapshot().Sessions);
    }
    [Fact]
    public async Task Native_product_uses_real_LAN_plugin_and_registers_it_without_connecting()
    {
        for (var iteration = 0; iteration < 10; iteration++)
        {
        var temp = TempDirectory.Create(); var product = NextCoreProductComposition.OpenNative(temp.Path); var closed = false;
        try
        {
            await product.InitializeAsync(default); Assert.True(product.Host.CoreBootstrapSucceeded);
            Assert.Contains(product.Host.Snapshots, item => item.Id.Value == "core.channels" && item.Protected && item.State == MoDi.Runtime.PluginRuntimeState.Initialized);
            Assert.NotNull(product.NativeLan); Assert.True(product.NativeLan.ListeningPort > 0);
            Assert.Contains(product.Transports.GetProviders(), item => item.Id.Value == "transport.lan");
            Assert.Contains(product.Transports.GetProviders(), item => item.Id.Value == "transport.usb");
            Assert.Contains(product.Transports.GetProviders(), item => item.Id.Value == "transport.bluetooth");
            Assert.Contains(product.Transports.GetProviders(), item => item.Id.Value == "transport.p2p");
            Assert.False(System.IO.Directory.Exists(System.IO.Path.Combine(temp.Path, "nextcore2", "runtime", "usb"))); // No ADB process/key preparation at startup.
            Assert.True(product.Host.Snapshots.Single(item => item.Id.Value == "builtin.transport.lan").Protected);
            Assert.Empty(product.Sessions.GetSnapshot().Sessions);
            await product.ShutdownAsync(default); closed = true;
        }
        catch (Exception error) { throw new AggregateException("Native lifecycle evidence retained at " + temp.Path + "; iteration=" + iteration + "; discovery=" + product.NativeLan?.DiscoveryState + "; nativeFailure=" + product.NativeLan?.DiscoveryFailure + "; snapshots=" + string.Join(";", product.Host.Snapshots.Select(value => value.Id.Value + ":" + value.State + ":" + value.Failure)), error); }
        finally { if (closed) temp.Dispose(); } // Do not mask a retained ownership failure with directory cleanup.
        }

    }
    [Fact]
    public async Task Product_core_session_uses_actual_approved_binary_and_cleans_its_missing_protocol_attempt()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        await product.InitializeAsync(default); var peer = PeerId.Parse("remote"); var wire = new AdmissionWire();
        await Assert.ThrowsAsync<MoDi.App.Contracts.Protocols.ProtocolCapabilityUnavailableException>(() => product.SessionControl.OpenRegisteredConnectionAsync(
            product.Connections.Register(peer, wire), peer, default));
        Assert.Empty(product.Sessions.GetSnapshot().Sessions); Assert.Empty(product.SessionControl.GetProtocolSessions());
        Assert.Equal(1, wire.Closes); Assert.True(product.Host.CoreBootstrapSucceeded);
    }
    private sealed class AdmissionWire : MoDi.App.Contracts.Transports.ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New();
        public MoDi.App.Contracts.Transports.TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("test.wan"), MoDi.App.Contracts.Transports.TransportDeliveryMode.Message, 1024);
        public MoDi.App.Contracts.Transports.TransportConnectionState State { get; private set; } = MoDi.App.Contracts.Transports.TransportConnectionState.Connected;
        public int Closes;
        public Task<MoDi.App.Contracts.Transports.TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => throw new Exception("Missing protocol must not send");
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => throw new Exception("Missing protocol must not receive");
        public Task CloseAsync(CancellationToken token) { Closes++; State = MoDi.App.Contracts.Transports.TransportConnectionState.Closed; return Task.CompletedTask; }
    }
    [Fact]
    public async Task Product_companion_manager_uses_actual_protocol_authority_not_discovery_or_supplied_ids()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        await product.InitializeAsync(CancellationToken.None);
        var binding = new MoDi.App.Contracts.Protocols.ProtocolSessionBinding(product.LocalPeer, PeerId.Parse("candidate"),
            SessionId.Parse("not-authenticated"), ConnectionId.New(), ExecutionGeneration.From(1));
        await Assert.ThrowsAsync<ServiceAccessException>(() => product.PluginCompanionControl.ReceiveAsync(Guid.NewGuid(), binding,
            PluginId.Parse("community.companion"), "https://github.com/community/plugin",
            [new(CapabilityId.Parse("community.example"), "^1.0.0", PluginId.Parse("community.companion"))], CancellationToken.None));
        Assert.Empty(await product.PluginCompanions.GetSnapshotsAsync(default));
    }
    [Fact]
    public async Task Public_data_service_is_owner_bound_revoked_with_consumer_and_persists_across_product_restart()
    {
        using var temp = TempDirectory.Create();
        await using (var first = NextCoreProductComposition.Open(temp.Path))
        {
            var a = new DataConsumer("test.data-a", 10); var b = new DataConsumer("test.data-b", 20);
            first.Host.RegisterExternal(new(a.Manifest, () => a)); first.Host.RegisterExternal(new(b.Manifest, () => b));
            await first.InitializeAsync(CancellationToken.None);
            await first.Host.ActivateExternalAsync(a.Manifest.Id); await first.Host.ActivateExternalAsync(b.Manifest.Id);
            Assert.Equal(new byte[] { 10 }, a.Seen); Assert.Equal(new byte[] { 20 }, b.Seen);
            await first.Host.DeactivateExternalAsync(a.Manifest.Id, CancellationToken.None);
            await Assert.ThrowsAsync<ServiceAccessException>(() => a.Data!.ReadAsync("state", CancellationToken.None));
            Assert.Equal(new byte[] { 20 }, await b.Data!.ReadAsync("state", CancellationToken.None));
        }
        var temporary = Path.Combine(temp.Path, "nextcore2/plugins/data/test.data-a", ".pending-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(temporary, "interrupted and unselected");
        await using var restarted = NextCoreProductComposition.Open(temp.Path);
        var reader = new DataConsumer("test.data-a", null);
        restarted.Host.RegisterExternal(new(reader.Manifest, () => reader)); await restarted.InitializeAsync(CancellationToken.None);
        await restarted.Host.ActivateExternalAsync(reader.Manifest.Id);
        Assert.Equal(new byte[] { 10 }, reader.Seen); Assert.False(File.Exists(temporary));
        Assert.True(restarted.Host.Snapshots.Single(item => item.Id.Value == "core.plugin-data").Protected);
    }
    private sealed class DataConsumer(string id, byte? initial) : IPlugin
    {
        public PluginManifest Manifest => new() { Id = PluginId.Parse(id), Publisher = "test.publisher", Version = "0.1.0", ApiRange = "^0.1.7",
            Roles = [PluginRole.Business], ServiceDependencies = [new(CapabilityId.Parse("plugin.data"), "^0.1.0")] };
        public IPluginDataStore? Data;
        public byte[]? Seen;
        public async Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            var lease = await context.Services.AcquireAsync<IPluginDataStore>(CapabilityId.Parse("plugin.data"), token); Data = lease.Service;
            if (initial is { } value) await Data.WriteAsync("state", new byte[] { value }, token);
            Seen = await Data.ReadAsync("state", token);
        }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }
    [Fact]
    public async Task External_sdk_consumer_reads_actual_registered_directories_without_gaining_core_authority()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        product.Peers.RememberPeer(PeerId.Parse("peer-from-nextcore"), "explicit local memory");
        var reader = new DirectoryReader();
        product.Host.RegisterExternal(new(DirectoryReader.Manifest, () => reader));
        await product.InitializeAsync(CancellationToken.None);
        await product.Host.ActivateExternalAsync(DirectoryReader.Manifest.Id);
        Assert.Equal("peer-from-nextcore", reader.SeenPeer);
        Assert.Equal(0, reader.SessionCount);
        Assert.False(product.Host.Snapshots.Single(entry => entry.Id == DirectoryReader.Manifest.Id).Protected);
    }

    private sealed class DirectoryReader : IPlugin
    {
        public static PluginManifest Manifest => new()
        {
            Id = PluginId.Parse("test.directory-reader"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "*",
            Roles = [PluginRole.CoreService], ServiceDependencies = [new(CapabilityId.Parse("peer.directory"), "*"), new(CapabilityId.Parse("session.directory"), "*")],
        };
        public string? SeenPeer;
        public int SessionCount = -1;
        public async Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            await using var peers = await context.Services.AcquireAsync<IPeerDirectory>(CapabilityId.Parse("peer.directory"), token);
            await using var sessions = await context.Services.AcquireAsync<ISessionDirectory>(CapabilityId.Parse("session.directory"), token);
            SeenPeer = peers.Service.GetSnapshot().Peers.Single().Id.Value;
            SessionCount = sessions.Service.GetSnapshot().Sessions.Count;
        }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task Headless_product_registers_real_protected_services_and_never_requires_ui_or_audio()
    {
        using var temp = TempDirectory.Create();
        await using var product = NextCoreProductComposition.Open(temp.Path);
        await product.InitializeAsync(CancellationToken.None);
        Assert.True(product.Host.CoreBootstrapSucceeded);
        var peers = Assert.Single(product.Host.Snapshots, entry => entry.Id.Value == "core.peers");
        var sessions = Assert.Single(product.Host.Snapshots, entry => entry.Id.Value == "core.sessions");
        Assert.True(product.Host.Snapshots.Single(entry => entry.Id.Value == "core.protocol").Protected);
        Assert.Equal("0.1.1", product.Protocol.GetSnapshot().ArtifactVersion);
        Assert.True(peers.Protected); Assert.True(sessions.Protected);
        Assert.Equal(MoDi.Runtime.PluginRuntimeState.Initialized, peers.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => product.Host.DeactivateExternalAsync(peers.Id, CancellationToken.None));
        Assert.Empty(product.Sessions.GetSnapshot().Sessions);
    }

    [Fact]
    public async Task New_profile_has_one_owner_and_shutdown_preserves_its_own_identity()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.json"), "{\"legacyTrustedPeer\":\"never-import\"}");
        var product = NextCoreProductComposition.Open(temp.Path);
        var identity = product.LocalPeer;
        Assert.Throws<IOException>(() => NextCoreProductComposition.Open(temp.Path));
        await product.InitializeAsync(CancellationToken.None);
        await product.ShutdownAsync(CancellationToken.None);
        await product.ShutdownAsync(CancellationToken.None);
        await using var reopened = NextCoreProductComposition.Open(temp.Path);
        Assert.Equal(identity, reopened.LocalPeer);
        Assert.Empty(reopened.State.GetSnapshot().Peers);
        Assert.True(File.Exists(Path.Combine(temp.Path, "config.json")));
    }
}
