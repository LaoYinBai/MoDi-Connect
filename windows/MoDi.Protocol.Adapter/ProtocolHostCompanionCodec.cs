using System.Buffers.Binary;
using System.Text;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

internal static class ProtocolHostCompanionCodec
{
    private const byte WireVersion = 1;
    private const byte RequestKind = 1;
    private const byte DecisionKind = 2;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] EncodeRequest(ProtocolSessionBinding sessionBinding, ProtocolCompanionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Binding != sessionBinding)
            throw new InvalidOperationException("Companion request does not match the current Session binding");
        if (request.RequestId == Guid.Empty || !PluginId.TryParse(request.PluginId.Value, out _))
            throw new ArgumentException("Invalid companion request identity", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Source) || request.Source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid companion source", nameof(request));
        if (request.Requirements is null || request.Requirements.Count is 0 or > 32)
            throw new ArgumentException("Companion request requirements must contain 1..32 entries", nameof(request));

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, StrictUtf8, leaveOpen: true))
        {
            writer.Write(WireVersion);
            writer.Write(RequestKind);
            writer.Write(request.RequestId.ToByteArray(bigEndian: true));
            WriteText(writer, request.PluginId.Value, 128);
            WriteText(writer, request.Source.Trim(), 2048);
            writer.Write((byte)request.Requirements.Count);
            foreach (var item in request.Requirements)
            {
                if (item.CompanionPlugin != request.PluginId || !CapabilityId.TryParse(item.CapabilityId.Value, out _) ||
                    string.IsNullOrWhiteSpace(item.ContractRange))
                    throw new ArgumentException("Invalid companion capability requirement", nameof(request));
                WriteText(writer, item.CapabilityId.Value, 128);
                WriteText(writer, item.ContractRange, 128);
            }
        }
        if (stream.Length > ProtocolHostAudioChannel.MaximumMessage)
            throw new ArgumentException("Companion request exceeds native Channel message limit", nameof(request));
        return stream.ToArray();
    }

    internal static byte[] EncodeDecision(ProtocolSessionBinding sessionBinding, ProtocolCompanionDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Binding != sessionBinding)
            throw new InvalidOperationException("Companion decision does not match the current Session binding");
        if (decision.RequestId == Guid.Empty || !Enum.IsDefined(decision.Phase))
            throw new ArgumentException("Invalid companion decision", nameof(decision));

        byte[] bytes = new byte[19];
        bytes[0] = WireVersion;
        bytes[1] = DecisionKind;
        decision.RequestId.TryWriteBytes(bytes.AsSpan(2, 16), bigEndian: true, out _);
        bytes[18] = checked((byte)(int)decision.Phase);
        return bytes;
    }

    internal static ProtocolCompanionEvent Decode(ProtocolSessionBinding sessionBinding, ReadOnlySpan<byte> payload)
    {
        if (payload.Length is < 19 or > ProtocolHostAudioChannel.MaximumMessage || payload[0] != WireVersion)
            throw new InvalidDataException("Invalid native companion frame header");

        byte kind = payload[1];
        ReadOnlySpan<byte> idSpan = payload.Slice(2, 16);
        if (idSpan.IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Empty native companion request ID");
        Guid requestId = new(idSpan, bigEndian: true);
        ReadOnlySpan<byte> cursor = payload[18..];

        if (kind == DecisionKind)
        {
            if (cursor.Length != 1) throw new InvalidDataException("Invalid native companion decision length");
            var phase = (PluginCompanionPhase)cursor[0];
            if (!Enum.IsDefined(phase)) throw new InvalidDataException("Unknown native companion phase");
            return new ProtocolCompanionDecision(sessionBinding, requestId, phase);
        }

        if (kind != RequestKind)
            throw new InvalidDataException("Unknown native companion event kind");

        string rawPluginId = ReadText(ref cursor, 128);
        if (!PluginId.TryParse(rawPluginId, out var pluginId))
            throw new InvalidDataException("Invalid native companion plugin ID");
        string rawSource = ReadText(ref cursor, 2048);
        if (string.IsNullOrWhiteSpace(rawSource) || rawSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid native companion source");

        if (cursor.IsEmpty) throw new InvalidDataException("Truncated native companion requirements");
        int count = cursor[0];
        cursor = cursor[1..];
        if (count is < 1 or > 32)
            throw new InvalidDataException("Invalid native companion requirement count");

        var requirements = new List<RemoteCapabilityRequirement>(count);
        for (int i = 0; i < count; i++)
        {
            string rawCapability = ReadText(ref cursor, 128);
            if (!CapabilityId.TryParse(rawCapability, out var capabilityId))
                throw new InvalidDataException("Invalid native companion capability ID");
            string contractRange = ReadText(ref cursor, 128);
            if (string.IsNullOrWhiteSpace(contractRange))
                throw new InvalidDataException("Invalid native companion contract range");
            requirements.Add(new(capabilityId, contractRange, pluginId));
        }

        if (!cursor.IsEmpty)
            throw new InvalidDataException("Trailing native companion bytes");

        return new ProtocolCompanionRequest(sessionBinding, requestId, pluginId, rawSource, requirements.AsReadOnly());
    }

    private static void WriteText(BinaryWriter writer, string value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            throw new ArgumentException("Invalid companion text field");
        byte[] bytes = StrictUtf8.GetBytes(value);
        if (bytes.Length is < 1 || bytes.Length > maxBytes)
            throw new ArgumentException("Companion text field exceeds limit");
        writer.Write(checked((ushort)bytes.Length));
        writer.Write(bytes);
    }

    private static string ReadText(ref ReadOnlySpan<byte> cursor, int maxBytes)
    {
        if (cursor.Length < 2) throw new InvalidDataException("Truncated native companion text length");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(cursor);
        if (length < 1 || length > maxBytes || cursor.Length - 2 < length)
            throw new InvalidDataException("Invalid native companion text length");
        string text;
        try { text = StrictUtf8.GetString(cursor.Slice(2, length)); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid UTF-8 in companion frame", error); }
        if (text.Any(char.IsControl))
            throw new InvalidDataException("Control character in native companion text");
        cursor = cursor[(2 + length)..];
        return text;
    }
}
