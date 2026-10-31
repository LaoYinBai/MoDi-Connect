namespace MoDi.App.Contracts;

/// <summary>Borrowed settings port; does not grant audio-engine or device lifetime control.</summary>
public interface IAudioSettingsCommands : IStateSource<AudioSettingsSnapshot>
{
    Task<OperationResult> SetVolumeAsync(double volume, CancellationToken cancellationToken);
}
