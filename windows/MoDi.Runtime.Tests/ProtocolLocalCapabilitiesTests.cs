using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class ProtocolLocalCapabilitiesTests
{
    [Fact]
    public async Task Initial_contract_publication_is_awaited_then_withdrawal_reaches_same_owned_protocol_session()
    {
        var registry = new MoDi.Sessions.SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(registry);
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var scope = new OwnedResourceScope(); var wire = new ProtocolSessionOwnerTests.Wire();
        var owner = await ProtocolSessionOwner.OpenAsync(registry, pool.Register(PeerId.Parse("remote"), wire), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default);
        IReadOnlyList<ProvidedService> capabilities = new[] { new ProvidedService(CapabilityId.Parse("business.test"), "0.1.0") };
        await owner.PublishLocalCapabilitiesAsync(() => Volatile.Read(ref capabilities), scope, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal("0.1.0", Assert.Single(await protocol.Lease!.Publications.Reader.ReadAsync(timeout.Token)).ContractVersion);
        Volatile.Write(ref capabilities, Array.Empty<ProvidedService>());
        Assert.Empty(await protocol.Lease.Publications.Reader.ReadAsync(timeout.Token));
        await owner.CloseAsync(default); await scope.StopAsync(default); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Session_stop_cancels_and_joins_pending_initial_capability_publication()
    {
        var registry = new MoDi.Sessions.SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(registry);
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var scope = new OwnedResourceScope();
        var owner = await ProtocolSessionOwner.OpenAsync(registry, pool.Register(PeerId.Parse("remote"), new ProtocolSessionOwnerTests.Wire()), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default);
        protocol.Lease!.PublicationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = owner.PublishLocalCapabilitiesAsync(() => [], scope, default);
        await protocol.Lease.PublicationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await owner.CloseAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishing); await scope.StopAsync(default);
        Assert.Empty(registry.GetSnapshot().Sessions);
    }
    [Fact]
    public async Task Closed_physical_usage_cannot_keep_cached_authenticated_state()
    {
        var registry = new MoDi.Sessions.SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(registry);
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var scope = new OwnedResourceScope(); var wire = new ProtocolSessionOwnerTests.Wire();
        var owner = await ProtocolSessionOwner.OpenAsync(registry, pool.Register(PeerId.Parse("remote"), wire), PeerId.Parse("remote"),
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, scope, (_, _) => Task.CompletedTask, default);
        await wire.CloseAsync(default); Assert.Equal(ProtocolSessionPhase.Revoked, owner.GetSnapshot().Phase);
        await owner.CloseAsync(default); await scope.StopAsync(default);
    }
}
