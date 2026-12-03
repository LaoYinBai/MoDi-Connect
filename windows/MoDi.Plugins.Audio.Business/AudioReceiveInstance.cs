using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugins.Audio.Output;
using MoDi.Plugins.Audio.Pipeline;

namespace MoDi.Plugins.Audio.Business;

internal sealed class AudioReceiveInstance : IBusinessInstance
{
    private readonly IBusinessContext _context;
    private readonly Action<AudioReceiveInstance> _stopped;
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly object _gate = new();
    private IServiceLease<IChannelFactory>? _factory;
    private IChannelMessageLease? _channel;
    private IServiceLease<IAudioOutputFactory>? _speakerFactory, _cableFactory;
    private IAudioOutputLease? _speaker, _cable;
    private bool _ownsChannel;
    private AudioPlaybackPipeline? _pipeline;
    private IOwnedWork? _receiving, _monitor, _properties;
    private Task? _stopping;
    private BusinessInstanceSnapshot _snapshot;
    private float _volume = 1f; private int _route; private long _receivedPackets;
    private AudioRouter? _router;
    internal AudioReceiveMetrics Metrics { get { lock (_gate) return new(_context.Request, _route, Interlocked.Read(ref _receivedPackets), _pipeline?.DecodedFrames ?? 0, _pipeline?.Rms ?? 0, _volume, _router?.IsCurrentOutputReady == true, _pipeline?.HasRecentAudio == true); } }
    internal void SetVolume(float value) { lock (_gate) { _volume = value; if (_pipeline != null) _pipeline.Volume = value; } }
    public AudioReceiveInstance(IBusinessContext context, Action<AudioReceiveInstance> stopped)
    {
        _context = context; _stopped = stopped;
        var request = context.Request; _snapshot = new(request.Id, request.Scope, request.Generation, BusinessInstanceState.Created);
    }
    public BusinessInstanceSnapshot Snapshot => Volatile.Read(ref _snapshot);
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Snapshot.State != BusinessInstanceState.Created) throw new InvalidOperationException("Fresh audio instance required");
            _snapshot = Snapshot with { State = BusinessInstanceState.Starting };
            _factory = await _context.Services.AcquireAsync<IChannelFactory>(AudioReceiverPlugin.ChannelFactory, cancellationToken).ConfigureAwait(false);
            var channel = await _factory.Service.OpenMessagesAsync(MoDi.App.Contracts.Connectivity.ChannelId.Parse("audio/primary"), AudioReceiverPlugin.ReceiveCapability, ChannelFlowDirection.ReceiveOnly, cancellationToken).ConfigureAwait(false);
            _channel = channel;
            if (channel.OwnerId != _context.Request.Id || channel.Generation != _context.Request.Generation)
                throw new InvalidOperationException("Audio channel owner or generation mismatch");
            _ownsChannel = true;
            var route = 0;
            await foreach (var properties in channel.WatchPeerPropertiesAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false)) {
                var value = properties.Values.SingleOrDefault(item => item.Name == "audio.route")?.Value;
                if (value == null) continue;
                route = value switch { "1" => 1, "2" => 2, "3" => 3, "4" => 4, _ => throw new InvalidDataException("Unsupported audio route") };
                break;
            }
            if (route == 0) throw new EndOfStreamException("Audio route was not supplied");
            _speakerFactory = await _context.Services.AcquireAsync<IAudioOutputFactory>(AudioReceiverPlugin.SpeakerOutput, cancellationToken).ConfigureAwait(false);
            _speaker = await _speakerFactory.Service.OpenAsync(cancellationToken).ConfigureAwait(false);
            _cableFactory = await _context.Services.AcquireAsync<IAudioOutputFactory>(AudioReceiverPlugin.CableOutput, cancellationToken).ConfigureAwait(false);
            _cable = await _cableFactory.Service.OpenAsync(cancellationToken).ConfigureAwait(false);
            var router = new AudioRouter(_speaker, _cable);
            lock (_gate) { _router = router; _route = route; }
            var mode = route switch { 1 => AudioRouter.RouteMode.SpeakerOnly, 2 => AudioRouter.RouteMode.MicOnly, 3 => AudioRouter.RouteMode.Both, 4 => AudioRouter.RouteMode.MicOnlySys, _ => throw new InvalidDataException() };
            if (!router.SetMode(mode) || !router.IsCurrentOutputReady) {
                await channel.UpdateLocalPropertiesAsync(new([new("audio.route-error", "output-unavailable")]), cancellationToken).ConfigureAwait(false);
                throw new IOException("Audio output unavailable for selected route");
            }
            var pipeline = new AudioPlaybackPipeline(router, new()); lock (_gate) { pipeline.Volume = _volume; _pipeline = pipeline; }
            var generation = pipeline.Start();
            _receiving = _context.Resources.Run(async token =>
            {
                await foreach (var message in channel.ReceiveMessagesAsync(token).WithCancellation(token).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref _receivedPackets);
                    if (message.Sequence is not { BitWidth: 32 or 64 } sequence)
                        throw new NotSupportedException("Audio requires approved channel sequence metadata");
                    pipeline.Accept(generation, unchecked((uint)sequence.Value), message.Payload);
                }
                throw new EndOfStreamException("Audio channel ended");
            });
            _monitor = _context.Resources.Run(token => pipeline.Completion.WaitAsync(token));
            _properties = _context.Resources.Run(async token => {
                await foreach (var properties in channel.WatchPeerPropertiesAsync(token).WithCancellation(token).ConfigureAwait(false))
                    if (properties.Values.SingleOrDefault(item => item.Name == "audio.route")?.Value != route.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new InvalidDataException("Audio route changed; Stop then Start required");
                throw new EndOfStreamException("Audio route control ended");
            });
            await channel.UpdateLocalPropertiesAsync(new([new("audio.route-ack", route.ToString(System.Globalization.CultureInfo.InvariantCulture))]), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _snapshot = Snapshot with { State = BusinessInstanceState.Running };
        }
        catch { _snapshot = Snapshot with { State = BusinessInstanceState.StartFailed }; throw; }
        finally { _lifecycle.Release(); }
    }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Task cleanup;
        lock (_gate) cleanup = _stopping ??= Task.Run(CleanupAsync);
        return cancellationToken.CanBeCanceled ? cleanup.WaitAsync(cancellationToken) : cleanup;
    }
    private async Task CleanupAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            _snapshot = Snapshot with { State = BusinessInstanceState.Stopping };
            var errors = new List<Exception>();
            foreach (var task in new[] { _receiving, _monitor, _properties }) { try { task?.RequestCancel(); } catch (Exception error) { errors.Add(error); } }
            if (_pipeline != null) { try { await _pipeline.StopAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); } }
            if (_ownsChannel && _channel != null) { try { await _channel.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); } }
            foreach (var task in new[] { _receiving, _monitor, _properties })
            {
                if (task == null) continue;
                try { await task.Completion.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception error) { _snapshot = Snapshot with { Failure = new(PluginFailureCode.InternalFailure, error.GetType().Name) }; }
            }
            if (_pipeline != null) { try { _pipeline.Dispose(); } catch (Exception error) { errors.Add(error); } }
            foreach (var lease in new[] { _speaker, _cable })
            {
                if (lease == null) continue;
                try { lease.Release(); } catch (Exception error) { errors.Add(error); }
            }
            foreach (var factory in new[] { _speakerFactory, _cableFactory }) { if (factory == null) continue; try { await factory.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); } }
            if (_factory != null) { try { await _factory.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); } }
            if (errors.Count > 0)
            {
                _snapshot = Snapshot with { State = BusinessInstanceState.StopFailed, Failure = new(PluginFailureCode.CleanupIncomplete, "Audio usage cleanup incomplete") };
                throw new AggregateException(errors);
            }
            _snapshot = Snapshot with { State = BusinessInstanceState.Stopped }; _stopped(this);
        }
        finally { _lifecycle.Release(); }
    }
}
