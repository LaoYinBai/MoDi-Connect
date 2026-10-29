using System.Net;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MoDi.Transports.P2p;

internal static class P2pEndpoint
{
    private static readonly Regex Pattern = new("\\Audp://([0-9]{1,3}(?:\\.[0-9]{1,3}){3}):([1-9][0-9]{0,4})/?\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    internal static IPEndPoint Parse(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64) throw new ArgumentException("Invalid P2P endpoint");
        var match = Pattern.Match(value);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535)
            throw new ArgumentException("P2P currently requires an exact udp://IPv4:port endpoint");
        var parts = match.Groups[1].Value.Split('.'); var bytes = new byte[4];
        for (var index = 0; index < 4; index++)
            if (!byte.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[index]) || parts[index] != bytes[index].ToString(CultureInfo.InvariantCulture))
                throw new ArgumentException("Noncanonical IPv4 destination");
        if (bytes[0] is 0 or >= 224) throw new ArgumentException("A unicast destination is required");
        return new(new IPAddress(bytes), port);
    }
}
