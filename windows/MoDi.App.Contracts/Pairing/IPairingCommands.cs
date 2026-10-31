namespace MoDi.App.Contracts;

/// <summary>Borrowed UI commands/state. Provider initialization and disposal remain with the host.</summary>
public interface IPairingCommands : IStateSource<PairingSnapshot>
{
    Task<OperationResult> RefreshQrAsync(CancellationToken cancellationToken);
    Task<OperationResult> ConnectAsync(string deviceId, CancellationToken cancellationToken);
}
