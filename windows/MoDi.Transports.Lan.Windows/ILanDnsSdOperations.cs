using System.Net;

namespace MoDi.Transports.Lan.Windows;

public sealed record LanDnsSdService(string Name, TimeSpan TimeToLive);
public sealed record LanDnsSdEndpoint(IPAddress Address, int Port);

/// <summary>Windows-only platform port. Browse/resolve are DNS metadata operations, never a business connection.</summary>
public interface ILanDnsSdOperations
{
    IAsyncDisposable Browse(Action<LanDnsSdService> found, Action<Exception> failed);
    Task<LanDnsSdEndpoint?> ResolveAsync(string name, CancellationToken cancellationToken = default);
}
