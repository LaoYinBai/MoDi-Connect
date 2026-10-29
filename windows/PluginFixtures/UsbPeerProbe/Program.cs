using System.Text.Json;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using MoDi.Transports.Usb;

// Explicit host-owned ADB endpoint + confirmed physical device only. No enumeration, forward, shell or MoDi wire.
if (args.Length != 4) throw new ArgumentException("Expected task ADB port, confirmed serial, Android loopback port, output directory");
var output = Path.GetFullPath(args[3]); Directory.CreateDirectory(output);
var plugin = new UsbTransportPlugin(int.Parse(args[0]), 41); var host = new PluginRuntimeHost([]);
host.RegisterExternal(new(UsbTransportPlugin.Declaration, () => plugin));
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45)); var stage = "initialize";
ITransportConnection? wire = null;
try
{
    await host.InitializeAsync(); stage = "explicit device service";
    wire = await plugin.ConnectAsync(new(PeerId.Parse("fixture.confirmed-phone"), TransportEndpoint.Parse($"adb://{args[1]}/tcp/{int.Parse(args[2])}"),
        ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1)), deadline.Token);
    stage = "raw full duplex";
    const int length = 524288;
    var receive = Task.Run(async () =>
    {
        var count = 0;
        await foreach (var chunk in wire.ReceiveAsync(deadline.Token))
        {
            foreach (var value in chunk.Span) { if (count >= length || value != count % 251) throw new IOException("Unexpected raw fixture byte"); count++; }
            if (count == length) return count;
        }
        throw new IOException("Premature USB EOF");
    }, deadline.Token);
    for (var offset = 0; offset < length; offset += 16384)
    {
        var chunk = new byte[Math.Min(16384, length - offset)];
        for (var index = 0; index < chunk.Length; index++) chunk[index] = (byte)((offset + index) % 251);
        await wire.SendAsync(chunk, deadline.Token);
    }
    var received = await receive.WaitAsync(deadline.Token); stage = "owned shutdown";
    await host.ShutdownAsync(default).WaitAsync(deadline.Token);
    if (wire.State != TransportConnectionState.Closed) throw new IOException("USB stream did not close");
    await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { sent = length, received, state = wire.State.ToString(), kind = "raw bytes only" }));
    Console.WriteLine("RAW USB 524288-BYTE ROUNDTRIP AND OWNED TEARDOWN PASSED");
}
catch (Exception error)
{ await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new { stage, failure = error.GetType().Name })); throw; }
finally { await host.ShutdownAsync(default); }
