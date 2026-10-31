namespace MoDi.App.Contracts;

public interface IPairingService : IPairingCommands, IDisposable
{
    new Task<OperationResult> RefreshQrAsync(CancellationToken cancellationToken);
    new Task<OperationResult> ConnectAsync(string deviceId, CancellationToken cancellationToken);
}
