using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using Xunit;

namespace MoDi.Transports.Usb.Tests;

public sealed class UsbTransportPluginTests
{
    private static TransportConnectRequest Request() => new(PeerId.Parse("fixture.phone"), TransportEndpoint.Parse("adb://CaseSensitivePhone/tcp/12348"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    [Fact]
    public async Task Startup_issues_no_command_transport_is_restart_only_and_shutdown_joins_its_streams()
    {
        await using var server = new UsbAdbConnectorTests.AdbStub(); var plugin = new UsbTransportPlugin(server.Port, 41); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(UsbTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync(); Assert.Empty(server.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeactivateExternalAsync(UsbTransportPlugin.Declaration.Id, default));
        var wire = await plugin.ConnectAsync(Request(), default); await host.ShutdownAsync(default); Assert.Equal(TransportConnectionState.Closed, wire.State);
        var before = server.Requests.Length; await Assert.ThrowsAsync<InvalidOperationException>(() => plugin.ConnectAsync(Request(), default)); Assert.Equal(before, server.Requests.Length);
    }
    [Fact]
    public async Task Shutdown_cancels_pending_server_query_and_does_not_wait_for_the_daemon_to_reply()
    {
        await using var server = new UsbAdbConnectorTests.AdbStub { BlockVersionReply = true }; var plugin = new UsbTransportPlugin(server.Port, 41); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(UsbTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync();
        var creating = plugin.ConnectAsync(Request(), default); await server.VersionRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5)); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creating);
        Assert.Equal(new[] { "host:version" }, server.Requests);
    }
}
