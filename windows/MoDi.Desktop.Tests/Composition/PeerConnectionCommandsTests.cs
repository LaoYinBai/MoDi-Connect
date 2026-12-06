using System.Reflection;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Tests.TestDoubles;
using MoDi.Ui.Avalonia;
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

        // MP02-P17.1: Borrowed PairingAdmission handle exposes mode selection & clears SAS/PAKE confirmations on 0.1.1 denial.
        Assert.Equal(ProtocolAuthorizationMode.LongTerm, core.PairingAdmission.GetSnapshot().SelectedMode);
        core.PairingAdmission.SetSelectedMode(ProtocolAuthorizationMode.Temporary);
        Assert.Equal(ProtocolAuthorizationMode.Temporary, core.PairingAdmission.GetSnapshot().SelectedMode);
        await Assert.ThrowsAsync<ProtocolCapabilityUnavailableException>(() =>
            core.PairingAdmission.ConnectSasObservationAsync(observation, ProtocolAuthorizationMode.Temporary, default));
        Assert.Empty(core.PeerConnections.GetPeers().Targets);

        // OfficialUiHasNoPrivateBackendShortcut: IAvaloniaUiBackend exposes only borrowed public contracts, never state/adapter internals.
        foreach (var prop in typeof(IAvaloniaUiBackend).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.DoesNotContain("MoDi.State", prop.PropertyType.FullName ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain("MoDi.Protocol.Adapter", prop.PropertyType.FullName ?? "", StringComparison.Ordinal);
        }
        Assert.NotNull(typeof(IAvaloniaUiBackend).GetProperty(nameof(IAvaloniaUiBackend.PairingAdmission)));
        Assert.NotNull(typeof(IAvaloniaUiBackend).GetProperty(nameof(IAvaloniaUiBackend.TrustDirectory)));
        Assert.NotNull(typeof(IAvaloniaUiBackend).GetProperty(nameof(IAvaloniaUiBackend.TrustRecovery)));

        await core.ShutdownAsync(default);
        await Assert.ThrowsAsync<ServiceAccessException>(() => core.PeerConnections.CloseIdleSessionAsync(SessionId.Parse("already-absent"), default));
        Assert.Throws<ServiceAccessException>(() => core.PairingAdmission.GetSnapshot());
    }
}
