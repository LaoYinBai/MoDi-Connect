namespace MoDi.Sessions;

/// <summary>Core owner-scoped bounded retention. Discovery/UI observers cannot evict a finished episode to reset its budget.
/// Dispose with the owning session; new user intent uses a new authorized generation, never a discovery event.</summary>
public sealed class RecoveryRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<RecoveryTarget, RecoveryOperation> _episodes = [];
    private Task? _closing;
    public RecoveryOperation GetOrCreate(RecoveryTarget target, Func<RecoveryTarget, RecoveryOperation> create)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(create);
        lock (_gate)
        {
            if (_closing != null) throw new InvalidOperationException("Recovery owner stopped");
            if (_episodes.TryGetValue(target, out var current)) return current;
            if (_episodes.Count >= 128) throw new InvalidOperationException("Recovery episode budget exceeded");
            var operation = create(target);
            if (operation.Target != target) throw new InvalidOperationException("Recovery factory returned another scope");
            _episodes.Add(target, operation); return operation;
        }
    }
    public Task CloseAsync()
    {
        lock (_gate)
        {
            var episodes = _episodes.Values.ToArray();
            return _closing ??= Task.Run(async () =>
            {
                var operations = episodes.Select(item => item.StopAsync()).ToArray(); var failures = new List<Exception>();
                foreach (var operation in operations) try { await operation.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                if (failures.Count != 0) throw new AggregateException("Recovery owner cleanup incomplete", failures);
            });
        }
    }
}
