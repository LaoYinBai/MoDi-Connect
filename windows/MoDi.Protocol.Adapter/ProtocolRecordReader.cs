using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Transports;

[assembly: InternalsVisibleTo("MoDi.Protocol.Adapter.Tests")]

namespace MoDi.Protocol.Adapter;

internal enum ProtocolRecordStatus { Invalid, NeedMore, Complete }
internal readonly record struct ProtocolRecordHint(ProtocolRecordStatus Status, int Bytes);

/// <summary>Owned by a physical reader. Only the selected protocol binary interprets record bytes.</summary>
internal sealed class ProtocolRecordReader
{
    private readonly TransportDeliveryMode _mode;
    private readonly int _limit;
    private readonly Func<ReadOnlyMemory<byte>, bool, ProtocolRecordHint> _inspect;
    private int _started;

    internal ProtocolRecordReader(TransportDeliveryMode mode, int limit,
        Func<ReadOnlyMemory<byte>, bool, ProtocolRecordHint> inspect)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentNullException.ThrowIfNull(inspect);
        _mode = mode;
        _limit = limit;
        _inspect = inspect;
    }

    internal async IAsyncEnumerable<byte[]> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source,
        [EnumeratorCancellation] CancellationToken token)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("Physical protocol reader already started");
        if (_mode == TransportDeliveryMode.Message)
        {
            await foreach (var datagram in source.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (!datagram.IsEmpty && datagram.Length <= _limit &&
                    _inspect(datagram, false) == new ProtocolRecordHint(ProtocolRecordStatus.Complete, datagram.Length))
                    yield return datagram.ToArray();
            }
            yield break;
        }

        var pending = new byte[_limit];
        var used = 0;
        await foreach (var input in source.WithCancellation(token).ConfigureAwait(false))
        {
            int offset = 0;
            while (offset < input.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(_limit - used, input.Length - offset);
                input.Slice(offset, count).CopyTo(pending.AsMemory(used));
                offset += count;
                used += count;
                while (used != 0)
                {
                    var hint = _inspect(pending.AsMemory(0, used), true);
                    if (hint.Status == ProtocolRecordStatus.NeedMore && used < _limit &&
                        (hint.Bytes == 0 || (hint.Bytes > used && hint.Bytes <= _limit)))
                        break;
                    if (hint.Status != ProtocolRecordStatus.Complete || hint.Bytes <= 0 || hint.Bytes > used)
                        throw new InvalidDataException("Invalid or oversized protocol stream record");
                    byte[] record = pending.AsSpan(0, hint.Bytes).ToArray();
                    used -= hint.Bytes;
                    pending.AsSpan(hint.Bytes, used).CopyTo(pending);
                    yield return record;
                }
            }
        }
        if (used != 0) throw new EndOfStreamException("Incomplete protocol record at end of stream");
    }

    /// <summary>Established routes only. A provisional attempt needs an explicit local grant.</summary>
    internal async IAsyncEnumerable<(T Target, byte[] Record)> RouteAsync<T>(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source,
        ProtocolRecordRoutes<T> routes,
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> context,
        [EnumeratorCancellation] CancellationToken token) where T : class
    {
        await foreach (var record in ReadAsync(source, token).ConfigureAwait(false))
        {
            if (routes.Find(context(record).Span) is { } owner)
                yield return (owner, record);
        }
    }
}
