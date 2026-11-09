using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugins.Audio.Business;

public sealed record AudioReceiveMetrics(BusinessInstanceRequest Request, int Route, long ReceivedPackets,
    long DecodedFrames, double Rms, float Volume, bool OutputReady, bool IsReceiving);
/// <summary>Native product profile, never an ordinary unscoped SDK service. UI receives only the borrowed
/// client backend's projection; it cannot use this port to address arbitrary business instances.</summary>
public interface IAudioReceiveHostControl : IHostControl
{
    AudioReceiveMetrics? GetMetrics(BusinessInstanceRequest request);
    void SetDefaultVolume(float value);
    void SetVolume(BusinessInstanceRequest request, float value);
}
