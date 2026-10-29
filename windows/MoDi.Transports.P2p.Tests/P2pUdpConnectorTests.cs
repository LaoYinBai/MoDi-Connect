using System.Net;
using System.Net.Sockets;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Transports.P2p.Tests;

public sealed class P2pUdpConnectorTests
{
    [Fact]
    public void Endpoint_validation_matches_shared_vectors_without_DNS_or_socket_side_effects()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "version.json"))) root = root.Parent;
        Assert.NotNull(root);
        foreach (var line in File.ReadLines(Path.Combine(root.FullName, "scripts/architecture/nextcore2-p2p-endpoints.tsv")).Where(line => !line.StartsWith('#') && line.Length != 0))
        {
            var fields = line.Split('\t'); var accepted = bool.Parse(fields[2]);
            if (accepted) Assert.InRange(P2pEndpoint.Parse(fields[1]).Port, 1, 65535);
            else Assert.Throws<ArgumentException>(() => P2pEndpoint.Parse(fields[1]));
        }
    }
    [Fact]
    public async Task Oversized_receive_is_observable_and_does_not_affect_another_connection()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        var connector = new P2pUdpConnector(16, 4); var a = await connector.ConnectAsync(Request(server), token); var b = await connector.ConnectAsync(Request(server), token);
        try
        {
            await a.SendAsync(new byte[] { 1 }, token); var address = (await Receive(server, token)).Source;
            await using var reader = a.ReceiveAsync(token).GetAsyncEnumerator(token);
            await server.SendToAsync(new byte[17], SocketFlags.None, address, token);
            var error = await Assert.ThrowsAnyAsync<Exception>(() => reader.MoveNextAsync().AsTask()); Assert.True(error is IOException or SocketException);
            Assert.Equal(TransportConnectionState.Failed, a.State); Assert.Equal(TransportConnectionState.Connected, b.State);
            await b.SendAsync(new byte[] { 8 }, token); Assert.Equal(new byte[] { 8 }, (await Receive(server, token)).Bytes);
        }
        finally { await a.CloseAsync(CancellationToken.None); await b.CloseAsync(CancellationToken.None); }
    }
    [Fact]
    public async Task Slow_reader_overflow_fails_one_connection_with_an_observable_error()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        var wire = await new P2pUdpConnector(16, 1).ConnectAsync(Request(server), token);
        try
        {
            await wire.SendAsync(new byte[] { 1 }, token); var address = (await Receive(server, token)).Source;
            await server.SendToAsync(new byte[] { 2 }, SocketFlags.None, address, token); await server.SendToAsync(new byte[] { 3 }, SocketFlags.None, address, token);
            while (wire.State == TransportConnectionState.Connected) await Task.Delay(1, token);
            Assert.Equal(TransportConnectionState.Failed, wire.State);
            await using var reader = wire.ReceiveAsync(token).GetAsyncEnumerator(token); Assert.True(await reader.MoveNextAsync());
            await Assert.ThrowsAsync<IOException>(() => reader.MoveNextAsync().AsTask());
        }
        finally { await wire.CloseAsync(CancellationToken.None); }
    }
    private static Socket Server()
    { var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)); return socket; }
    private static TransportConnectRequest Request(Socket server) => new(PeerId.Parse("fixture.remote"),
        TransportEndpoint.Parse("udp://127.0.0.1:" + ((IPEndPoint)server.LocalEndPoint!).Port), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    private static async Task<(byte[] Bytes, EndPoint Source)> Receive(Socket server, CancellationToken token)
    { var data = new byte[2048]; var result = await server.ReceiveFromAsync(data, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token); return (data.AsSpan(0, result.ReceivedBytes).ToArray(), result.RemoteEndPoint); }
    [Fact]
    public async Task Actual_datagrams_preserve_boundaries_and_receive_memory_lifetime()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        var wire = await new P2pUdpConnector().ConnectAsync(Request(server), token);
        try
        {
            Assert.Equal(TransportConnectionState.Connected, wire.State);
            Assert.Equal(3, (await wire.SendAsync(new byte[] { 1, 2, 3 }, token)).BytesTransferred);
            var packet = await Receive(server, token); Assert.Equal(new byte[] { 1, 2, 3 }, packet.Bytes);
            await using var incoming = wire.ReceiveAsync(token).GetAsyncEnumerator(token);
            await server.SendToAsync(new byte[] { 4, 5 }, SocketFlags.None, packet.Source, token); Assert.True(await incoming.MoveNextAsync()); var first = incoming.Current;
            await server.SendToAsync(new byte[] { 6 }, SocketFlags.None, packet.Source, token); Assert.True(await incoming.MoveNextAsync());
            Assert.Equal(new byte[] { 4, 5 }, first.ToArray()); Assert.Equal(new byte[] { 6 }, incoming.Current.ToArray());
        }
        finally { await wire.CloseAsync(CancellationToken.None); }
    }
    [Fact]
    public async Task Two_connections_are_duplex_and_closing_one_releases_only_its_socket()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        var connector = new P2pUdpConnector(); var a = await connector.ConnectAsync(Request(server), token); var b = await connector.ConnectAsync(Request(server), token);
        try
        {
            await a.SendAsync(new byte[] { 1 }, token); var one = await Receive(server, token);
            await b.SendAsync(new byte[] { 2 }, token); var two = await Receive(server, token); Assert.NotEqual(one.Source, two.Source);
            await a.CloseAsync(token); Assert.Equal(TransportConnectionState.Closed, a.State);
            using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(one.Source);
            Assert.Equal(TransportConnectionState.Connected, b.State); await b.SendAsync(new byte[] { 3 }, token); Assert.Equal(new byte[] { 3 }, (await Receive(server, token)).Bytes);
            await using var receive = b.ReceiveAsync(token).GetAsyncEnumerator(token);
            await server.SendToAsync(new byte[] { 9 }, SocketFlags.None, two.Source, token); Assert.True(await receive.MoveNextAsync()); Assert.Equal(new byte[] { 9 }, receive.Current.ToArray());
        }
        finally { await a.CloseAsync(CancellationToken.None); await b.CloseAsync(CancellationToken.None); }
    }
    [Fact]
    public async Task Close_completes_pending_receive_and_is_idempotent()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var wire = await new P2pUdpConnector().ConnectAsync(Request(server), deadline.Token);
        await using var read = wire.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token); var pending = read.MoveNextAsync().AsTask();
        await Task.WhenAll(wire.CloseAsync(deadline.Token), wire.CloseAsync(deadline.Token)); Assert.False(await pending); Assert.Equal(TransportConnectionState.Closed, wire.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wire.SendAsync(new byte[] { 1 }, deadline.Token));
    }
    [Fact]
    public async Task Cancelling_a_reader_does_not_close_the_physical_connection()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); using var cancellation = new CancellationTokenSource();
        var wire = await new P2pUdpConnector().ConnectAsync(Request(server), deadline.Token);
        try
        {
            await using (var first = wire.ReceiveAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token))
            { var pending = first.MoveNextAsync().AsTask(); cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending); }
            Assert.Equal(TransportConnectionState.Connected, wire.State); await wire.SendAsync(new byte[] { 1 }, deadline.Token); var packet = await Receive(server, deadline.Token);
            await using var second = wire.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
            await server.SendToAsync(new byte[] { 7 }, SocketFlags.None, packet.Source, deadline.Token); Assert.True(await second.MoveNextAsync());
        }
        finally { await wire.CloseAsync(CancellationToken.None); }
    }
    [Fact]
    public async Task Oversized_send_is_rejected_without_poisoning_other_valid_operations()
    {
        using var server = Server(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var wire = await new P2pUdpConnector(16, 4).ConnectAsync(Request(server), deadline.Token);
        try { await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => wire.SendAsync(new byte[17], deadline.Token)); await wire.SendAsync(new byte[] { 1 }, deadline.Token); Assert.Single((await Receive(server, deadline.Token)).Bytes); }
        finally { await wire.CloseAsync(CancellationToken.None); }
    }
    [Theory]
    [InlineData("tcp://127.0.0.1:1234")]
    [InlineData("udp://example.invalid:1234")]
    [InlineData("udp://127.0.0.1:1234/path")]
    [InlineData("udp://user@127.0.0.1:1234")]
    public async Task Invalid_endpoint_does_not_fall_back_to_any_other_target(string endpoint)
    {
        var request = new TransportConnectRequest(PeerId.Parse("fixture.remote"), TransportEndpoint.Parse(endpoint), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
        await Assert.ThrowsAsync<ArgumentException>(() => new P2pUdpConnector().ConnectAsync(request, CancellationToken.None));
    }
}
