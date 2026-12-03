using System.Buffers.Binary;
using System.Text;
using MoDi.App.Contracts.Channels;

namespace MoDi.Protocol.Adapter;

internal static class ProtocolHostChannelProperties
{
    internal const int MaximumBytes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(ChannelProperties properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (properties.Values.Count == 0) return [];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((ushort)properties.Values.Count));
        foreach (var item in properties.Values)
        {
            WriteField(writer, item.Name);
            WriteField(writer, item.Value);
            if (stream.Length > MaximumBytes)
                throw new ArgumentException("Channel properties exceed the native limit", nameof(properties));
        }
        return stream.ToArray();
    }

    internal static ChannelProperties Decode(ReadOnlySpan<byte> snapshot)
    {
        if (snapshot.IsEmpty) return new([]);
        if (snapshot.Length > MaximumBytes || snapshot.Length < sizeof(ushort))
            throw new InvalidDataException("Invalid Channel properties size");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(snapshot);
        if (count is < 1 or > 64) throw new InvalidDataException("Invalid Channel property count");
        var remaining = snapshot[sizeof(ushort)..];
        var properties = new ChannelProperty[count];
        string? previous = null;
        for (int i = 0; i < count; i++)
        {
            string name = ReadField(ref remaining);
            if (previous is not null && string.CompareOrdinal(previous, name) >= 0)
                throw new InvalidDataException("Channel properties are out of order");
            properties[i] = new(name, ReadField(ref remaining));
            previous = name;
        }
        if (!remaining.IsEmpty) throw new InvalidDataException("Trailing Channel property data");
        return new(properties);
    }

    private static void WriteField(BinaryWriter writer, string value)
    {
        byte[] bytes = Utf8.GetBytes(value);
        writer.Write(checked((ushort)bytes.Length));
        writer.Write(bytes);
    }

    private static string ReadField(ref ReadOnlySpan<byte> remaining)
    {
        if (remaining.Length < sizeof(ushort)) throw new InvalidDataException("Truncated Channel property");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(remaining);
        remaining = remaining[sizeof(ushort)..];
        if (remaining.Length < length) throw new InvalidDataException("Truncated Channel property value");
        string value = Utf8.GetString(remaining[..length]);
        remaining = remaining[length..];
        return value;
    }
}
