using System.Net;
using System.Net.Sockets;
using System.Text;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Transports.Usb.Tests;

public sealed class UsbAdbConnectorTests
{
    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_daemon_timeout()
    {
        await using var server = new AdbStub { BlockVersionReply = true }; using var cancellation = new CancellationTokenSource();
        var creating = new UsbAdbConnector(server.Port, 41).ConnectAsync(Request(), cancellation.Token);
        await server.VersionRequested.Task.WaitAsync(TimeSpan.FromSeconds(3)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creating);
        Assert.Equal(new[] { "host:version" }, server.Requests);
    }
    [Fact]
    public async Task Missing_server_fails_without_starting_a_daemon()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        await Assert.ThrowsAsync<SocketException>(() => new UsbAdbConnector(port, 41).ConnectAsync(Request(), default));
    }
    [Fact]
    public async Task Server_loss_closes_old_stream_and_new_attempt_checks_replacement_server_again()
    {
        UsbAdbConnector connector; ITransportConnection wire; int port;
        await using (var server = new AdbStub())
        {
            port = server.Port; connector = new UsbAdbConnector(port, 41); wire = await connector.ConnectAsync(Request(), default);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var reader = wire.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token)) Assert.False(await reader.MoveNextAsync());
        await wire.CloseAsync(default); Assert.Equal(TransportConnectionState.Closed, wire.State);
        await using var replacement = new AdbStub(port: port);
        var reopened = await connector.ConnectAsync(Request(), deadline.Token);
        try
        {
            Assert.NotEqual(wire.Id, reopened.Id);
            Assert.Equal(new[] { "host:version", "host:transport:CaseSensitivePhone", "tcp:12348" }, replacement.Requests);
        }
        finally { await reopened.CloseAsync(default); }
    }
    [Fact]
    public async Task Unresponsive_daemon_has_a_bounded_handshake_without_target_selection()
    {
        await using var server = new AdbStub { BlockVersionReply = true };
        var connector = new UsbAdbConnector(server.Port, 41, TimeSpan.FromMilliseconds(150));
        var creating = connector.ConnectAsync(Request(), default);
        await Assert.ThrowsAsync<TimeoutException>(() => creating.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(creating.IsCompleted, "Test guard expiry is not evidence of a connector timeout");
        Assert.Equal(new[] { "host:version" }, server.Requests);
    }
    [Fact]
    public async Task Cancelled_partial_stream_write_cannot_leave_the_connection_reusable()
    {
        await using var server = new AdbStub { HoldStreams = true };
        var wire = await new UsbAdbConnector(server.Port, 41).ConnectAsync(Request(), default);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var chunk = new byte[65536];
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                while (true) await wire.SendAsync(chunk, deadline.Token);
            });
            Assert.NotEqual(TransportConnectionState.Connected, wire.State);
        }
        finally { await wire.CloseAsync(default).WaitAsync(TimeSpan.FromSeconds(3)); }
    }
    [Fact]
    public async Task Reader_cancellation_keeps_the_owned_stream_available_to_a_new_reader()
    {
        await using var server = new AdbStub(); var connector = new UsbAdbConnector(server.Port, 41); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var wire = await connector.ConnectAsync(Request(), deadline.Token);
        try
        {
            using var cancelled = new CancellationTokenSource(); var reader = wire.ReceiveAsync(cancelled.Token).GetAsyncEnumerator(cancelled.Token);
            var waiting = reader.MoveNextAsync().AsTask(); cancelled.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting); await reader.DisposeAsync();
            Assert.Equal(TransportConnectionState.Connected, wire.State); await wire.SendAsync(new byte[] { 9 }, deadline.Token);
            await using var next = wire.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token); Assert.True(await next.MoveNextAsync()); Assert.Equal(new byte[] { 9 }, next.Current.ToArray());
        }
        finally { await wire.CloseAsync(default); }
    }
    [Fact]
    public async Task Closing_one_device_service_stream_does_not_close_another()
    {
        await using var server = new AdbStub(); var connector = new UsbAdbConnector(server.Port, 41); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var one = await connector.ConnectAsync(Request(), deadline.Token); var two = await connector.ConnectAsync(Request(), deadline.Token);
        try
        {
            Assert.NotEqual(one.Id, two.Id); await one.CloseAsync(default); Assert.Equal(TransportConnectionState.Connected, two.State);
            await two.SendAsync(new byte[] { 7, 8 }, deadline.Token); var bytes = new List<byte>();
            await using var read = two.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
            while (bytes.Count < 2 && await read.MoveNextAsync()) bytes.AddRange(read.Current.ToArray()); Assert.Equal(new byte[] { 7, 8 }, bytes);
        }
        finally { await one.CloseAsync(default); await two.CloseAsync(default); }
    }
    [Fact]
    public async Task Peer_EOF_finishes_the_reader_and_joins_owned_cleanup()
    {
        await using var server = new AdbStub { CloseAfterHandshake = true }; using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var wire = await new UsbAdbConnector(server.Port, 41).ConnectAsync(Request(), deadline.Token);
        await using var read = wire.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token); Assert.False(await read.MoveNextAsync()); Assert.Equal(TransportConnectionState.Closed, wire.State); await wire.CloseAsync(default);
    }
    [Fact]
    public async Task Rejected_serial_does_not_fall_back_to_any_or_first_device()
    {
        await using var server = new AdbStub { RejectTarget = true };
        await Assert.ThrowsAsync<IOException>(() => new UsbAdbConnector(server.Port, 41).ConnectAsync(Request(), default));
        Assert.Equal(new[] { "host:version", "host:transport:CaseSensitivePhone" }, server.Requests);
    }
    [Fact]
    public async Task Malformed_server_status_is_not_accepted_as_a_version_or_stream()
    {
        await using var server = new AdbStub { MalformedVersionStatus = true };
        await Assert.ThrowsAsync<IOException>(() => new UsbAdbConnector(server.Port, 41).ConnectAsync(Request(), default)); Assert.Equal(new[] { "host:version" }, server.Requests);
    }
    private static TransportConnectRequest Request(string endpoint = "adb://CaseSensitivePhone/tcp/12348") =>
        new(PeerId.Parse("fixture.phone"), TransportEndpoint.Parse(endpoint), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    [Fact]
    public async Task Fragmented_ADB_status_selects_only_the_exact_serial_and_preserves_raw_stream_bytes()
    {
        await using var server = new AdbStub(); var connector = new UsbAdbConnector(server.Port, 41);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var token = deadline.Token;
        var endpoint = UsbAdbConnector.BindInvitationEndpoint(
            TransportEndpoint.Parse("usb://loopback/tcp/12348"), "CaseSensitivePhone");
        var wire = await connector.ConnectAsync(Request() with { Endpoint = endpoint }, token);
        try
        {
            Assert.Equal(TransportDeliveryMode.ByteStream, wire.Descriptor.DeliveryMode);
            await wire.SendAsync(new byte[] { 1, 2, 3, 4, 5, 6 }, token);
            var bytes = new List<byte>(); await using var reader = wire.ReceiveAsync(token).GetAsyncEnumerator(token);
            while (bytes.Count < 6 && await reader.MoveNextAsync()) bytes.AddRange(reader.Current.ToArray());
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, bytes);
            Assert.Equal(new[] { "host:version", "host:transport:CaseSensitivePhone", "tcp:12348" }, server.Requests);
        }
        finally { await wire.CloseAsync(default); }
        Assert.Equal(TransportConnectionState.Closed, wire.State);
    }
    [Fact]
    public async Task Version_mismatch_is_rejected_without_device_selection_or_server_restart()
    {
        await using var server = new AdbStub("0028"); var connector = new UsbAdbConnector(server.Port, 41);
        await Assert.ThrowsAsync<IOException>(() => connector.ConnectAsync(Request(), default));
        Assert.Equal(new[] { "host:version" }, server.Requests);
    }
    [Theory]
    [InlineData("adb:///tcp/12348")]
    [InlineData("adb://phone:5555/tcp/12348")]
    [InlineData("adb://phone/tcp/0")]
    [InlineData("adb://phone/tcp/12348;shell:echo")]
    public async Task Invalid_target_never_contacts_any_device(string endpoint)
    {
        await using var server = new AdbStub(); var connector = new UsbAdbConnector(server.Port, 41);
        await Assert.ThrowsAsync<ArgumentException>(() => connector.ConnectAsync(Request(endpoint), default)); Assert.Empty(server.Requests);
    }
    [Theory]
    [InlineData("usb://other/tcp/12348", "CaseSensitivePhone")]
    [InlineData("usb://loopback/tcp/01234", "CaseSensitivePhone")]
    [InlineData("usb://loopback/tcp/65536", "CaseSensitivePhone")]
    [InlineData("usb://loopback/tcp/12348", "host:5555")]
    [InlineData("usb://loopback/tcp/12348", "phone/tcp/5")]
    public void Invitation_requires_a_canonical_port_and_a_local_usb_serial(string hint, string serial)
    {
        Assert.Throws<ArgumentException>(() => UsbAdbConnector.BindInvitationEndpoint(TransportEndpoint.Parse(hint), serial));
    }

    internal sealed class AdbStub : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;
        private readonly List<Task> _children = [];
        private readonly object _gate = new(); private readonly List<string> _requests = [];
        private readonly string _version;
        public bool RejectTarget { get; init; }
        public bool CloseAfterHandshake { get; init; }
        public bool MalformedVersionStatus { get; init; }
        public bool BlockVersionReply { get; init; }
        public bool HoldStreams { get; init; }
        public TaskCompletionSource VersionRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Port { get; }
        public string[] Requests { get { lock (_gate) return _requests.ToArray(); } }
        public AdbStub(string version = "0029", int port = 0) { _version = version; _listener = new(IPAddress.Loopback, port); _listener.Start(); Port = ((IPEndPoint)_listener.LocalEndpoint).Port; _accept = Run(); }
        private async Task Run()
        {
            try { while (!_stop.IsCancellationRequested) { var client = await _listener.AcceptTcpClientAsync(_stop.Token); lock (_gate) _children.Add(Handle(client)); } }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        }
        private async Task Handle(TcpClient client)
        {
            using (client)
            try
            {
                if (HoldStreams) client.ReceiveBufferSize = 1024;
                var stream = client.GetStream(); var request = await ReadRequest(stream); Record(request);
                if (request == "host:version")
                {
                    VersionRequested.TrySetResult();
                    if (BlockVersionReply) await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                    await Fragment(stream, MalformedVersionStatus ? "NOPE" : "OKAY0004" + _version); return;
                }
                Assert.Equal("host:transport:CaseSensitivePhone", request);
                if (RejectTarget) { await Fragment(stream, "FAIL0007offline"); return; }
                await Fragment(stream, "OKAY");
                request = await ReadRequest(stream); Record(request); Assert.Equal("tcp:12348", request); await Fragment(stream, "OKAY");
                if (CloseAfterHandshake) return;
                if (HoldStreams) await Task.Delay(Timeout.InfiniteTimeSpan, _stop.Token);
                var buffer = new byte[256]; int count;
                while ((count = await stream.ReadAsync(buffer, _stop.Token)) > 0) await stream.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        }
        private void Record(string request) { lock (_gate) _requests.Add(request); }
        private async Task<string> ReadRequest(NetworkStream stream)
        { var length = new byte[4]; await stream.ReadExactlyAsync(length, _stop.Token); var bytes = new byte[Convert.ToInt32(Encoding.ASCII.GetString(length), 16)]; await stream.ReadExactlyAsync(bytes, _stop.Token); return Encoding.ASCII.GetString(bytes); }
        private async Task Fragment(NetworkStream stream, string value) { foreach (var b in Encoding.ASCII.GetBytes(value)) await stream.WriteAsync(new byte[] { b }, _stop.Token); }
        public async ValueTask DisposeAsync()
        { _stop.Cancel(); _listener.Stop(); await _accept; Task[] children; lock (_gate) children = _children.ToArray(); await Task.WhenAll(children); _stop.Dispose(); }
    }
}
