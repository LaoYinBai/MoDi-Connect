using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MoDi.Plugins.Audio.Windows;

/// <summary>The existing Windows default-speaker and CABLE selection policy. Device access is deferred to Prepare.</summary>
public static class NativeAudioOutputFactory
{
    public static NativeAudioOutputLease Speaker(WindowsAudioRenderSettings settings, Action<string>? diagnostic = null) =>
        new(settings, config => new WaveOutEvent { DesiredLatency = config.WaveOutLatency }, diagnostic);

    public static NativeAudioOutputLease Cable(WindowsAudioRenderSettings settings, Action<string>? diagnostic = null) =>
        new(settings, config =>
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var selected = devices.FirstOrDefault(device => device.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                ?? devices.FirstOrDefault(device => device.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase)
                    || device.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
                    || device.FriendlyName.Contains("Virtual Cable", StringComparison.OrdinalIgnoreCase));
            if (selected == null) { diagnostic?.Invoke("CABLE Input device not found"); return null; }
            return new WasapiOut(selected, AudioClientShareMode.Shared, true, config.WasapiLatency);
        }, diagnostic);
}
