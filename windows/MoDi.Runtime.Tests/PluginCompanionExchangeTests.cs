using System.Threading.Channels;
using MoDi.App.Contracts;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Plugin.Hosting;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class PluginCompanionExchangeTests
{
    private static ProtocolSessionBinding Binding() => new(PeerId.Parse("local"), PeerId.Parse("remote"), SessionId.Parse("test"), MoDi.App.Contracts.Plugins.ConnectionId.New(), ExecutionGeneration.From(1));
    [Fact]
    public async Task Authenticated_request_is_delivered_without_download_and_local_decision_is_relayed()
    {
        var binding = Binding(); var downloads = 0; var scope = new OwnedResourceScope(); var wire = new Wire(binding);
        await using var manager = new PluginCompanionCoordinator(b => b == binding,
            (_, _, _, _) => { downloads++; throw new InvalidOperationException("No consent was given"); }, (_, _, _) => Task.FromResult(OperationResult.Success()));
        var exchange = new PluginCompanionExchange(manager, b => b == binding, TimeSpan.FromMilliseconds(10)); await exchange.AttachAsync(binding, wire, scope);
        var id = Guid.NewGuid(); var plugin = PluginId.Parse("community.companion");
        await wire.Events.Writer.WriteAsync(new ProtocolCompanionRequest(binding, id, plugin, "https://github.com/community/plugin", [new(CapabilityId.Parse("example.capability"), "^1.0.0", plugin)]));
        var first = await wire.Decisions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(PluginCompanionPhase.AwaitingConsent, first.Phase); Assert.Equal(0, downloads);
        await manager.RespondAsync(id, false, default);
        var next = await wire.Decisions.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(PluginCompanionPhase.Declined, next.Phase); Assert.Equal(0, downloads);
        await exchange.CloseAsync(); await scope.StopAsync(default);
    }
    [Fact]
    public async Task Outgoing_request_is_correlated_and_revocation_blocks_further_sends()
    {
        var binding = Binding(); var authorized = true; var scope = new OwnedResourceScope(); var wire = new Wire(binding);
        await using var manager = new PluginCompanionCoordinator(_ => authorized, (_, _, _, _) => throw new InvalidOperationException(), (_, _, _) => Task.FromResult(OperationResult.Success()));
        var exchange = new PluginCompanionExchange(manager, _ => authorized, TimeSpan.FromMilliseconds(10)); await exchange.AttachAsync(binding, wire, scope);
        var plugin = PluginId.Parse("community.companion"); var request = new ProtocolCompanionRequest(binding, Guid.NewGuid(), plugin, "https://github.com/community/plugin", [new(CapabilityId.Parse("example.capability"), "^1.0.0", plugin)]);
        await exchange.SendRequestAsync(request, default); Assert.Equal(1, wire.Requests);
        await wire.Events.Writer.WriteAsync(new ProtocolCompanionDecision(binding, request.RequestId, PluginCompanionPhase.Ready));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (exchange.GetRemoteDecisions(binding).Count == 0) await Task.Delay(1, deadline.Token);
        Assert.Equal(PluginCompanionPhase.Ready, Assert.Single(exchange.GetRemoteDecisions(binding)).Phase);
        authorized = false; await Assert.ThrowsAnyAsync<Exception>(() => exchange.SendRequestAsync(request, default)); Assert.Equal(1, wire.Requests);
        await exchange.CloseAsync(); await scope.StopAsync(default);
    }
    [Fact]
    public async Task Foreign_connection_generation_is_quarantined_without_creating_a_consent_request()
    {
        var binding = Binding(); var scope = new OwnedResourceScope(); var wire = new Wire(binding);
        await using var manager = new PluginCompanionCoordinator(b => b == binding, (_, _, _, _) => throw new InvalidOperationException(), (_, _, _) => Task.FromResult(OperationResult.Success()));
        var exchange = new PluginCompanionExchange(manager, b => b == binding, TimeSpan.FromMilliseconds(10)); await exchange.AttachAsync(binding, wire, scope);
        var plugin = PluginId.Parse("community.companion");
        await wire.Events.Writer.WriteAsync(new ProtocolCompanionRequest(binding with { ConnectionGeneration = ExecutionGeneration.From(2) }, Guid.NewGuid(), plugin, "https://github.com/community/plugin", [new(CapabilityId.Parse("example.capability"), "^1.0.0", plugin)]));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); while (exchange.GetFailure(binding) == null) await Task.Delay(1, deadline.Token);
        Assert.Empty(await manager.GetSnapshotsAsync(default)); Assert.False(wire.Decisions.Reader.TryRead(out _));
        await exchange.CloseAsync(); await scope.StopAsync(default);
    }
    private sealed class Wire(ProtocolSessionBinding binding) : IProtocolCompanionSession
    {
        public ProtocolSessionBinding Binding => binding;
        internal Channel<ProtocolCompanionEvent> Events = System.Threading.Channels.Channel.CreateUnbounded<ProtocolCompanionEvent>(); internal Channel<ProtocolCompanionDecision> Decisions = System.Threading.Channels.Channel.CreateUnbounded<ProtocolCompanionDecision>(); internal int Requests;
        public IAsyncEnumerable<ProtocolCompanionEvent> ReceiveEventsAsync(CancellationToken token) => Events.Reader.ReadAllAsync(token);
        public Task SendRequestAsync(ProtocolCompanionRequest request, CancellationToken token) { token.ThrowIfCancellationRequested(); Requests++; return Task.CompletedTask; }
        public Task SendDecisionAsync(ProtocolCompanionDecision decision, CancellationToken token) => Decisions.Writer.WriteAsync(decision, token).AsTask();
    }
}
