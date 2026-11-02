using MoDi.App.Contracts.Plugins;

namespace MoDi.Samples;

// No Runtime, concrete transport, Socket, UI, host registry or global service locator reference.
public sealed class LocalPlugin : IPlugin, IBusinessPlugin
{
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public IBusinessInstance CreateInstance(IBusinessContext context)
    {
        if (context.Request.Scope != BusinessScope.Local) throw new ArgumentException("Local scope required");
        return new LocalInstance(context);
    }

    private sealed class LocalInstance(IBusinessContext context) : IBusinessInstance
    {
        private IOwnedWork? _work;
        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(context.Request.Id,
            context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);
        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_work != null) throw new InvalidOperationException("Prior work must finish before Start");
            _work = context.Resources.Run(async token =>
            {
                try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            });
            Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            return Task.CompletedTask;
        }
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_work != null)
            {
                _work.RequestCancel();
                try { await _work.Completion.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_work.Completion.IsCanceled) { /* Confirmed terminal work, including cancellation before dispatch. */ }
                _work = null;
            }
            Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
        }
    }
}

// A framework-owned interface avoids copying a second SDK/contract assembly into inventories.
public sealed class ProviderPlugin : IPlugin, IServicePlugin
{
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public void RegisterServices(IServicePublisher publisher) =>
        publisher.Publish<IProgress<string>>(CapabilityId.Parse("sample.events"), _ => new Sink());
    private sealed class Sink : IProgress<string> { public void Report(string value) { } }
}

public sealed class PeerPlugin : IPlugin, IBusinessPlugin
{
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public IBusinessInstance CreateInstance(IBusinessContext context)
    {
        if (context.Request.Scope == BusinessScope.Local) throw new ArgumentException("Confirmed peer scope required");
        return new PeerInstance(context.Request);
    }
    private sealed class PeerInstance(BusinessInstanceRequest request) : IBusinessInstance
    {
        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(request.Id, request.Scope,
            request.Generation, BusinessInstanceState.Created);
        // Do not fabricate channels, authentication or an application-private wire envelope.
        public Task StartAsync(CancellationToken cancellationToken) =>
            Task.FromException(new NotSupportedException("Peer messaging awaits an approved protocol adapter; no connection was attempted."));
        public Task StopAsync(CancellationToken cancellationToken)
        { Snapshot = Snapshot with { State = BusinessInstanceState.Stopped }; return Task.CompletedTask; }
    }
}

// Self-authored SDK fixture: an open-ended provider, not a production network implementation.
public sealed class LocalTransportPlugin : IPlugin, MoDi.App.Contracts.Transports.ITransport,
    MoDi.App.Contracts.Transports.ITransportDiscovery
{
    public MoDi.App.Contracts.Transports.TransportProviderDescriptor Descriptor { get; } = new(
        MoDi.App.Contracts.Plugins.TransportProviderId.Parse("sample.fifth"),
        MoDi.App.Contracts.Transports.TransportDeliveryMode.Message, 4096);
    public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
    public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    public Task<IReadOnlyList<MoDi.App.Contracts.Transports.TransportObservation>> DiscoverAsync(CancellationToken token) =>
        Task.FromResult<IReadOnlyList<MoDi.App.Contracts.Transports.TransportObservation>>([
            new(MoDi.App.Contracts.Connectivity.TransportEndpoint.Parse("opaque:example"), "SDK fixture")]);
}
