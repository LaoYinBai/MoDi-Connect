using System.Net;
using System.Net.Sockets;
using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Transports.Lan.Tests;

public sealed class LanUdpListenerTests
{
    [Fact]
    public async Task Passive_listener_accepts_two_sources_and_child_close_keeps_listener_and_other_source_alive()
    {
        await using var listener = new LanUdpListener("127.0.0.1", 0); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        using var a = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); using var b = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        a.Connect(IPAddress.Loopback, listener.Port); b.Connect(IPAddress.Loopback, listener.Port);
        await using var accepted = listener.AcceptAsync(token).GetAsyncEnumerator(token);
        await a.SendAsync(new byte[] { 1 }, SocketFlags.None, token); Assert.True(await accepted.MoveNextAsync()); var first = accepted.Current;
        await b.SendAsync(new byte[] { 2 }, SocketFlags.None, token); Assert.True(await accepted.MoveNextAsync()); var second = accepted.Current; Assert.NotEqual(first.Id, second.Id);
        await using var one = first.ReceiveAsync(token).GetAsyncEnumerator(token); await using var two = second.ReceiveAsync(token).GetAsyncEnumerator(token);
        Assert.True(await one.MoveNextAsync()); Assert.Equal(new byte[] { 1 }, one.Current.ToArray()); Assert.True(await two.MoveNextAsync()); Assert.Equal(new byte[] { 2 }, two.Current.ToArray());
        await first.CloseAsync(token); Assert.Equal(TransportConnectionState.Closed, first.State); Assert.Equal(TransportConnectionState.Connected, second.State);
        await second.SendAsync(new byte[] { 3 }, token); var buffer = new byte[16]; var count = await b.ReceiveAsync(buffer, SocketFlags.None, token); Assert.Equal(new byte[] { 3 }, buffer.AsSpan(0, count).ToArray());
        await b.SendAsync(new byte[] { 4 }, SocketFlags.None, token); Assert.True(await two.MoveNextAsync()); Assert.Equal(new byte[] { 4 }, two.Current.ToArray());
    }
    [Fact]
    public async Task Oversized_packet_fails_only_its_known_source_and_unknown_oversized_source_is_not_admitted()
    {
        await using var listener = new LanUdpListener("127.0.0.1", 0, 16, 4); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        using var a = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); using var b = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        a.Connect(IPAddress.Loopback, listener.Port); b.Connect(IPAddress.Loopback, listener.Port);
        await using var accepted = listener.AcceptAsync(token).GetAsyncEnumerator(token);
        await a.SendAsync(new byte[] { 1 }, SocketFlags.None, token); Assert.True(await accepted.MoveNextAsync()); var first = accepted.Current;
        await using var read = first.ReceiveAsync(token).GetAsyncEnumerator(token); Assert.True(await read.MoveNextAsync());
        await a.SendAsync(new byte[17], SocketFlags.None, token); await Assert.ThrowsAsync<IOException>(() => read.MoveNextAsync().AsTask());
        await b.SendAsync(new byte[17], SocketFlags.None, token); await b.SendAsync(new byte[] { 2 }, SocketFlags.None, token);
        Assert.True(await accepted.MoveNextAsync()); var second = accepted.Current;
        await using var readSecond = second.ReceiveAsync(token).GetAsyncEnumerator(token); Assert.True(await readSecond.MoveNextAsync()); Assert.Equal(new byte[] { 2 }, readSecond.Current.ToArray());
        await first.CloseAsync(token); await second.CloseAsync(token);
    }
    [Fact]
    public async Task Listener_dispose_closes_all_owned_children_and_releases_actual_bound_port()
    {
        var listener = new LanUdpListener("127.0.0.1", 0); var port = listener.Port; using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); sender.Connect(IPAddress.Loopback, port);
        await using var accepted = listener.AcceptAsync(token).GetAsyncEnumerator(token); await sender.SendAsync(new byte[] { 1 }, SocketFlags.None, token); Assert.True(await accepted.MoveNextAsync()); var wire = accepted.Current;
        await listener.DisposeAsync(); await listener.DisposeAsync(); Assert.Equal(TransportConnectionState.Closed, wire.State); Assert.False(await accepted.MoveNextAsync());
        using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }
}
