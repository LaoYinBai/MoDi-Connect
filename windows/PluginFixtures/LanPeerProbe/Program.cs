using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MoDi.Runtime;
using MoDi.Transports.Lan;
using MoDi.Transports.Lan.Windows;
using MoDi.App.Contracts.Transports;

// Integration fixture only: known raw byte vectors, no MoDi handshake, authentication or private wire envelope.
if (args.Length != 4) throw new ArgumentException("Expected explicit IPv4, interface index, unique service name, output directory");
var address = IPAddress.Parse(args[0]); var index = uint.Parse(args[1]); var name = args[2]; var output = Path.GetFullPath(args[3]);
Directory.CreateDirectory(output);
var plugin = new WindowsLanTransportPlugin(address.ToString(), 0, name, address, index); var host = new PluginRuntimeHost([]);
host.RegisterExternal(new(LanTransportPlugin.Declaration, () => plugin));
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var port = 0;
var stage = "initialize";
try
{
    await host.InitializeAsync().WaitAsync(deadline.Token); port = plugin.ListeningPort!.Value;
    await File.WriteAllTextAsync(Path.Combine(output, "ready.json"), JsonSerializer.Serialize(new { name, endpoint = $"udp://{address}:{port}", layer = "raw LAN only" }), deadline.Token);
    stage = "accept raw datagram source";
    await using var incoming = plugin.AcceptAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
    if (!await incoming.MoveNextAsync()) throw new IOException("No source admitted"); var wire = incoming.Current;
    stage = "read raw test vector";
    await using var reader = wire.ReceiveAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
    if (!await reader.MoveNextAsync() || !reader.Current.Span.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6 })) throw new IOException("Unexpected raw test vector");
    await wire.SendAsync(new byte[] { 6, 5, 4, 3, 2, 1 }, deadline.Token);
    stage = "shutdown and rebind";
    await host.ShutdownAsync(default).WaitAsync(deadline.Token);
    if (wire.State != TransportConnectionState.Closed) throw new IOException("Owned connection did not close");
    using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(new IPEndPoint(address, port));
    await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { received = "010203040506", sent = "060504030201", state = wire.State.ToString(), portRebound = true }), deadline.Token);
    Console.WriteLine("RAW LAN EXCHANGE AND OWNED TEARDOWN PASSED");
}
catch (Exception error)
{
    await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new { stage, failure = error.GetType().Name })); throw;
}
finally
{
    await host.ShutdownAsync(default);
    if (port > 0)
    {
        using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(new IPEndPoint(address, port));
        await File.WriteAllTextAsync(Path.Combine(output, "cleanup.json"), JsonSerializer.Serialize(new { portRebound = true, discovery = plugin.DiscoveryState.ToString() }));
    }
}
