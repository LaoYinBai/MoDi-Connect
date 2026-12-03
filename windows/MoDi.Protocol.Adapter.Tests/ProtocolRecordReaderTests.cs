using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolRecordReaderTests
{
    [Fact]
    public async Task Sign_requests_cannot_select_another_local_key_or_resurrect_after_deadline()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        int calls = 0;
        var io = new ProtocolHostIo(instance, 1, 1, (_, _) => throw new InvalidOperationException(),
            _ => Task.CompletedTask);
        var signing = new ProtocolHostSignature(io, instance, "active-key"u8,
            (input, _) => { calls++; Assert.Equal("exact"u8.ToArray(), input.ToArray()); return Task.FromResult(new byte[64]); });
        byte[] Request(byte[] key, ushort purpose, ulong deadline)
        {
            using var buffer = new MemoryStream();
            using var body = new BinaryWriter(buffer);
            body.Write(7UL);
            body.Write(purpose);
            body.Write((ushort)key.Length);
            body.Write(key);
            body.Write(deadline);
            body.Write((ushort)5);
            body.Write("exact"u8);
            return io.Command(2, buffer.ToArray());
        }
        var unknown = await signing.CompleteAsync(Request("other-key"u8.ToArray(), 1, 20), () => 1, default);
        Assert.Equal(1, unknown[40]);
        var expired = await signing.CompleteAsync(Request("active-key"u8.ToArray(), 1, 20), () => 20, default);
        Assert.Equal(3, expired[40]);
        var wrongPurpose = await signing.CompleteAsync(Request("active-key"u8.ToArray(), 2, 20), () => 1, default);
        Assert.Equal(1, wrongPurpose[40]);
        Assert.Equal(0, calls);
        ulong now = 1;
        var result = await signing.CompleteAsync(Request("active-key"u8.ToArray(), 1, 20), () => now++ == 1 ? 1UL : 21UL, default);
        Assert.Equal(1, calls);
        Assert.Equal(3, result[40]);
        Assert.Equal(0, BitConverter.ToUInt16(result.AsSpan(result.Length - 2)));
    }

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
    public async Task Provisional_reader_hands_off_buffered_bytes_after_its_source_is_disposed()
    {
        var proof = Record(3, 7);
        var next = Record(5, 9);
        var final = Record(7, 11);
        byte[] chunk = [.. proof, .. next, .. final[..2]];
        var reader = new ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, Inspect);
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Provisional()
        {
            await Task.Yield();
            try { yield return chunk; }
            finally { Array.Fill(chunk, (byte)0); }
        }
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Established()
        {
            await Task.Yield();
            yield return final.AsMemory(2);
        }

        await foreach (var record in reader.ReadAsync(Provisional(), default, endsConnection: false))
        {
            Assert.Equal(proof, record);
            break;
        }

        var records = new List<byte[]>();
        await foreach (var record in reader.ReadAsync(Established(), default)) records.Add(record);
        Assert.Collection(records, record => Assert.Equal(next, record), record => Assert.Equal(final, record));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(reader, proof));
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
