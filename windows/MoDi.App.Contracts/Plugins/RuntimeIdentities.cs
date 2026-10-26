namespace MoDi.App.Contracts.Plugins;

// Correlation identities only, not security capabilities or permission grants.
public readonly record struct PluginInstanceId(Guid Value)
{
    public static PluginInstanceId New() => new(Guid.NewGuid());
}
public readonly record struct BusinessInstanceId(Guid Value)
{
    public static BusinessInstanceId New() => new(Guid.NewGuid());
}
public readonly record struct ConnectionId(Guid Value)
{
    public static ConnectionId New() => new(Guid.NewGuid());
}

public readonly record struct ExecutionGeneration
{
    private ExecutionGeneration(long value) => Value = value;
    public long Value { get; }
    public static ExecutionGeneration From(long value) => value > 0
        ? new(value) : throw new ArgumentOutOfRangeException(nameof(value));
    public ExecutionGeneration Next() => From(checked(Value + 1));
}
