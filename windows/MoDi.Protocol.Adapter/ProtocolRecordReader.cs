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
    private int _reader;
    private bool _ended;
    private byte[]? _pending;
    private int _used;
    private ReadOnlyMemory<byte> _remaining;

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

    /// <summary>A provisional source can end at admission. Resume with the same reader after its source has drained.</summary>
    internal async IAsyncEnumerable<byte[]> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source,
        [EnumeratorCancellation] CancellationToken token, bool endsConnection = true)
    {
        if (Interlocked.CompareExchange(ref _reader, 1, 0) != 0)
            throw new InvalidOperationException("Physical protocol reader already started");
        try
        {
            if (_ended) throw new InvalidOperationException("Physical protocol reader already ended");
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

            _pending ??= new byte[_limit];
            foreach (var record in ReadBuffered(token)) yield return record;
            await foreach (var input in source.WithCancellation(token).ConfigureAwait(false))
            {
                // A provisional read may return while this borrowed transport item still has unread bytes.
                _remaining = endsConnection ? input : input.ToArray();
                foreach (var record in ReadBuffered(token)) yield return record;
            }
            if (endsConnection && _used != 0)
                throw new EndOfStreamException("Incomplete protocol record at end of stream");
        }
        finally
        {
            if (endsConnection || _ended)
            {
                _ended = true;
                _pending = null;
                _remaining = default;
            }
            Volatile.Write(ref _reader, 0);
        }
    }

    private IEnumerable<byte[]> ReadBuffered(CancellationToken token)
    {
        var pending = _pending!;
        while (_used != 0 || !_remaining.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(_limit - _used, _remaining.Length);
            _remaining[..count].CopyTo(pending.AsMemory(_used));
            _remaining = count == _remaining.Length ? default : _remaining[count..];
            _used += count;

            var hint = _inspect(pending.AsMemory(0, _used), true);
            if (hint.Status == ProtocolRecordStatus.NeedMore && _used < _limit &&
                (hint.Bytes == 0 || (hint.Bytes > _used && hint.Bytes <= _limit)))
                break;
            if (hint.Status != ProtocolRecordStatus.Complete || hint.Bytes <= 0 || hint.Bytes > _used)
            {
                _ended = true;
                throw new InvalidDataException("Invalid or oversized protocol stream record");
            }
            byte[] record = pending.AsSpan(0, hint.Bytes).ToArray();
            _used -= hint.Bytes;
            pending.AsSpan(hint.Bytes, _used).CopyTo(pending);
            yield return record;
        }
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
