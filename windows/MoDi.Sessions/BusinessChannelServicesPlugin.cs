using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Sessions;

/// <summary>Core Channel service, outside minimal Runtime. Native business orchestration binds an exact Session;
/// community business consumers use only the scoped SDK factory. No Peer-only implicit Session selection.</summary>
public sealed class BusinessChannelServicesPlugin(Func<PluginInstanceId, bool> isCurrent,
    Func<PluginInstanceId, CapabilityId, ProtocolSessionSnapshot, bool> authorize,
    Func<IReadOnlyList<MoDi.App.Contracts.Transports.TransportProviderDescriptor>>? transportProviders = null) : IPlugin, IServicePlugin
{
    public static CapabilityId FactoryCapability => CapabilityId.Parse("channel.factory");
    public static PluginManifest Declaration => new() {
        Id = PluginId.Parse("core.channels"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.19",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(FactoryCapability, "0.1.0")],
        PackageDependencies = [new(PluginId.Parse("core.sessions"), "*")]
    };
    private readonly object _gate = new();
    private readonly Dictionary<BusinessInstanceId, Binding> _bindings = [];
    private bool _active;
    public Task InitializeAsync(IPluginContext context, CancellationToken token) {
        token.ThrowIfCancellationRequested(); context.Resources.Defer(() => new ValueTask(ReleaseAsync(default)));
        lock (_gate) _active = true; return Task.CompletedTask;
    }
    /// <summary>Native reservation, before Start. Does not grant a Channel or transfer Session-close authority.</summary>
    public IDisposable Bind(PluginInstanceId owner, BusinessInstanceRequest request, ProtocolSessionOwner session)
    {
        var snapshot = session.GetSnapshot();
        if (!isCurrent(owner) || request.Id.Value == Guid.Empty || request.Generation.Value <= 0 ||
            request.Scope is not BusinessScope.PeerScope peer || peer.PeerId != snapshot.Binding.ExpectedPeer || snapshot.Phase != ProtocolSessionPhase.Authenticated)
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        lock (_gate) {
            if (!_active || _bindings.Count >= 128 || _bindings.ContainsKey(request.Id)) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            var binding = new Binding(owner, request, session, session.ReserveBusinessBinding()); _bindings.Add(request.Id, binding);
            return new Reservation(this, binding);
        }
    }
    private Binding Require(IServiceBindingContext context, CapabilityId purpose,
        IReadOnlyList<TransportProviderId>? allowedProviders = null)
    {
        Binding binding;
        lock (_gate) {
            if (!_active || context.Business is not { } request ||
                !_bindings.TryGetValue(request.Id, out binding!) || binding.Owner != context.InstanceId || binding.Request != request)
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        }
        var snapshot = binding.Session.GetSnapshot();
        if (!isCurrent(context.InstanceId) || snapshot.Phase != ProtocolSessionPhase.Authenticated || !authorize(context.InstanceId, purpose, snapshot))
            throw new ServiceAccessException(PluginFailureCode.Incompatible);
        if (allowedProviders is not null)
        {
            if (allowedProviders.Count is < 1 or > 16 || allowedProviders.Distinct().Count() != allowedProviders.Count)
                throw new ArgumentException("Channel requires 1 to 16 unique allowed providers.", nameof(allowedProviders));
            var hostAuthorized = new HashSet<TransportProviderId>(snapshot.ActivePaths.Select(p => p.ProviderId));
            if (transportProviders is not null)
                foreach (var descriptor in transportProviders())
                    if (descriptor.MaximumSendBytes >= 296)
                        hostAuthorized.Add(descriptor.Id);
            if (allowedProviders.Any(p => !hostAuthorized.Contains(p)))
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        }
        lock (_gate) if (!_active || !_bindings.TryGetValue(binding.Request.Id, out var current) || !ReferenceEquals(current, binding)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        return binding;
    }
    public void RegisterServices(IServicePublisher publisher) => publisher.PublishAsyncFactory<IChannelFactory>(FactoryCapability, (context, token) => {
        token.ThrowIfCancellationRequested();
        if (context.Business == null) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        return Task.FromResult<IChannelFactory>(new Factory(this, context));
    });
    public Task ReleaseAsync(CancellationToken token) { Binding[] bindings; lock (_gate) { _active = false; bindings = _bindings.Values.ToArray(); _bindings.Clear(); } foreach (var item in bindings) item.Reservation.Dispose(); return Task.CompletedTask; }
    private sealed record Binding(PluginInstanceId Owner, BusinessInstanceRequest Request, ProtocolSessionOwner Session, IDisposable Reservation);
    private sealed class Reservation(BusinessChannelServicesPlugin host, Binding binding) : IDisposable {
        public void Dispose() { lock (host._gate) if (host._bindings.TryGetValue(binding.Request.Id, out var current) && ReferenceEquals(current, binding)) host._bindings.Remove(binding.Request.Id); binding.Reservation.Dispose(); }
    }
    private sealed class Factory(BusinessChannelServicesPlugin host, IServiceBindingContext context) : IChannelFactory
    {
        public Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) =>
            OpenCoreAsync(channel, purpose, direction, allowedProviders: null, token);

        public Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction,
            IReadOnlyList<TransportProviderId> allowedProviders, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(allowedProviders);
            return OpenCoreAsync(channel, purpose, direction, allowedProviders, token);
        }

        private async Task<IChannelLease> OpenCoreAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction,
            IReadOnlyList<TransportProviderId>? allowedProviders, CancellationToken token) {
            var binding = host.Require(context, purpose, allowedProviders);
            var lease = allowedProviders is null
                ? await binding.Session.OpenChannelAsync(binding.Owner, binding.Request, channel, purpose, direction, context.Resources, token).ConfigureAwait(false)
                : await binding.Session.OpenChannelAsync(binding.Owner, binding.Request, channel, purpose, direction, allowedProviders, context.Resources, token).ConfigureAwait(false);
            try {
                void Check() { if (!ReferenceEquals(host.Require(context, purpose), binding)) throw new ServiceAccessException(PluginFailureCode.Unauthorized); }
                token.ThrowIfCancellationRequested(); Check();
                return lease is IChannelMessageLease messages ? new MessageLease(messages, Check) : new Lease(lease, Check);
            }
            catch { await lease.ReleaseAsync(default).ConfigureAwait(false); throw; }
        }
        public async Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) {
            var lease = await OpenAsync(channel, purpose, direction, token).ConfigureAwait(false);
            if (lease is IChannelMessageLease messages) return messages;
            await lease.ReleaseAsync(default).ConfigureAwait(false);
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_METADATA");
        }
        public async Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction,
            IReadOnlyList<TransportProviderId> allowedProviders, CancellationToken token) {
            var lease = await OpenAsync(channel, purpose, direction, allowedProviders, token).ConfigureAwait(false);
            if (lease is IChannelMessageLease messages) return messages;
            await lease.ReleaseAsync(default).ConfigureAwait(false);
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_METADATA");
        }
    }
    private class Lease(IChannelLease inner, Action check) : IChannelLease
    {
        protected readonly Action Check = check;
        public BusinessInstanceId OwnerId { get { Check(); return inner.OwnerId; } }
        public SessionId SessionId { get { Check(); return inner.SessionId; } }
        public ChannelId ChannelId { get { Check(); return inner.ChannelId; } }
        public ExecutionGeneration Generation { get { Check(); return inner.Generation; } }
        public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) { Check(); return inner.SendAsync(bytes, token); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) {
            Check(); await foreach (var item in inner.ReceiveAsync(token).WithCancellation(token).ConfigureAwait(false)) { Check(); yield return item; }
        }
        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) { Check(); return inner.UpdateLocalPropertiesAsync(properties, token); }
        public async IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) {
            Check(); await foreach (var snapshot in inner.WatchPeerPropertiesAsync(token).WithCancellation(token).ConfigureAwait(false)) { Check(); yield return snapshot; }
        }
        // Revocation never revokes permission to clean up exactly this already-owned usage.
        public Task ReleaseAsync(CancellationToken token) => inner.ReleaseAsync(token);
    }
    private sealed class MessageLease(IChannelMessageLease inner, Action check) : Lease(inner, check), IChannelMessageLease
    {
        public async IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) {
            Check(); await foreach (var item in inner.ReceiveMessagesAsync(token).WithCancellation(token).ConfigureAwait(false)) { Check(); yield return item; }
        }
    }
}
