namespace MoDi.App.Contracts.Channels;

/// <summary>A normalized per-channel, per-direction sequence from an approved protocol adapter.
/// Width is explicit; it grants no identity, Session authority or delivery acknowledgement.</summary>
public readonly record struct ChannelSequence
{
    private ChannelSequence(ulong value, int bitWidth) { Value = value; BitWidth = bitWidth; }
    public ulong Value { get; }
    public int BitWidth { get; }
    public static ChannelSequence From(ulong value, int bitWidth)
    {
        if (bitWidth is < 1 or > 64 || (bitWidth < 64 && value > (ulong.MaxValue >> (64 - bitWidth))))
            throw new ArgumentOutOfRangeException(nameof(bitWidth), "Sequence does not fit its declared space");
        return new(value, bitWidth);
    }
}

/// <summary>Owned immutable receive item. Missing sequence stays missing; nobody may invent one from arrival order.</summary>
public sealed class ChannelMessage
{
    public ChannelMessage(ReadOnlyMemory<byte> payload, ChannelSequence? sequence = null)
    {
        if (sequence.HasValue && sequence.Value.BitWidth is < 1 or > 64)
            throw new ArgumentException("An initialized sequence is required", nameof(sequence));
        Payload = payload.ToArray(); Sequence = sequence;
    }
    public ReadOnlyMemory<byte> Payload { get; }
    public ChannelSequence? Sequence { get; }
}

/// <summary>Optional structured view of the same bound usage, not a second stream or a wire encoding.
/// A lease has one receive consumer: choose raw or message view, never consume both.
/// Metadata requires the provider's actual negotiated capability; unsupported adapters must not grant this view.</summary>
public interface IChannelMessageLease : IChannelLease
{
    IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync(CancellationToken cancellationToken);
}
