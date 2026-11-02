using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class CoreSessionLifecycleTests
{
    private static (SessionRegistry Sessions, ConnectionLeasePool Pool, SessionDirectoryPlugin Plugin, PluginRuntimeHost Host) Product(ProtocolSessionOwnerTests.Protocol protocol)
    {
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions);
        var plugin = new SessionDirectoryPlugin(sessions, pool, protocol, PluginInstanceId.New, (_, _) => Task.CompletedTask);
        var host = new PluginRuntimeHost([new(SessionDirectoryPlugin.Declaration, () => plugin)]); return (sessions, pool, plugin, host);
    }
    [Fact]
    public async Task Actual_core_session_callback_binds_companion_route_and_close_revokes_the_same_generation()
    {
        var protocol = new ProtocolSessionOwnerTests.Protocol { Companions = true };
        var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions);
        await using var manager = new MoDi.Plugin.Hosting.PluginCompanionCoordinator(protocol.IsCurrentAuthenticated,
            (_, _, _, _) => throw new InvalidOperationException("No consent"), (_, _, _) => Task.FromResult(MoDi.App.Contracts.OperationResult.Success()));
        var exchange = new MoDi.Plugin.Hosting.PluginCompanionExchange(manager, protocol.IsCurrentAuthenticated, TimeSpan.FromMilliseconds(10));
        var plugin = new SessionDirectoryPlugin(sessions, pool, protocol, PluginInstanceId.New,
            async (binding, token) => { await exchange.CloseRouteAsync(binding); await manager.RevokeBindingAsync(binding, token); },
            async (owner, resources, token) => { if (owner.GetCompanionSession() is { } profile) await exchange.AttachAsync(owner.GetSnapshot().Binding, profile, resources); });
        var host = new PluginRuntimeHost([new(SessionDirectoryPlugin.Declaration, () => plugin)]); await host.InitializeAsync();
        var session = await plugin.OpenRegisteredConnectionAsync(pool.Register(PeerId.Parse("remote"), new ProtocolSessionOwnerTests.Wire()), PeerId.Parse("remote"), default);
        var binding = session.GetSnapshot().Binding; var raw = protocol.Lease!; var id = Guid.NewGuid(); var companion = PluginId.Parse("community.companion");
        await raw.CompanionEvents.Writer.WriteAsync(new MoDi.App.Contracts.Protocols.ProtocolCompanionRequest(binding, id, companion, "https://github.com/community/plugin", [new(CapabilityId.Parse("example.capability"), "^1.0.0", companion)]));
        var state = await raw.CompanionDecisions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(PluginCompanionPhase.AwaitingConsent, state.Phase);
        await session.CloseAsync(default); Assert.Equal(PluginCompanionPhase.Revoked, Assert.Single(await manager.GetSnapshotsAsync(default)).Phase);
        await Assert.ThrowsAnyAsync<Exception>(() => exchange.SendRequestAsync(new(binding, Guid.NewGuid(), companion, "https://github.com/community/plugin", [new(CapabilityId.Parse("example.capability"), "^1.0.0", companion)]), default));
        await host.ShutdownAsync(default); await exchange.CloseAsync();
    }
    [Fact]
    public async Task Actual_protected_core_plugin_owns_two_devices_and_reaps_only_the_closed_session()
    {
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var (sessions, pool, plugin, host) = Product(protocol); await host.InitializeAsync();
        var a = new ProtocolSessionOwnerTests.Wire(); var b = new ProtocolSessionOwnerTests.Wire();
        var registeredA = pool.Register(PeerId.Parse("a"), a);
        var one = await plugin.OpenRegisteredConnectionAsync(registeredA, PeerId.Parse("a"), default);
        var two = await plugin.OpenRegisteredConnectionAsync(pool.Register(PeerId.Parse("b"), b), PeerId.Parse("b"), default);
        Assert.Equal(2, plugin.GetProtocolSessions().Count); await one.CloseAsync(default); await plugin.ReapClosedSessionsAsync(default);
        Assert.Single(plugin.GetProtocolSessions()); Assert.Equal(0, b.Closes); Assert.Equal(1, a.Closes);
        Assert.Equal(MoDi.App.Contracts.Protocols.ProtocolSessionPhase.Authenticated, two.GetSnapshot().Phase);
        await host.ShutdownAsync(default); Assert.Equal(1, b.Closes); Assert.Empty(sessions.GetSnapshot().Sessions);
        await Assert.ThrowsAsync<ServiceAccessException>(() => plugin.OpenRegisteredConnectionAsync(registeredA, PeerId.Parse("a"), default));
    }
    [Fact]
    public async Task Repeated_core_session_lifetimes_do_not_exhaust_plugin_root_resource_budget()
    {
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var (sessions, pool, plugin, host) = Product(protocol); await host.InitializeAsync(); var peer = PeerId.Parse("remote");
        for (var i = 0; i < 300; i++)
        {
            var session = await plugin.OpenRegisteredConnectionAsync(pool.Register(peer, new ProtocolSessionOwnerTests.Wire()), peer, default);
            await session.CloseAsync(default); await plugin.ReapClosedSessionsAsync(default);
        }
        Assert.Empty(plugin.GetProtocolSessions()); Assert.Empty(sessions.GetSnapshot().Sessions); Assert.True(host.CoreBootstrapSucceeded); await host.ShutdownAsync(default);
    }
    [Fact]
    public async Task Core_shutdown_cancels_pending_authentication_and_also_closes_the_other_device()
    {
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var (sessions, pool, plugin, host) = Product(protocol); await host.InitializeAsync();
        var a = new ProtocolSessionOwnerTests.Wire(); var b = new ProtocolSessionOwnerTests.Wire();
        await plugin.OpenRegisteredConnectionAsync(pool.Register(PeerId.Parse("a"), a), PeerId.Parse("a"), default);
        protocol.Opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = plugin.OpenRegisteredConnectionAsync(pool.Register(PeerId.Parse("b"), b), PeerId.Parse("b"), default);
        await protocol.Opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var closing = host.ShutdownAsync(default); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await closing.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(1, a.Closes); Assert.Equal(1, b.Closes); Assert.Empty(sessions.GetSnapshot().Sessions);
    }
    [Fact]
    public async Task Failed_session_cleanup_is_visible_and_does_not_skip_another_devices_shutdown()
    {
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var (_, pool, plugin, host) = Product(protocol); await host.InitializeAsync();
        var a = new ProtocolSessionOwnerTests.Wire(); var b = new ProtocolSessionOwnerTests.Wire();
        var first = await plugin.OpenRegisteredConnectionAsync(pool.Register(PeerId.Parse("a"), a), PeerId.Parse("a"), default); var aLease = protocol.Lease!;
        var second = await plugin.OpenRegisteredConnectionAsync(pool.Register(PeerId.Parse("b"), b), PeerId.Parse("b"), default);
        aLease.FailClose = true; await Assert.ThrowsAsync<AggregateException>(() => first.CloseAsync(default));
        await Assert.ThrowsAsync<AggregateException>(() => plugin.ReapClosedSessionsAsync(default));
        Assert.Equal(MoDi.App.Contracts.Protocols.ProtocolSessionPhase.Authenticated, second.GetSnapshot().Phase); Assert.Equal(0, b.Closes);
        Assert.Contains(plugin.GetProtocolSessions(), item => item.Binding.ExpectedPeer == PeerId.Parse("a") && item.Phase == MoDi.App.Contracts.Protocols.ProtocolSessionPhase.Failed);
        await Assert.ThrowsAsync<AggregateException>(() => host.ShutdownAsync(default)); Assert.Equal(1, b.Closes);
    }
}
