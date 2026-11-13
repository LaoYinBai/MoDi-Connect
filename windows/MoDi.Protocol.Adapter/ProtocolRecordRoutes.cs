using System.Buffers.Binary;

namespace MoDi.Protocol.Adapter;

/// <summary>Local routing hints for one physical connection. Native still authenticates each record.</summary>
internal sealed class ProtocolRecordRoutes<T> where T : class
{
    internal readonly record struct Context(ulong First, ulong Second)
    {
        internal static Context Parse(ReadOnlySpan<byte> alias)
        {
            if (alias.Length != 16) throw new ArgumentException("Expected a 16-byte context", nameof(alias));
            var value = new Context(BinaryPrimitives.ReadUInt64LittleEndian(alias),
                BinaryPrimitives.ReadUInt64LittleEndian(alias[8..]));
            if (value == default) throw new ArgumentException("Empty context", nameof(alias));
            return value;
        }
    }

    internal sealed class Route(Context context, T owner)
    {
        internal Context Context { get; } = context;
        internal T Owner { get; } = owner;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Context, Route> _routes = new();
    private readonly int _capacity;

    internal ProtocolRecordRoutes(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    internal Route Register(ReadOnlySpan<byte> alias, T owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var route = new Route(Context.Parse(alias), owner);
        lock (_gate)
        {
            if (_routes.Count >= _capacity || !_routes.TryAdd(route.Context, route))
                throw new InvalidOperationException("Protocol route unavailable");
        }
        return route;
    }

    internal T? Find(ReadOnlySpan<byte> alias)
    {
        var key = Context.Parse(alias);
        lock (_gate) return _routes.TryGetValue(key, out var route) ? route.Owner : null;
    }

    internal bool Remove(Route route)
    {
        ArgumentNullException.ThrowIfNull(route);
        lock (_gate)
            return _routes.TryGetValue(route.Context, out var current) &&
                ReferenceEquals(current, route) && _routes.Remove(route.Context);
    }
}
