using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MoDi.Transports.Usb;

/// <summary>Public ADB host services only. Does not launch clients, start/kill a server, execute shell or create forwards.</summary>
internal static class AdbSmartSocket
{
    internal static async Task<int> ReadVersionAsync(int serverPort, CancellationToken token)
    {
        using var client = await ConnectAsync(serverPort, token).ConfigureAwait(false); var stream = client.GetStream();
        await RequestAsync(stream, "host:version", token).ConfigureAwait(false);
        var version = await ReadFrameAsync(stream, token).ConfigureAwait(false);
        if (version.Length != 4 || !int.TryParse(version, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            throw new IOException("Invalid ADB server version reply");
        return value;
    }
    internal static async Task<TcpClient> OpenServiceAsync(int serverPort, string serial, int devicePort, CancellationToken token)
    {
        var client = await ConnectAsync(serverPort, token).ConfigureAwait(false);
        try
        {
            await RequestAsync(client.GetStream(), "host:transport:" + serial, token).ConfigureAwait(false);
            await RequestAsync(client.GetStream(), "tcp:" + devicePort.ToString(CultureInfo.InvariantCulture), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); return client;
        }
        catch { client.Dispose(); throw; }
    }
    private static async Task<TcpClient> ConnectAsync(int port, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try { await client.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false); return client; }
        catch { client.Dispose(); throw; }
    }
    private static async Task RequestAsync(NetworkStream stream, string request, CancellationToken token)
    {
        var payload = Encoding.ASCII.GetBytes(request);
        if (payload.Length is 0 or > 512) throw new ArgumentException("Invalid ADB service request");
        var prefix = Encoding.ASCII.GetBytes(payload.Length.ToString("X4", CultureInfo.InvariantCulture));
        await stream.WriteAsync(prefix, token).ConfigureAwait(false); await stream.WriteAsync(payload, token).ConfigureAwait(false);
        var status = new byte[4]; await stream.ReadExactlyAsync(status, token).ConfigureAwait(false);
        if (status.AsSpan().SequenceEqual("OKAY"u8)) return;
        if (status.AsSpan().SequenceEqual("FAIL"u8))
        { _ = await ReadFrameAsync(stream, token).ConfigureAwait(false); throw new IOException("ADB rejected the requested target or service"); }
        throw new IOException("Malformed ADB status reply");
    }
    private static async Task<string> ReadFrameAsync(NetworkStream stream, CancellationToken token)
    {
        var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        if (!int.TryParse(Encoding.ASCII.GetString(prefix), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var count) || count is < 0 or > 4096)
            throw new IOException("Invalid or oversized ADB reply frame");
        var data = new byte[count]; await stream.ReadExactlyAsync(data, token).ConfigureAwait(false); return Encoding.UTF8.GetString(data);
    }
}
