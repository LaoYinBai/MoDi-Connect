using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Tests.TestDoubles;
using Xunit;
namespace MoDi.Desktop.Tests.Composition;
public sealed class PeerConnectionCommandsTests
{
    [Fact]
    public async Task Actual_public_commands_are_generic_and_repeated_missing_protocol_attempts_clear_confirmations()
    {
        using var temp = TempDirectory.Create(); await using var core = NextCoreProductComposition.Open(temp.Path); await core.InitializeAsync(default);
        using var source = core.Peers.OpenSource(TransportProviderId.Parse("community.fifth"));
        source.Observe("target", 1, TransportEndpoint.Parse("custom:opaque"), "Untrusted nearby device", null);
        var observation = core.PeerConnections.GetPeers().Observations.Single().Id;
        for (var count = 0; count < 150; count++) await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => core.PeerConnections.ConnectObservationAsync(observation, default));
        Assert.Empty(core.PeerConnections.GetPeers().Targets); Assert.Empty(core.PeerConnections.GetSessions());
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() => core.PeerConnections.CreateInvitationAsync([TransportProviderId.Parse("community.fifth")], default));
        Assert.Empty(core.Sessions.GetSnapshot().Sessions);
        Assert.True(await core.PeerConnections.CloseIdleSessionAsync(SessionId.Parse("already-absent"), default));
        await core.ShutdownAsync(default);
        await Assert.ThrowsAsync<ServiceAccessException>(() => core.PeerConnections.CloseIdleSessionAsync(SessionId.Parse("already-absent"), default));
    }
}
