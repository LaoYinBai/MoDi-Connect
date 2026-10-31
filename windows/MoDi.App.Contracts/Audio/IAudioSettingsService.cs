namespace MoDi.App.Contracts;

public interface IAudioSettingsService : IAudioSettingsCommands, IDisposable
{
    new Task<OperationResult> SetVolumeAsync(double volume, CancellationToken cancellationToken);
}
