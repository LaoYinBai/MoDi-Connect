using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
namespace MoDi.App.Contracts.Transports;
/// <summary>Optional native role, invoked only for explicit local invitation/listener preparation.
/// May allocate provider-owned local resources; never connect/identify an unknown remote peer.
/// Returned endpoints are reachability, not authentication. The transport owns cleanup; callers cannot close it.</summary>
public interface ITransportPreparation : IHostControl
{
    Task<IReadOnlyList<TransportEndpoint>> PrepareLocalEndpointsAsync(CancellationToken cancellationToken);
}
