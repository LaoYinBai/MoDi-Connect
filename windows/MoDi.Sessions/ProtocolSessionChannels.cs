using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Sessions;

namespace MoDi.Sessions;

public sealed partial class ProtocolSessionOwner
{
    private readonly Dictionary<(BusinessInstanceId, ChannelId), BoundChannel> _channels = [];
    private readonly Dictionary<(BusinessInstanceId, ChannelId), TaskCompletionSource> _channelOpenings = [];
    private void RequireChannelAuthority()
    {
        lock (_gate)
        {
            if (_closing || _closed || _failure != null || _bytes == null || !HasActiveTransportUsageLocked() || _lease == null ||
                !_protocol.IsCurrentAuthenticated(_bytes.Binding)) throw new InvalidOperationException("Current protocol Channel authority is unavailable");
        }
    }
    /// <summary>Native broker only. Owner/request come from the host-created business context; never a caller's role claim.
    /// Returned SDK lease has no session/physical close authority.</summary>
    public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IResourceScope resources, CancellationToken cancellationToken) =>
        OpenChannelCoreAsync(owner, request, channel, purpose, direction, allowedProviders: null, resources, cancellationToken);
    public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IReadOnlyList<TransportProviderId> allowedProviders,
        IResourceScope resources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(allowedProviders);
        return OpenChannelCoreAsync(owner, request, channel, purpose, direction, allowedProviders, resources, cancellationToken);
    }
    private async Task<IChannelLease> OpenChannelCoreAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IReadOnlyList<TransportProviderId>? allowedProviders,
        IResourceScope resources, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resources); RequireChannelAuthority();
        if (owner.Value == Guid.Empty || request.Id.Value == Guid.Empty || request.Generation.Value <= 0 ||
            request.Scope is not BusinessScope.PeerScope scope || scope.PeerId != _bytes!.Binding.ExpectedPeer ||
            !ChannelId.TryParse(channel.Value, out _) || !CapabilityId.TryParse(purpose.Value, out _) || !Enum.IsDefined(direction))
            throw new ArgumentException("Channel owner/scope/direction is invalid");
        var key = (request.Id, channel); var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            RequireChannelAuthority();
            if (_channels.Count + _channelOpenings.Count >= 128 || _channels.ContainsKey(key) || !_channelOpenings.TryAdd(key, finished))
                throw new InvalidOperationException("Business Channel already bound or budget exceeded");
        }
        IConnectionUsageLease? use = null; IChannelLease? underlying = null; BoundChannel? bound = null; var attached = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            linked.Token.ThrowIfCancellationRequested();
            ConnectionLeasePool.ConnectionOwner activeConnection;
            lock (_gate) activeConnection = SelectActiveConnectionOwnerLocked();
            use = await activeConnection.AcquireAsync(resources, _session, owner, request, purpose).ConfigureAwait(false);
            _session.AttachBusiness(owner, request, channel); attached = true; // Topology reservation, not business Ready.
            underlying = allowedProviders is null
                ? await _lease!.OpenChannelAsync(owner, request, channel, purpose, direction, resources, linked.Token).ConfigureAwait(false)
                : await _lease!.OpenChannelAsync(owner, request, channel, purpose, direction, allowedProviders, resources, linked.Token).ConfigureAwait(false);
            if (underlying.OwnerId != request.Id || underlying.Generation != request.Generation || underlying.ChannelId != channel || underlying.SessionId != _bytes!.Binding.SessionId)
            {
                // A foreign identity does not transfer release authority. Quarantine this protocol
                // session and leave its own approved parent lease responsible for its children.
                underlying = null;
                lock (_gate) _failure = new(PluginFailureCode.InternalFailure, "Protocol returned a foreign Channel binding");
                throw new InvalidOperationException("Protocol returned a foreign business Channel");
            }
            bound = underlying is IChannelMessageLease messages
                ? new BoundMessageChannel(this, owner, request, channel, direction, messages, use)
                : new BoundChannel(this, owner, request, channel, direction, underlying, use);
            lock (_gate) _channels.Add(key, bound); // Retain failed cleanup too; duplicate generation cannot bypass it.
            RequireChannelAuthority(); linked.Token.ThrowIfCancellationRequested();
            resources.Defer(() => new ValueTask(bound.ReleaseAsync(CancellationToken.None))); return bound;
        }
        catch (Exception opening)
        {
            try
            {
                if (bound != null) await bound.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                else
                {
                    if (underlying != null) await underlying.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                    if (use != null) await use.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                    if (attached) _session.DetachBusiness(owner, request.Id, request.Generation, channel);
                }
            }
            catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
            throw;
        }
        finally { lock (_gate) _channelOpenings.Remove(key); finished.TrySetResult(); }
    }
    private async Task<IReadOnlyList<Exception>> CloseChannelsAsync()
    {
        Task[] pending; lock (_gate) pending = _channelOpenings.Values.Select(item => item.Task).ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        BoundChannel[] channels; lock (_gate) channels = _channels.Values.ToArray();
        var failures = new List<Exception>();
        foreach (var channel in channels) try { await channel.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        return failures;
    }
    private void ChannelReleased(BoundChannel channel)
    {
        _session.DetachBusiness(channel.PluginOwner, channel.Request.Id, channel.Request.Generation, channel.ChannelId);
        lock (_gate) if (_channels.TryGetValue((channel.OwnerId, channel.ChannelId), out var current) && current == channel) _channels.Remove((channel.OwnerId, channel.ChannelId));
    }
    private class BoundChannel(ProtocolSessionOwner parent, PluginInstanceId pluginOwner, BusinessInstanceRequest request,
        ChannelId channel, ChannelFlowDirection direction, IChannelLease underlying, IConnectionUsageLease use) : IChannelLease
    {
        protected readonly ProtocolSessionOwner Parent = parent;
        protected readonly IChannelLease Underlying = underlying;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _closing; private int _calls, _reader, _propertyReader; private Task? _release;
        public PluginInstanceId PluginOwner { get; } = pluginOwner;
        public BusinessInstanceRequest Request { get; } = request;
        public BusinessInstanceId OwnerId => Request.Id;
        public ExecutionGeneration Generation => Request.Generation;
        public SessionId SessionId => Parent._bytes!.Binding.SessionId;
        public ChannelId ChannelId { get; } = channel;
        private void Enter()
        {
            lock (_gate) { if (_closing) throw new InvalidOperationException("Channel binding revoked"); Parent.RequireChannelAuthority(); _calls++; }
        }
        private void Exit() { lock (_gate) if (--_calls == 0 && _closing) _drained.TrySetResult(); }
        public async Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            if (direction == ChannelFlowDirection.ReceiveOnly) throw new InvalidOperationException("Receive-only Channel");
            Enter();
            try { using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token); linked.Token.ThrowIfCancellationRequested();
                await Underlying.SendAsync(payload, linked.Token).ConfigureAwait(false); }
            finally { Exit(); }
        }
        protected async IAsyncEnumerable<T> Read<T>(Func<CancellationToken, IAsyncEnumerable<T>> source, [EnumeratorCancellation] CancellationToken token, bool properties = false)
        {
            if (!properties && direction == ChannelFlowDirection.SendOnly) throw new InvalidOperationException("Send-only Channel");
            Enter(); var ownsReader = false;
            try
            {
                if ((properties ? Interlocked.CompareExchange(ref _propertyReader, 1, 0) : Interlocked.CompareExchange(ref _reader, 1, 0)) != 0) throw new InvalidOperationException("Channel already has a receive consumer");
                ownsReader = true; using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
                await foreach (var item in source(linked.Token).WithCancellation(linked.Token).ConfigureAwait(false))
                { linked.Token.ThrowIfCancellationRequested(); Parent.RequireChannelAuthority(); yield return item; }
            }
            finally { if (ownsReader) { if (properties) Volatile.Write(ref _propertyReader, 0); else Volatile.Write(ref _reader, 0); } Exit(); }
        }
        public async Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) {
            Enter();
            try { using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token); linked.Token.ThrowIfCancellationRequested(); await Underlying.UpdateLocalPropertiesAsync(properties, linked.Token).ConfigureAwait(false); }
            finally { Exit(); }
        }
        public IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync(CancellationToken token) => Read(Underlying.WatchPeerPropertiesAsync, token, true);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => Read(Underlying.ReceiveAsync, token);
        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            Task task;
            lock (_gate)
            {
                _closing = true; if (_calls == 0) _drained.TrySetResult();
                task = _release ??= Task.Run(async () =>
                {
                    await _lifetime.CancelAsync().ConfigureAwait(false);
                    await Underlying.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                    await _drained.Task.ConfigureAwait(false);
                    await use.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                    Parent.ChannelReleased(this);
                });
            }
            return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
        }
    }
    private sealed class BoundMessageChannel(ProtocolSessionOwner parent, PluginInstanceId pluginOwner, BusinessInstanceRequest request,
        ChannelId channel, ChannelFlowDirection direction, IChannelMessageLease inner, IConnectionUsageLease use)
        : BoundChannel(parent, pluginOwner, request, channel, direction, inner, use), IChannelMessageLease
    { public IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync(CancellationToken token) => Read(inner.ReceiveMessagesAsync, token); }
}
