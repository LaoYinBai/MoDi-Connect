using System.Net;
using System.Net.Sockets;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Transports.Lan;
using Xunit;

namespace MoDi.Transports.P2p.Tests;

public sealed class LanP2pIsolationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_provider_receive_failure_and_close_keep_the_other_provider_sending_and_receiving(bool failLan)
    {
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        var request = new TransportConnectRequest(PeerId.Parse("fixture.remote"), TransportEndpoint.Parse($"udp://127.0.0.1:{((IPEndPoint)server.LocalEndPoint!).Port}"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
        var lan = await new LanUdpConnector(16).ConnectAsync(request, token); var p2p = await new P2pUdpConnector(16).ConnectAsync(request, token);
        try
        {
            var addresses = new Dictionary<ITransportConnection, EndPoint>();
            foreach (var connection in new[] { lan, p2p })
            {
                await connection.SendAsync(new byte[] { 1 }, token); var buffer = new byte[32];
                addresses.Add(connection, (await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token)).RemoteEndPoint);
            }
            Assert.NotEqual(addresses[lan], addresses[p2p]); var failed = failLan ? lan : p2p; var healthy = failLan ? p2p : lan;
            await using var failedReader = failed.ReceiveAsync(token).GetAsyncEnumerator(token);
            await server.SendToAsync(new byte[17], SocketFlags.None, addresses[failed], token);
            await Assert.ThrowsAnyAsync<Exception>(() => failedReader.MoveNextAsync().AsTask()); Assert.Equal(TransportConnectionState.Failed, failed.State);
            await failed.CloseAsync(token); Assert.Equal(TransportConnectionState.Connected, healthy.State);
            await healthy.SendAsync(new byte[] { 2 }, token); var received = new byte[32];
            var source = await server.ReceiveFromAsync(received, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token); Assert.Equal(2, received[0]);
            await server.SendToAsync(new byte[] { 3 }, SocketFlags.None, source.RemoteEndPoint, token);
            await using var healthyReader = healthy.ReceiveAsync(token).GetAsyncEnumerator(token); Assert.True(await healthyReader.MoveNextAsync()); Assert.Equal(new byte[] { 3 }, healthyReader.Current.ToArray());
        }
        finally { await lan.CloseAsync(default); await p2p.CloseAsync(default); }
    }
}
