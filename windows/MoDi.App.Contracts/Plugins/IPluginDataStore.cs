namespace MoDi.App.Contracts.Plugins;

/// <summary>Persistent private plugin data, shared by that plugin's own instances. Keys are portable flat names;
/// ASCII names are case-insensitive and stored canonically. No filesystem paths/other owner IDs
/// are exposed. Leases obey the ordinary scoped service lifecycle.</summary>
public interface IPluginDataStore
{
    Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken);
    Task WriteAsync(string key, ReadOnlyMemory<byte> value, CancellationToken cancellationToken);
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}
public static class PluginDataLimits
{
    public const int MaximumValueBytes = 1048576;
    public const int MaximumStoredBytes = 8388608;
    public const int MaximumKeys = 128;
}
