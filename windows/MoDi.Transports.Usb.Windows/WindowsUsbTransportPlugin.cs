using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Usb.Windows;

/// <summary>Bundled-client platform root over the existing raw ADB service connector. Initialization
/// never starts a process or chooses a device; explicit confirmed target dispatch alone prepares ADB.</summary>
public sealed class WindowsUsbTransportPlugin : IPlugin, ITransport, ITransportConnector
{
    private readonly object _gate = new(); private readonly IUsbAdbRuntime _runtime; private readonly UsbTransportPlugin _transport;
    private readonly CancellationTokenSource _lifetime = new(); private readonly HashSet<TaskCompletionSource> _pending = [];
    private bool _initialized; private Task? _stop;
    public WindowsUsbTransportPlugin(string applicationRoot, string stateRoot) : this(new BundledAdbRuntime(applicationRoot, stateRoot), 5037, 41) { }
    internal WindowsUsbTransportPlugin(IUsbAdbRuntime runtime, int serverPort, int expectedServerVersion)
    { _runtime = runtime; _transport = new(serverPort, expectedServerVersion); }
    public TransportProviderDescriptor Descriptor => _transport.Descriptor;
    public async Task InitializeAsync(IPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); lock (_gate) { if (_initialized || _stop != null) throw new InvalidOperationException("USB root already initialized/stopped"); }
        context.Resources.Defer(() => new ValueTask(StopAsync()));
        await _transport.InitializeAsync(context, token).ConfigureAwait(false);
        lock (_gate) _initialized = true;
    }
    public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token)
    {
        _ = UsbAdbConnector.ValidateTarget(request); token.ThrowIfCancellationRequested();
        CancellationTokenSource linked; var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_initialized || _stop != null || _pending.Count >= 128) throw new InvalidOperationException("USB root unavailable");
            linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token); _pending.Add(completed);
        }
        using (linked)
        {
            ITransportConnection? wire = null;
            try
            {
                await _runtime.EnsureReadyAsync(linked.Token).ConfigureAwait(false); linked.Token.ThrowIfCancellationRequested();
                lock (_gate) if (_stop != null) throw new OperationCanceledException("USB root stopped before service admission");
                wire = await _transport.ConnectAsync(request, linked.Token).ConfigureAwait(false); linked.Token.ThrowIfCancellationRequested();
                lock (_gate) { if (_stop != null) throw new OperationCanceledException("USB root stopped before transfer"); }
                return wire;
            }
            catch (Exception opening)
            {
                if (wire != null) try { await wire.CloseAsync(default).ConfigureAwait(false); } catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
                throw;
            }
            finally { lock (_gate) _pending.Remove(completed); completed.TrySetResult(); }
        }
    }
    public Task ReleaseAsync(CancellationToken token)
    { var stop = StopAsync(); return token.CanBeCanceled ? stop.WaitAsync(token) : stop; }
    private Task StopAsync()
    {
        lock (_gate)
        {
        if (_stop != null) return _stop;
        // This is the owned, native runtime (not arbitrary plugin code): revoke process-launch admission
        // synchronously before queuing cleanup, so a delayed cleanup task cannot launch a new client.
        var runtime = _runtime.DisposeAsync().AsTask();
        return _stop = Task.Run(async () => {
            var errors = new List<Exception>();
            try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            var transport = _transport.ReleaseAsync(default);
            Task[] pending; lock (_gate) pending = _pending.Select(item => item.Task).ToArray();
            await Task.WhenAll(pending).ConfigureAwait(false);
            foreach (var operation in new[] { transport, runtime }) try { await operation.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 0) throw new AggregateException("Windows USB cleanup incomplete", errors);
            _lifetime.Dispose();
        });
        }
    }
}
