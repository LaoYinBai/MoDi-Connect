using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugins.Audio.Business;

/// <summary>Built-in receiving implementation. Loading creates no channel/device; product composition owns protection policy.</summary>
public sealed class AudioReceiverPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability
{
    private readonly object _gate = new();
    private readonly HashSet<AudioReceiveInstance> _instances = [];
    private bool _initialized, _releasing;
    public static CapabilityId ChannelFactory => CapabilityId.Parse("channel.factory");
    public static CapabilityId ReceiveCapability => CapabilityId.Parse("business.audio.receive");
    public ProvidedService GetContract() => new(ReceiveCapability, "0.1.0");
    public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IBusinessCapability>(ReceiveCapability, _ => this);
    public static CapabilityId SpeakerOutput => CapabilityId.Parse("audio.output.speaker");
    public static CapabilityId CableOutput => CapabilityId.Parse("audio.output.virtual-microphone");
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("builtin.business.audio"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.20",
        Deployment = PluginDeployment.Coordinated, Roles = [PluginRole.Business],
        ProvidedCapabilities = [ReceiveCapability], ProvidedServices = [new(ReceiveCapability, "0.1.0")],
        ServiceDependencies = [new(ChannelFactory, "^0.1.0"), new(SpeakerOutput, "^0.1.0"), new(CableOutput, "^0.1.0")],
        RemoteRequirements = [new(CapabilityId.Parse("business.audio.send"), "^0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_initialized || _releasing) throw new InvalidOperationException("Audio root cannot be reinitialized");
            context.Resources.Defer(() => new ValueTask(ReleaseAsync(CancellationToken.None))); _initialized = true;
        }
        return Task.CompletedTask;
    }
    public IBusinessInstance CreateInstance(IBusinessContext context)
    {
        lock (_gate)
        {
            if (!_initialized || _releasing) throw new InvalidOperationException("Audio root is unavailable");
            if (context.Request.Scope is not BusinessScope.PeerScope) throw new ArgumentException("Receiving audio requires an explicit peer scope");
            var instance = new AudioReceiveInstance(context, child => { lock (_gate) _instances.Remove(child); });
            context.Resources.Defer(() => new ValueTask(instance.StopAsync(CancellationToken.None))); _instances.Add(instance);
            return instance;
        }
    }
    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        AudioReceiveInstance[] children;
        lock (_gate) { _releasing = true; children = _instances.ToArray(); }
        var failures = new List<Exception>();
        foreach (var child in children) { try { await child.StopAsync(cancellationToken).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); } }
        if (failures.Count > 0) throw new AggregateException(failures);
        lock (_gate) _initialized = false;
    }
}
