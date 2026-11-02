using MoDi.App.Contracts.Plugins;
using MoDi.Plugins.Audio.Business;
using MoDi.Plugins.Audio.Output;

namespace MoDi.Plugins.Audio.Windows;

/// <summary>Actual lazy per-business device usages; initialization opens no audio endpoint. No Session or transport control.</summary>
public sealed class WindowsAudioServicesPlugin(Func<IAudioOutputLease>? speaker = null, Func<IAudioOutputLease>? cable = null) : IPlugin, IServicePlugin
{
    private readonly Func<IAudioOutputLease> _speaker = speaker ?? (() => NativeAudioOutputFactory.Speaker(new()));
    private readonly Func<IAudioOutputLease> _cable = cable ?? (() => NativeAudioOutputFactory.Cable(new()));
    private int _created;
    public int CreatedUsages => Volatile.Read(ref _created);
    public static PluginManifest Declaration => new() {
        Id = PluginId.Parse("builtin.audio.platform"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.20",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(AudioReceiverPlugin.SpeakerOutput, "0.1.0"), new(AudioReceiverPlugin.CableOutput, "0.1.0")]
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask; // Host owns and joins all service binding scopes.
    public void RegisterServices(IServicePublisher publisher) {
        publisher.Publish<IAudioOutputFactory>(AudioReceiverPlugin.SpeakerOutput, context => new Factory(this, Require(context), _speaker));
        publisher.Publish<IAudioOutputFactory>(AudioReceiverPlugin.CableOutput, context => new Factory(this, Require(context), _cable));
    }
    private static IServiceBindingContext Require(IServiceConsumerContext context) => context is IServiceBindingContext { Business: not null } binding
        ? binding : throw new ServiceAccessException(PluginFailureCode.Unauthorized);
    private sealed class Factory(WindowsAudioServicesPlugin host, IServiceBindingContext context, Func<IAudioOutputLease> create) : IAudioOutputFactory {
        public Task<IAudioOutputLease> OpenAsync(CancellationToken token) => host.Create(context, create, token);
    }
    private Task<IAudioOutputLease> Create(IServiceBindingContext context, Func<IAudioOutputLease> create, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (context.Business == null) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var holder = new TaskCompletionSource<IAudioOutputLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Resources.Defer(async () => { var output = await holder.Task.ConfigureAwait(false); output?.Release(); });
        IAudioOutputLease? output = null;
        try { output = create(); Interlocked.Increment(ref _created); holder.TrySetResult(output); token.ThrowIfCancellationRequested(); return Task.FromResult(output); }
        catch { holder.TrySetResult(output); throw; }
    }
}
