using System.Buffers.Binary;
using System.Text;
using MoDi.App.Contracts.Transports;

namespace MoDi.Protocol.Adapter;

/// <summary>Converts exact usage I/O receipts into ABI commands. Does not claim peer delivery.</summary>
internal sealed class ProtocolHostIo
{
    private const int Envelope = 32;
    private readonly byte[] _instance;
    private readonly uint _alias;
    private readonly ulong _generation;
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>> _send;
    private readonly Func<CancellationToken, Task> _release;
    private readonly object _releaseGate = new();
    private Task? _releaseTask;
    private long _next;

    internal ProtocolHostIo(ReadOnlySpan<byte> instance, uint alias, ulong generation,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>> send,
        Func<CancellationToken, Task> release)
    {
        if (instance.Length != 16 || alias == 0 || generation == 0)
            throw new ArgumentException("Invalid native usage");
        _instance = instance.ToArray();
        _alias = alias;
        _generation = generation;
        _send = send;
        _release = release;
    }

    internal bool Owns(ReadOnlySpan<byte> instance) => instance.SequenceEqual(_instance);

    internal byte[] Command(ushort opcode, ReadOnlySpan<byte> body)
    {
        var result = new byte[checked(Envelope + body.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(result, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2), opcode);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(4), checked((ulong)Interlocked.Increment(ref _next)));
        _instance.CopyTo(result, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), checked((uint)body.Length));
        body.CopyTo(result.AsSpan(Envelope));
        return result;
    }

    internal byte[] AddPath(ReadOnlySpan<byte> usage, Guid connection, TransportProviderDescriptor descriptor,
        ReadOnlySpan<byte> endpoint, ReadOnlySpan<byte> grant, ulong grantVersion, uint probeSeedBytes = 0)
    {
        var provider = Encoding.UTF8.GetBytes(descriptor.Id.Value);
        int recordBytes = Math.Min(descriptor.MaximumSendBytes, 65_575);
        if (usage.Length != 16 || usage.IndexOfAnyExcept((byte)0) < 0 || connection == Guid.Empty ||
            provider.Length is < 1 or > 128 || recordBytes < 296 || endpoint.Length is < 1 or > 4096 ||
            grant.Length != 16 || grant.IndexOfAnyExcept((byte)0) < 0 || grantVersion == 0)
            throw new ArgumentException("Invalid physical protocol usage");
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(usage);
        writer.Write(_generation);
        writer.Write(connection.ToByteArray(bigEndian: true));
        writer.Write((ushort)provider.Length);
        writer.Write(provider);
        writer.Write(descriptor.DeliveryMode == TransportDeliveryMode.Message ? (byte)0 : (byte)1);
        writer.Write(recordBytes);
        writer.Write((byte)3);
        writer.Write((ushort)endpoint.Length);
        writer.Write(endpoint);
        writer.Write(grant);
        writer.Write(grantVersion);
        writer.Write(probeSeedBytes);
        return Command(2, buffer.ToArray());
    }

    internal byte[] Receive(ReadOnlySpan<byte> record)
    {
        if (record.Length is < 40 or > 65_575) throw new ArgumentException("Invalid record size", nameof(record));
        byte[] body = new byte[16 + record.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, _alias);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(4), _generation);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), (uint)record.Length);
        record.CopyTo(body.AsSpan(16));
        return Command(1, body);
    }

    internal async Task<byte[]> CompleteAsync(byte[] output, CancellationToken token)
    {
        if (output.Length < Envelope + 20 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            !output.AsSpan(12, 16).SequenceEqual(_instance) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(28)) != output.Length - Envelope ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(40)) != _alias ||
            BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(44)) != _generation)
            throw new InvalidDataException("Native I/O output belongs to another usage");
        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(2));
        ulong operation = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(32));
        if (operation == 0) throw new InvalidDataException("Missing native I/O operation");
        if (opcode == 9 && output.Length == Envelope + 20)
        {
            Task release;
            lock (_releaseGate) release = _releaseTask ??= Task.Run(() => _release(CancellationToken.None));
            byte status = 0;
            try { await release.ConfigureAwait(false); }
            catch { status = 1; lock (_releaseGate) if (ReferenceEquals(_releaseTask, release)) _releaseTask = null; }
            byte[] cleanup = new byte[17];
            BinaryPrimitives.WriteUInt64LittleEndian(cleanup, operation);
            cleanup[8] = status;
            BinaryPrimitives.WriteUInt64LittleEndian(cleanup.AsSpan(9), _generation);
            return Command(16, cleanup);
        }
        if (opcode != 1 || output.Length <= Envelope + 24 ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(52)) != output.Length - Envelope - 24)
            throw new InvalidDataException("Invalid native transmit output");
        var payload = output.AsMemory(56);
        byte outcome;
        int accepted = 0;
        try
        {
            var receipt = await _send(payload, token).ConfigureAwait(false);
            if (receipt.BytesTransferred <= payload.Length) accepted = receipt.BytesTransferred;
            outcome = accepted == payload.Length ? (byte)0 : (byte)1;
        }
        catch (OperationCanceledException) { outcome = 2; }
        catch { outcome = 1; }
        byte[] body = new byte[21];
        BinaryPrimitives.WriteUInt64LittleEndian(body, operation);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(8), _generation);
        body[16] = outcome;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(17), checked((uint)accepted));
        return Command(11, body);
    }
}
