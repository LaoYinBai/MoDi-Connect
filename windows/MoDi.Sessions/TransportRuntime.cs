using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

/// <summary>Protected native role registry. Provider IDs are open; attachment is not discovery or connection.
/// Borrowed controls stay in native composition. Business plugins receive protocol Channels instead.</summary>
public sealed class TransportRuntime(Func<PluginInstanceId, bool> isCurrentPlugin) : IPlugin
{
    private readonly object _gate = new();
    private readonly Dictionary<TransportProviderId, Entry> _providers = [];
    private readonly Dictionary<ConnectionId, ITransportConnection> _connections = [];
    private bool _initialized, _closing;
    private Task? _stop;
    public static PluginManifest Declaration => new() { Id = PluginId.Parse("core.transports"), Publisher = "modi.core", Version = "0.1.0",
        ApiRange = "^0.1.12", Roles = [PluginRole.CoreService] };
    public Task InitializeAsync(IPluginContext context, CancellationToken token)
    { token.ThrowIfCancellationRequested(); context.Resources.Defer(() => new ValueTask(ReleaseAsync(CancellationToken.None))); lock (_gate) _initialized = true; return Task.CompletedTask; }
    public async Task AttachAsync(PluginManifest manifest, IPlugin plugin, IPluginContext context, CancellationToken token)
    {
        if (!manifest.Roles.Contains(PluginRole.Transport)) return;
        token.ThrowIfCancellationRequested();
        if (manifest.Id != context.PluginId || plugin is not ITransport transport) throw new InvalidDataException("Invalid native transport attachment");
        var descriptor = transport.Descriptor; Entry entry;
        lock (_gate)
        {
            if (_closing || _providers.Count >= 128 || _providers.ContainsKey(descriptor.Id)) throw new InvalidOperationException("Duplicate provider or role registry unavailable");
            entry = new(descriptor, plugin, context.InstanceId, context.Resources.CreateChild()); _providers.Add(descriptor.Id, entry);
        }
        try { context.Resources.Defer(() => new ValueTask(RemoveAsync(entry))); }
        catch { await RemoveAsync(entry).ConfigureAwait(false); throw; }
    }
    public IReadOnlyList<TransportProviderDescriptor> GetProviders()
    { lock (_gate) return Array.AsReadOnly(_providers.Values.Where(IsLive).Select(item => item.Descriptor).OrderBy(item => item.Id.Value, StringComparer.Ordinal).ToArray()); }
    public IReadOnlyList<TransportProviderDescriptor> GetDiscoveryProviders()
    { lock (_gate) return Array.AsReadOnly(_providers.Values.Where(item => IsLive(item) && item.Plugin is ITransportDiscovery).Select(item => item.Descriptor).ToArray()); }
    public IReadOnlyList<TransportProviderDescriptor> GetPreparationProviders()
    { lock (_gate) return Array.AsReadOnly(_providers.Values.Where(item => IsLive(item) && item.Plugin is ITransportPreparation).Select(item => item.Descriptor).ToArray()); }
    /// <summary>Native explicitly authorized local preparation only; never invoked by passive discovery.</summary>
    public async Task<IReadOnlyList<MoDi.App.Contracts.Connectivity.TransportEndpoint>> PrepareLocalEndpointsAsync(TransportProviderId provider, CancellationToken token)
    {
        var entry = Require(provider);
        if (entry.Plugin is not ITransportPreparation preparation) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        await using var call = entry.Scope.Resources.CreateChild(); IReadOnlyList<MoDi.App.Contracts.Connectivity.TransportEndpoint>? result = null;
        var work = call.Resources.Run(async owned => {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
            Require(entry); result = await preparation.PrepareLocalEndpointsAsync(linked.Token).ConfigureAwait(false); linked.Token.ThrowIfCancellationRequested();
        });
        await work.Completion.ConfigureAwait(false); token.ThrowIfCancellationRequested(); Require(entry);
        var captured = (result ?? throw new InvalidDataException("Missing preparation result")).Take(9).ToArray();
        if (captured.Length is 0 or > 8 || captured.Distinct().Count() != captured.Length || captured.Any(value => string.IsNullOrWhiteSpace(value.Value))) throw new InvalidDataException("Invalid local endpoint result");
        return Array.AsReadOnly(captured);
    }
    private bool IsLive(Entry entry) => _initialized && !_closing && !entry.Closing && entry.Failure == null && isCurrentPlugin(entry.Owner);
    private Entry Require(TransportProviderId provider)
    { lock (_gate) return _providers.TryGetValue(provider, out var entry) && IsLive(entry) ? entry : throw new ServiceAccessException(PluginFailureCode.Unavailable); }
    private void Require(Entry entry)
    { lock (_gate) if (!_providers.TryGetValue(entry.Descriptor.Id, out var current) || current != entry || !IsLive(entry)) throw new ServiceAccessException(PluginFailureCode.Unavailable); }
    public async Task<IReadOnlyList<TransportObservation>> DiscoverAsync(TransportProviderId provider, CancellationToken token)
    {
        var entry = Require(provider);
        if (entry.Plugin is not ITransportDiscovery discovery) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        await using var call = entry.Scope.Resources.CreateChild(); IReadOnlyList<TransportObservation>? result = null;
        var work = call.Resources.Run(async owned => {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
            Require(entry); result = await discovery.DiscoverAsync(linked.Token).ConfigureAwait(false); linked.Token.ThrowIfCancellationRequested();
        });
        await work.Completion.ConfigureAwait(false); Require(entry); token.ThrowIfCancellationRequested();
        var captured = (result ?? throw new InvalidDataException("Missing discovery result")).Take(1025).ToArray();
        if (captured.Length > 1024) throw new InvalidDataException("Observation budget exceeded");
        return Array.AsReadOnly(captured);
    }
    public async Task<ITransportConnection> ConnectAsync(TransportProviderId provider, TransportConnectRequest request, CancellationToken token)
    {
        if (request.Generation.Value <= 0 || !Enum.IsDefined(request.Intent) || (request.ExpectedPeer is { } peer && string.IsNullOrWhiteSpace(peer.Value)) ||
            (request.Intent == ConnectionIntent.TrustedReconnect && request.ExpectedPeer == null) ||
            string.IsNullOrWhiteSpace(request.Endpoint.Value)) throw new ArgumentException("Invalid explicit transport request");
        var entry = Require(provider);
        if (entry.Plugin is not ITransportConnector connector) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        var call = entry.Scope.Resources.CreateChild(); ITransportConnection? result = null;
        try
        {
            var work = call.Resources.Run(async owned => {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                Require(entry); var wire = await connector.ConnectAsync(request, linked.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    // A duplicate/foreign identity grants no new physical-close authority.
                    if (wire.Id.Value == Guid.Empty || wire.Descriptor.Id != provider || wire.State != TransportConnectionState.Connected ||
                        _connections.Count >= 256 || _connections.ContainsKey(wire.Id)) throw new InvalidDataException("Invalid or duplicate physical ownership");
                    _connections.Add(wire.Id, wire);
                }
                try { call.Resources.Defer(() => new ValueTask(CloseOwnedAsync(wire))); }
                catch (Exception registration)
                {
                    try { await CloseOwnedAsync(wire).ConfigureAwait(false); }
                    catch (Exception cleanup)
                    {
                        lock (_gate) entry.Failure = "late-connect-cleanup:" + cleanup.GetType().Name;
                        throw new AggregateException(registration, cleanup);
                    }
                    throw;
                }
                result = wire; linked.Token.ThrowIfCancellationRequested(); Require(entry);
            });
            await work.Completion.ConfigureAwait(false); token.ThrowIfCancellationRequested(); Require(entry);
            return new OwnedConnection(this, entry, result ?? throw new InvalidDataException("Missing physical result"), call);
        }
        catch (Exception opening)
        {
            try { await call.DisposeAsync().ConfigureAwait(false); } catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
            throw;
        }
    }
    // Listening is native-authorized separately. Accepted reachability is not authenticated identity.
    public async IAsyncEnumerable<ITransportConnection> AcceptAsync(TransportProviderId provider,
        [EnumeratorCancellation] CancellationToken token)
    {
        var entry = Require(provider);
        if (entry.Plugin is not ITransportListener listener) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        var listening = entry.Scope.Resources.CreateChild();
        var queue = System.Threading.Channels.Channel.CreateBounded<ITransportConnection>(1);
        var work = listening.Resources.Run(async owned => {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
            Exception? failure = null;
            try
            {
                await foreach (var wire in listener.AcceptAsync(linked.Token).WithCancellation(linked.Token).ConfigureAwait(false))
                {
                    var accepted = await AdoptAcceptedAsync(entry, wire).ConfigureAwait(false);
                    try { linked.Token.ThrowIfCancellationRequested(); Require(entry); await queue.Writer.WriteAsync(accepted, linked.Token).ConfigureAwait(false); }
                    catch { await accepted.CloseAsync(CancellationToken.None).ConfigureAwait(false); throw; }
                }
            }
            catch (Exception error) { failure = error; throw; }
            finally { queue.Writer.TryComplete(failure); }
        });
        try { await foreach (var accepted in queue.Reader.ReadAllAsync(token).ConfigureAwait(false)) { try { Require(entry); } catch { await accepted.CloseAsync(CancellationToken.None).ConfigureAwait(false); throw; } yield return accepted; } }
        finally
        {
            work.RequestCancel();
            try { await listening.DisposeAsync().ConfigureAwait(false); }
            finally { while (queue.Reader.TryRead(out var unclaimed)) await unclaimed.CloseAsync(CancellationToken.None).ConfigureAwait(false); }
        }
    }
    private async Task<ITransportConnection> AdoptAcceptedAsync(Entry entry, ITransportConnection wire)
    {
        lock (_gate)
        {
            if (wire.Id.Value == Guid.Empty || wire.Descriptor.Id != entry.Descriptor.Id || wire.State != TransportConnectionState.Connected ||
                _connections.Count >= 256 || _connections.ContainsKey(wire.Id)) throw new InvalidDataException("Invalid or duplicate accepted ownership");
            _connections.Add(wire.Id, wire);
        }
        IChildResourceScope? scope = null;
        try
        {
            scope = entry.Scope.Resources.CreateChild(); scope.Resources.Defer(() => new ValueTask(CloseOwnedAsync(wire)));
            return new OwnedConnection(this, entry, wire, scope);
        }
        catch (Exception registration)
        {
            try { await CloseOwnedAsync(wire).ConfigureAwait(false); }
            catch (Exception cleanup) { lock (_gate) entry.Failure = "late-accept-cleanup:" + cleanup.GetType().Name; throw new AggregateException(registration, cleanup); }
            finally { if (scope != null) await scope.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }
    private async Task CloseOwnedAsync(ITransportConnection wire)
    {
        await wire.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        lock (_gate) if (_connections.TryGetValue(wire.Id, out var current) && ReferenceEquals(current, wire)) _connections.Remove(wire.Id);
    }
    private Task RemoveAsync(Entry entry)
    {
        lock (_gate)
        {
            entry.Closing = true;
            return entry.Stop ??= Task.Run(async () => {
                try { await entry.Scope.DisposeAsync().ConfigureAwait(false); if (entry.Failure != null) throw new InvalidOperationException("Native role cleanup remains incomplete"); }
                catch (Exception error) { lock (_gate) entry.Failure = error.GetType().Name; throw; }
                lock (_gate) if (_providers.TryGetValue(entry.Descriptor.Id, out var current) && current == entry) _providers.Remove(entry.Descriptor.Id);
            });
        }
    }
    public Task ReleaseAsync(CancellationToken token)
    {
        Task stop;
        lock (_gate) { _closing = true; stop = _stop ??= Task.Run(async () => {
            Entry[] entries; lock (_gate) entries = _providers.Values.ToArray();
            var failures = new List<Exception>();
            foreach (var entry in entries) try { await RemoveAsync(entry).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 0) throw new AggregateException(failures);
        }); }
        return token.CanBeCanceled ? stop.WaitAsync(token) : stop;
    }
    private sealed class Entry(TransportProviderDescriptor descriptor, IPlugin plugin, PluginInstanceId owner, IChildResourceScope scope)
    {
        internal TransportProviderDescriptor Descriptor { get; } = descriptor;
        internal IPlugin Plugin { get; } = plugin;
        internal PluginInstanceId Owner { get; } = owner;
        internal IChildResourceScope Scope { get; } = scope;
        internal bool Closing;
        internal string? Failure;
        internal Task? Stop;
    }
    private sealed class OwnedConnection(TransportRuntime runtime, Entry entry, ITransportConnection wire, IChildResourceScope resources) : ITransportConnection
    {
        private int _closing;
        public ConnectionId Id => wire.Id;
        public TransportProviderDescriptor Descriptor => wire.Descriptor;
        public TransportConnectionState State => wire.State;
        private void Check() { if (Volatile.Read(ref _closing) != 0) throw new ServiceAccessException(PluginFailureCode.Unavailable); runtime.Require(entry); }
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) { Check(); return wire.SendAsync(payload, token); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        { Check(); await foreach (var item in wire.ReceiveAsync(token).WithCancellation(token).ConfigureAwait(false)) { Check(); yield return item; } }
        public async Task CloseAsync(CancellationToken token)
        { Volatile.Write(ref _closing, 1); var close = resources.DisposeAsync().AsTask(); if (token.CanBeCanceled) await close.WaitAsync(token).ConfigureAwait(false); else await close.ConfigureAwait(false); }
    }
}
