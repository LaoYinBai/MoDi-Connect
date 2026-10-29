using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Lan.Windows;

/// <summary>Windows composition only; portable LAN owns sockets and never depends on native DNS-SD.</summary>
public sealed class WindowsLanTransportPlugin : IPlugin, ITransport, ITransportDiscovery, ITransportConnector, ITransportListener
{
    private readonly LanTransportPlugin _transport;
    private readonly LanDnsSdDiscovery _discovery;
    private readonly object _gate = new();
    private Task? _stopping;
    public WindowsLanTransportPlugin() : this(new LanTransportPlugin(), new(new WindowsDnsSdOperations())) { }
    public WindowsLanTransportPlugin(string listenAddress, int listenPort) : this(new LanTransportPlugin(listenAddress, listenPort), new(new WindowsDnsSdOperations())) { }
    internal WindowsLanTransportPlugin(LanTransportPlugin transport, LanDnsSdDiscovery discovery) { _transport = transport; _discovery = discovery; }
    public TransportProviderDescriptor Descriptor => _transport.Descriptor;
    public int? ListeningPort => _transport.ListeningPort;
    public LanDnsSdState DiscoveryState => _discovery.State;
    public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Resources.Defer(() => new ValueTask(Stop()));
        await _transport.InitializeAsync(context, cancellationToken).ConfigureAwait(false);
        await _discovery.StartAsync(cancellationToken).ConfigureAwait(false);
    }
    public Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        if (DiscoveryState != LanDnsSdState.Active) throw new InvalidOperationException("LAN provider is not active");
        return _transport.ConnectAsync(request, cancellationToken);
    }
    public Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken cancellationToken) => _discovery.DiscoverAsync(cancellationToken);
    public IAsyncEnumerable<ITransportConnection> AcceptAsync(CancellationToken cancellationToken) => _transport.AcceptAsync(cancellationToken);
    public Task ReleaseAsync(CancellationToken cancellationToken)
    { var operation = Stop(); return cancellationToken.CanBeCanceled ? operation.WaitAsync(cancellationToken) : operation; }
    private Task Stop()
    {
        lock (_gate) return _stopping ??= Task.Run(async () =>
        {
            var discovery = _discovery.DisposeAsync().AsTask();
            var transport = _transport.ReleaseAsync(CancellationToken.None);
            var errors = new List<Exception>();
            foreach (var operation in new[] { discovery, transport }) try { await operation.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("Windows LAN cleanup did not converge", errors);
        });
    }
}
