namespace MoDi.App.Contracts.Peers;

/// <summary>Records caller-scoped intent only. Never grants trust or network authorization or connects.
/// Its confirmation set is released with this service lease; clearing it does not close a Session.</summary>
public interface IPeerTargetCommands
{
    Guid ConfirmTarget(Guid observationId);
    void ClearTarget(Guid confirmationId);
}
