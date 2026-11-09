using MoDi.App.Contracts.Connectivity;
namespace MoDi.App.Contracts.Plugins;

/// <summary>Selected trusted UI control, never an ordinary plugin service. Host creates ownership IDs.
/// SessionId is optional for local business; a peer business requires an actual authenticated Session.
/// Cancelled waits do not abandon accepted work. Stop is final for this request and awaits cleanup.</summary>
public interface IBusinessInstanceCommands : IHostControl
{
    IReadOnlyList<BusinessInstanceSnapshot> GetSnapshots();
    Task<BusinessInstanceRequest> PrepareAsync(PluginId plugin, SessionId? session, CancellationToken cancellationToken);
    Task<BusinessInstanceSnapshot> StartAsync(BusinessInstanceRequest request, CancellationToken cancellationToken);
    Task<BusinessInstanceSnapshot> StopAsync(BusinessInstanceRequest request, CancellationToken cancellationToken);
}
