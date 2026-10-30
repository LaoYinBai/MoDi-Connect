using System.Text.Json;
using MoDi.Runtime;
using MoDi.Transports.Bluetooth;
using MoDi.Transports.Bluetooth.Windows;
using Windows.Devices.Bluetooth;

// Only passive fixture listener. Does not connect to nearby phones, pair, or change the adapter state.
if (args.Length is < 2 or > 3 || !Guid.TryParse(args[0], out var service)) throw new ArgumentException("Expected isolated fixture service UUID, evidence directory, optional exchange");
var output = Path.GetFullPath(args[1]); Directory.CreateDirectory(output);
var plugin = new BluetoothTransportPlugin(() => new WindowsBluetoothAcceptServer(service)); var host = new PluginRuntimeHost([]);
host.RegisterExternal(new(BluetoothTransportPlugin.Declaration, () => plugin));
try
{
    await host.InitializeAsync();
    if (args.Length == 3 && args[2] == "exchange")
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync();
        var hex = adapter.BluetoothAddress.ToString("X12");
        var address = string.Join(":", Enumerable.Range(0, 6).Select(index => hex.Substring(index * 2, 2)));
        await File.WriteAllTextAsync(Path.Combine(output, "ready.json"), JsonSerializer.Serialize(new { address, service }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var incoming = plugin.AcceptAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);
        if (!await incoming.MoveNextAsync()) throw new IOException("No Bluetooth peer accepted");
        var wire = incoming.Current; var count = 0;
        await foreach (var bytes in wire.ReceiveAsync(deadline.Token))
        {
            foreach (var value in bytes.Span) { if (count >= 131072 || value != count % 251) throw new IOException("Bluetooth fixture vector mismatch"); count++; }
            await wire.SendAsync(bytes, deadline.Token);
            // Wait for the phone to validate the complete echo and close its stream.
            // Local WriteAsync completion alone does not prove remote delivery.
        }
        if (count != 131072) throw new IOException("Premature Bluetooth EOF");
        Console.WriteLine("RAW VECTOR VERIFIED AND PEER EOF OBSERVED");
        await host.ShutdownAsync(default).WaitAsync(deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { sent = count, received = count, state = wire.State.ToString(), kind = "raw Bluetooth only" }));
        Console.WriteLine("RAW BLUETOOTH EXCHANGE AND OWNED STOP PASSED");
        return;
    }
    await using var accepts = plugin.AcceptAsync(default).GetAsyncEnumerator(); var waiting = accepts.MoveNextAsync().AsTask();
    await Task.Delay(500);
    await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    if (await waiting) { await accepts.Current.CloseAsync(default); throw new IOException("Unexpected incoming peer during passive fixture"); }
    await File.WriteAllTextAsync(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { listenerStarted = true, pendingAcceptJoined = true, outboundConnects = 0 }));
    Console.WriteLine("NATIVE BLUETOOTH PASSIVE LISTEN / STOP PASSED");
}
catch (Exception error)
{
    await File.WriteAllTextAsync(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new { type = error.GetType().Name, detail = error.Message })); throw;
}
finally { await host.ShutdownAsync(default); }
