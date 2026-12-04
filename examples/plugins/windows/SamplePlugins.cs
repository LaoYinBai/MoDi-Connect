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

public sealed class PeerPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability
{
    private static readonly CapabilityId PeerCapability = CapabilityId.Parse("sample.peer");
    private static readonly CapabilityId FactoryCapability = CapabilityId.Parse("channel.factory");
    private static readonly MoDi.App.Contracts.Connectivity.ChannelId PrimaryChannel =
        MoDi.App.Contracts.Connectivity.ChannelId.Parse("sample/primary");
    private static readonly byte[] GreetingPayload = "modi.sample.peer:v1"u8.ToArray();

    private int _receivedMessages;
    private string? _verifiedPeerState;

    public int ReceivedMessages => Volatile.Read(ref _receivedMessages);
    public string? VerifiedPeerState => Volatile.Read(ref _verifiedPeerState);

    public ProvidedService GetContract() => new(PeerCapability, "0.1.0");
    public void RegisterServices(IServicePublisher publisher) =>
        publisher.Publish<IBusinessCapability>(PeerCapability, _ => this);
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IBusinessInstance CreateInstance(IBusinessContext context)
    {
        if (context.Request.Scope == BusinessScope.Local) throw new ArgumentException("Confirmed peer scope required");
        return new PeerInstance(this, context);
    }

    private void RecordVerifiedMessage()
    {
        Interlocked.Increment(ref _receivedMessages);
        Volatile.Write(ref _verifiedPeerState, "verified");
    }

    private void RecordPeerState(string state)
    {
        if (state == "verified") Volatile.Write(ref _verifiedPeerState, "verified");
        else Interlocked.CompareExchange(ref _verifiedPeerState, state, null);
    }

    private sealed class PeerInstance(PeerPlugin parent, IBusinessContext context) : IBusinessInstance
    {
        private IServiceLease<MoDi.App.Contracts.Channels.IChannelFactory>? _factory;
        private MoDi.App.Contracts.Channels.IChannelMessageLease? _channel;
        private IOwnedWork? _receiving;
        private IOwnedWork? _properties;

        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(
            context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);

        // Uses only public SDK IChannelFactory over an already-authenticated Session; never fabricates wire framing.
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_channel != null || _factory != null) throw new InvalidOperationException("Prior peer channel must stop first");

            var factory = await context.Services.AcquireAsync<MoDi.App.Contracts.Channels.IChannelFactory>(
                FactoryCapability, cancellationToken).ConfigureAwait(false);
            MoDi.App.Contracts.Channels.IChannelMessageLease? channel = null;
            try
            {
                channel = await factory.Service.OpenMessagesAsync(
                    PrimaryChannel, PeerCapability, MoDi.App.Contracts.Channels.ChannelFlowDirection.Duplex, cancellationToken).ConfigureAwait(false);
                await channel.UpdateLocalPropertiesAsync(
                    new([new("sample.state", "ready")]), cancellationToken).ConfigureAwait(false);
                await channel.SendAsync(GreetingPayload, cancellationToken).ConfigureAwait(false);

                _properties = context.Resources.Run(async token =>
                {
                    await foreach (var snapshot in channel.WatchPeerPropertiesAsync(token).WithCancellation(token).ConfigureAwait(false))
                    {
                        var value = snapshot.Values.SingleOrDefault(item => item.Name == "sample.state")?.Value;
                        if (value is { Length: > 0 and <= 64 }) parent.RecordPeerState(value);
                    }
                });

                _receiving = context.Resources.Run(async token =>
                {
                    bool acknowledged = false;
                    await foreach (var message in channel.ReceiveMessagesAsync(token).WithCancellation(token).ConfigureAwait(false))
                    {
                        if (message.Sequence is not { BitWidth: 32 or 64 })
                            throw new NotSupportedException("Sample peer requires approved sequence metadata");
                        if (message.Payload.Length is <= 0 or > 4096)
                            throw new InvalidDataException("Sample peer payload exceeded bounded frame limit");
                        if (message.Payload.Span.SequenceEqual(GreetingPayload))
                        {
                            parent.RecordVerifiedMessage();
                            if (!acknowledged)
                            {
                                acknowledged = true;
                                await channel.UpdateLocalPropertiesAsync(
                                    new([new("sample.state", "verified")]), token).ConfigureAwait(false);
                            }
                        }
                    }
                });

                _factory = factory;
                _channel = channel;
                Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            }
            catch
            {
                if (channel != null) try { await channel.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                await factory.DisposeAsync().ConfigureAwait(false);
                Snapshot = Snapshot with { State = BusinessInstanceState.StartFailed };
                throw;
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _receiving?.RequestCancel();
            _properties?.RequestCancel();

            if (_channel != null)
            {
                try { await _channel.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
                finally { _channel = null; }
            }

            foreach (var work in new[] { _receiving, _properties })
            {
                if (work == null) continue;
                try { await work.Completion.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (work.Completion.IsCanceled) { }
            }
            _receiving = null;
            _properties = null;

            if (_factory != null)
            {
                try { await _factory.DisposeAsync().ConfigureAwait(false); }
                finally { _factory = null; }
            }

            Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
        }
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
