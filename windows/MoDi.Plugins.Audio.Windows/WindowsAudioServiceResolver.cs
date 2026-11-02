using MoDi.App.Contracts.Plugins;
using MoDi.Plugins.Audio.Business;
using MoDi.Plugins.Audio.Output;

namespace MoDi.Plugins.Audio.Windows;

/// <summary>Audio platform composition for ONE business scope. The host supplies an already authorized
/// channel resolver; this adapter never grants Session identity or opens a transport. Native clients
/// are lazy and registered with the supplied public ownership scope before they can be created.
/// It is not a replacement for the generic synchronous control-service registry.</summary>
public sealed class WindowsAudioServiceResolver : IServiceResolver
{
    private readonly IServiceResolver _approved;
    private readonly IResourceScope _resources;
    private readonly Func<NativeAudioOutputLease> _speaker, _cable;
    public WindowsAudioServiceResolver(IServiceResolver approved, IResourceScope resources,
        Func<NativeAudioOutputLease>? speaker = null, Func<NativeAudioOutputLease>? cable = null)
    {
        ArgumentNullException.ThrowIfNull(approved); ArgumentNullException.ThrowIfNull(resources);
        _approved = approved; _resources = resources;
        _speaker = speaker ?? (() => NativeAudioOutputFactory.Speaker(new()));
        _cable = cable ?? (() => NativeAudioOutputFactory.Cable(new()));
    }
    public async Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var factory = capability == AudioReceiverPlugin.SpeakerOutput ? _speaker : capability == AudioReceiverPlugin.CableOutput ? _cable : null;
        if (factory == null) return await _approved.AcquireAsync<T>(capability, cancellationToken).ConfigureAwait(false);
        if (typeof(T) != typeof(IAudioOutputLease) && typeof(T) != typeof(IAudioOutputFactory)) throw new InvalidOperationException("Audio output contract mismatch");
        var holder = new TaskCompletionSource<Usage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _resources.Defer(async () => { var usage = await holder.Task.ConfigureAwait(false); if (usage != null) await usage.DisposeAsync().ConfigureAwait(false); });
        Usage? result = null;
        try
        {
            result = new Usage(factory()); holder.TrySetResult(result);
            cancellationToken.ThrowIfCancellationRequested();
            return typeof(T) == typeof(IAudioOutputFactory) ? (IServiceLease<T>)(object)new FactoryUsage(result) : (IServiceLease<T>)(object)result;
        }
        catch (Exception error)
        {
            holder.TrySetResult(result);
            try { if (result != null) await result.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            throw;
        }
    }
    private sealed class FactoryUsage(Usage usage) : IServiceLease<IAudioOutputFactory>, IAudioOutputFactory {
        public IAudioOutputFactory Service => this;
        public Task<IAudioOutputLease> OpenAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.FromResult(usage.Service); }
        public ValueTask DisposeAsync() => usage.DisposeAsync();
    }
    private sealed class Usage(NativeAudioOutputLease output) : IServiceLease<IAudioOutputLease>
    {
        private readonly object _gate = new();
        private Task? _closing;
        public IAudioOutputLease Service { get { lock (_gate) { if (_closing != null) throw new ObjectDisposedException(nameof(Usage)); return output; } } }
        public ValueTask DisposeAsync()
        {
            lock (_gate) return new(_closing ??= Task.Run(output.Release));
        }
    }
}
