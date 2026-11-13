using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolRecordReaderTests
{
    [Fact]
    public async Task Byte_stream_reassembles_split_and_coalesced_records_under_one_reader()
    {
        var first = Record(3, 7);
        var second = Record(5, 9);
        int reads = 0;
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Source()
        {
            reads++;
            await Task.Yield();
            yield return first.AsMemory(0, 1);
            yield return first[1..].Concat(second[..2]).ToArray();
            yield return second.AsMemory(2);
        }

        var reader = new ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, Inspect);
        var actual = new List<byte[]>();
        await foreach (var record in reader.ReadAsync(Source(), default)) actual.Add(record);
        Assert.Collection(actual, record => Assert.Equal(first, record), record => Assert.Equal(second, record));
        Assert.Equal(1, reads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(reader, first));
    }

    [Fact]
    public async Task Invalid_datagram_and_oversized_or_truncated_stream_do_not_yield_partial_records()
    {
        var datagram = new ProtocolRecordReader(TransportDeliveryMode.Message, 8, Inspect);
        var stream = new ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, Inspect);
        Assert.Empty(await Collect(datagram, Record(3, 7).Concat(Record(3, 8)).ToArray()));
        await Assert.ThrowsAsync<InvalidDataException>(() => Collect(stream, [9]));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            Collect(new ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, Inspect), [5, 2]));
    }

    private static async Task<List<byte[]>> Collect(ProtocolRecordReader reader, byte[] bytes)
    {
        static async IAsyncEnumerable<ReadOnlyMemory<byte>> Once(byte[] data)
        {
            await Task.Yield();
            yield return data;
        }
        var result = new List<byte[]>();
        await foreach (var record in reader.ReadAsync(Once(bytes), default)) result.Add(record);
        return result;
    }

    private static byte[] Record(int bytes, byte value)
        => [(byte)bytes, .. Enumerable.Repeat(value, bytes - 1)];

    // Deliberately not the wire format: the reader must use the protocol binary's inspector
    // when composed, and must not infer framing from LAN, P2P or any other provider name.
    private static ProtocolRecordHint Inspect(ReadOnlyMemory<byte> memory, bool stream)
    {
        if (memory.IsEmpty) return new(ProtocolRecordStatus.NeedMore, 0);
        int length = memory.Span[0];
        if (stream && memory.Length < length) return new(ProtocolRecordStatus.NeedMore, length);
        if (stream ? memory.Length >= length : memory.Length == length)
            return new(ProtocolRecordStatus.Complete, length);
        return new(ProtocolRecordStatus.Invalid, 0);
    }
}
