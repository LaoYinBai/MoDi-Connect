using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using System.Net;

namespace MoDi.Transports.Lan.Windows;

/// <summary>Windows composition only; portable LAN owns sockets and never depends on native DNS-SD.</summary>
public sealed class WindowsLanTransportPlugin : IPlugin, ITransport, ITransportDiscovery, ITransportConnector, ITransportListener
{
    private readonly LanTransportPlugin _transport;
    private readonly LanDnsSdDiscovery _discovery;
    private readonly object _gate = new();
    private Task? _stopping;
    private IOwnedWork? _nativeWork;
    private string? _discoveryFailure;
    private readonly (string Name, IPAddress Address, uint Interface)? _advertise;
    private WindowsLanAdvertisement? _advertisement;
    public WindowsLanTransportPlugin() : this(new LanTransportPlugin(), new(new WindowsDnsSdOperations())) { }
    public WindowsLanTransportPlugin(string listenAddress, int listenPort) : this(new LanTransportPlugin(listenAddress, listenPort), new(new WindowsDnsSdOperations())) { }
    public WindowsLanTransportPlugin(string listenAddress, int listenPort, string serviceName, IPAddress advertiseAddress, uint interfaceIndex)
        : this(new LanTransportPlugin(listenAddress, listenPort), new(new WindowsDnsSdOperations(interfaceIndex)))
    {
        if (listenAddress != "0.0.0.0" && listenAddress != advertiseAddress.ToString()) throw new ArgumentException("Advertisement must use the bound listener address");
        _advertise = (serviceName, advertiseAddress, interfaceIndex);
    }
    internal WindowsLanTransportPlugin(LanTransportPlugin transport, LanDnsSdDiscovery discovery) { _transport = transport; _discovery = discovery; }
    public TransportProviderDescriptor Descriptor => _transport.Descriptor;
    public int? ListeningPort => _transport.ListeningPort;
    public LanDnsSdState DiscoveryState => _discovery.State;
    public string? DiscoveryFailure { get { lock (_gate) return _discoveryFailure; } }
    public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Resources.Defer(() => new ValueTask(Stop()));
        await _transport.InitializeAsync(context, cancellationToken).ConfigureAwait(false);
        _nativeWork = context.Resources.Run(async token => {
            try
            {
                await _discovery.StartAsync(token).ConfigureAwait(false);
                if (_advertise is { } advertise)
                {
                    WindowsLanAdvertisement owned;
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (_stopping != null) throw new OperationCanceledException("LAN provider stopping");
                        owned = _advertisement = new(advertise.Name, advertise.Address, ListeningPort!.Value, advertise.Interface);
                    }
                    await owned.StartAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { lock (_gate) _discoveryFailure = error.GetType().Name; }
        });
    }
    public Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken) =>
        _transport.ConnectAsync(request, cancellationToken); // Explicit endpoint is independent of DNS-SD readiness.
    public async Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var work = _nativeWork ?? throw new InvalidOperationException("LAN provider is not initialized");
        await work.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (DiscoveryState != LanDnsSdState.Active) throw new InvalidOperationException("LAN discovery is unavailable: " + DiscoveryFailure);
        return await _discovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
    }
    public IAsyncEnumerable<ITransportConnection> AcceptAsync(CancellationToken cancellationToken) => _transport.AcceptAsync(cancellationToken);
    public Task ReleaseAsync(CancellationToken cancellationToken)
    { var operation = Stop(); return cancellationToken.CanBeCanceled ? operation.WaitAsync(cancellationToken) : operation; }
    private Task Stop()
    {
        lock (_gate) return _stopping ??= Task.Run(async () =>
        {
            var native = _nativeWork; native?.RequestCancel();
            var discovery = _discovery.DisposeAsync().AsTask();
            var transport = _transport.ReleaseAsync(CancellationToken.None);
            WindowsLanAdvertisement? owned; lock (_gate) owned = _advertisement;
            var advertisement = owned?.DisposeAsync().AsTask() ?? Task.CompletedTask;
            var errors = new List<Exception>();
            foreach (var operation in new[] { discovery, transport, advertisement }) try { await operation.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            if (native != null) try { await native.Completion.ConfigureAwait(false); } catch (OperationCanceledException) when (native.Completion.IsCanceled) { } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Windows LAN cleanup did not converge", errors);
        });
    }
}
