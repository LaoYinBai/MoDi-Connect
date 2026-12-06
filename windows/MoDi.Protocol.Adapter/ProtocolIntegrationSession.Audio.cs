#if MODI_PROTOCOL_INTEGRATION
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

internal sealed partial class ProtocolIntegrationSession
{
    // Channel state is touched on the same serialized command path as native outputs.
    private readonly ProtocolHostAudioChannel _audioCommands;
    private readonly Dictionary<uint, NativeChannelLease> _channelsByAlias = [];
    private readonly List<NativeChannelLease> _waitingChannels = [];
    private readonly List<ProtocolHostAudioChannel.Proposal> _pendingProposals = [];
    private NativeChannelLease? _openingLease;

    private readonly SemaphoreSlim _companionSendGate = new(1, 1);
    private readonly Channel<ProtocolCompanionEvent> _companionEvents =
        System.Threading.Channels.Channel.CreateBounded<ProtocolCompanionEvent>(64);
    private readonly Guid _companionTxOwner = Guid.NewGuid();
    private readonly Guid _companionRxOwner = Guid.NewGuid();
    private NativeChannelLease? _companionTx;
    private NativeChannelLease? _companionRx;
    private bool _releasedClosingDelivery;
    private volatile bool _hasPendingClosingDeliveries;
    private ulong? _inFlightReleaseLease;

    private IReadOnlyList<string> ResolveDefaultAllowedProviders()
    {
        var list = new List<string>(16);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? candidate)
        {
            if (list.Count >= 16 || string.IsNullOrEmpty(candidate) || candidate.Any(char.IsControl) ||
                System.Text.Encoding.UTF8.GetByteCount(candidate) > 128)
                return;
            if (seen.Add(candidate)) list.Add(candidate);
        }
        Add(_primaryProvider);
        lock (_pathGate)
        {
            foreach (var attached in _pathsByAlias.Values)
                if (!attached.Detaching) Add(attached.ProviderId.Value);
        }
        if (_transportProviders is not null)
        {
            foreach (var descriptor in _transportProviders())
                if (descriptor.MaximumSendBytes >= 296)
                    Add(descriptor.Id.Value);
        }
        return Array.AsReadOnly(list.ToArray());
    }

    private IReadOnlyList<string> ResolveRequestedProviders(IReadOnlyList<TransportProviderId>? requested)
    {
        var hostAllowed = ResolveDefaultAllowedProviders();
        if (requested is null) return hostAllowed;
        if (requested.Count is < 1 or > 16 || requested.Distinct().Count() != requested.Count)
            throw new ArgumentException("Channel requires 1 to 16 unique providers", nameof(requested));
        var hostSet = new HashSet<string>(hostAllowed, StringComparer.Ordinal);
        if (requested.Any(item => !hostSet.Contains(item.Value)))
            throw new InvalidOperationException("Channel provider is not authorized or lacks minimum protocol record capacity");
        return Array.AsReadOnly(requested.Select(item => item.Value).ToArray());
    }

    public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IResourceScope resources, CancellationToken token) =>
        OpenChannelCoreAsync(owner, request, channel, purpose, direction, allowedProviders: null, resources, token);

    public Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IReadOnlyList<TransportProviderId> allowedProviders,
        IResourceScope resources, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(allowedProviders);
        return OpenChannelCoreAsync(owner, request, channel, purpose, direction, allowedProviders, resources, token);
    }

    private async Task<IChannelLease> OpenChannelCoreAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IReadOnlyList<TransportProviderId>? allowedProviders,
        IResourceScope resources, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));

        NativeChannelLease? lease = null;
        for (int retry = 0; retry < 200; retry++)
        {
            await _commands.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (!IsCurrent(Binding) || request.Scope is not BusinessScope.PeerScope scope ||
                    scope.PeerId != Binding.ExpectedPeer || owner.Value == Guid.Empty || request.Id.Value == Guid.Empty)
                    throw new InvalidOperationException("Channel has no current authorization");

                var resolvedProviders = ResolveRequestedProviders(allowedProviders);
                var spec = ProtocolHostCapabilities.ResolveWireChannel(
                    purpose, channel, direction, _incoming, _localCapabilities, _state.PeerCapabilities);

                if (HasConflictingChannel(channel, request.Id))
                    throw new InvalidOperationException("Business Channel is already bound");

                lease ??= new NativeChannelLease(this, request.Id, request.Generation, channel, direction,
                    spec.Service, spec.Version, spec.Purpose, spec.Directions, resolvedProviders, isCompanion: false);

                if (spec.Proposes)
                {
                    _openingLease = lease;
                    try
                    {
                        bool accepted = await DriveAsync(
                            _audioCommands.Open(request.Id.Value, spec.Service, spec.Version, spec.Purpose, spec.Directions, lease.AllowedProviders),
                            lifetime.Token, yieldOnBackpressure: true).ConfigureAwait(false);
                        if (!accepted)
                        {
                            if (_openingLease == lease) _openingLease = null;
                            goto YieldOpen;
                        }
                    }
                    catch
                    {
                        if (_openingLease == lease) _openingLease = null;
                        if (lease.Alias != 0) _channelsByAlias.Remove(lease.Alias);
                        throw;
                    }
                }
                else if (TryTakePendingProposal(spec.Service, spec.Version, spec.Purpose, spec.Directions, lease.AllowedProviders) is { } proposal)
                {
                    var leaseProviderSet = new HashSet<string>(lease.AllowedProviders, StringComparer.Ordinal);
                    var acceptedProviders = proposal.ProposedProviders.Where(leaseProviderSet.Contains).ToArray();
                    lease.Alias = proposal.Alias;
                    _channelsByAlias[proposal.Alias] = lease;
                    try
                    {
                        bool accepted = await DriveAsync(
                            _audioCommands.Decide(proposal, lease.OwnerId.Value, spec.Directions, acceptedProviders),
                            lifetime.Token, yieldOnBackpressure: true).ConfigureAwait(false);
                        if (!accepted)
                        {
                            _channelsByAlias.Remove(proposal.Alias);
                            lease.Alias = 0;
                            _pendingProposals.Insert(0, proposal);
                            goto YieldOpen;
                        }
                    }
                    catch
                    {
                        _channelsByAlias.Remove(proposal.Alias);
                        throw;
                    }
                }
                else
                {
                    _waitingChannels.Add(lease);
                }
                break;
            }
            finally { _commands.Release(); }
        YieldOpen:
            await Task.Delay(5, lifetime.Token).ConfigureAwait(false);
        }
        if (lease is null || (lease.Alias == 0 && !_waitingChannels.Contains(lease) && !lease.Ready.Task.IsCompleted))
            throw new IOException("Native Channel open backpressure did not clear");

        try
        {
            await lease.Ready.Task.WaitAsync(lifetime.Token).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            await lease.ReleaseAsync(default).ConfigureAwait(false);
            throw;
        }
    }

    public async IAsyncEnumerable<ProtocolCompanionEvent> ReceiveEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        RequireCompanionNegotiated();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await foreach (var item in _companionEvents.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
            yield return item;
    }

    public Task SendRequestAsync(ProtocolCompanionRequest request, CancellationToken cancellationToken) =>
        SendCompanionPayloadAsync(ProtocolHostCompanionCodec.EncodeRequest(Binding, request), cancellationToken);

    public Task SendDecisionAsync(ProtocolCompanionDecision decision, CancellationToken cancellationToken) =>
        SendCompanionPayloadAsync(ProtocolHostCompanionCodec.EncodeDecision(Binding, decision), cancellationToken);

    private async Task SendCompanionPayloadAsync(byte[] payload, CancellationToken cancellationToken)
    {
        RequireCompanionNegotiated();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await _companionSendGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var lane = await EnsureCompanionTxAsync(linked.Token).ConfigureAwait(false);
            await lane.SendAsync(payload, linked.Token).ConfigureAwait(false);
        }
        finally { _companionSendGate.Release(); }
    }

    private void RequireCompanionNegotiated()
    {
        var snapshot = GetSnapshot();
        if (snapshot.Phase != ProtocolSessionPhase.Authenticated || !_localCapabilitiesPublished ||
            !snapshot.PeerCapabilities.Any(item =>
                item.CapabilityId.Value == ProtocolHostCapabilities.CompanionService &&
                item.ContractVersion == ProtocolHostCapabilities.CompanionVersion))
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_COMPANION_NEGOTIATION");
    }

    private async Task<NativeChannelLease> EnsureCompanionTxAsync(CancellationToken token)
    {
        if (_companionTx is { Closing: false, Accepted: true } existing) return existing;

        using var openTimeout = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        openTimeout.CancelAfter(TimeSpan.FromSeconds(30));

        NativeChannelLease? lease = null;
        for (int retry = 0; retry < 200; retry++)
        {
            await _commands.WaitAsync(openTimeout.Token).ConfigureAwait(false);
            try
            {
                RequireCompanionNegotiated();
                if (_companionTx is { Closing: false } active)
                {
                    lease = active;
                    break;
                }
                var allowedProviders = ResolveDefaultAllowedProviders();
                var created = new NativeChannelLease(this, new(_companionTxOwner), ExecutionGeneration.From(1),
                    ChannelId.Parse("companion/control"), ChannelFlowDirection.SendOnly,
                    ProtocolHostCapabilities.CompanionService, ProtocolHostCapabilities.CompanionVersion,
                    ProtocolHostCapabilities.CompanionPurpose, _audioCommands.SendMask, allowedProviders, isCompanion: true);
                _companionTx = created;
                _openingLease = created;
                try
                {
                    bool accepted = await DriveAsync(_audioCommands.Open(_companionTxOwner,
                        ProtocolHostCapabilities.CompanionService, ProtocolHostCapabilities.CompanionVersion,
                        ProtocolHostCapabilities.CompanionPurpose, _audioCommands.SendMask, allowedProviders),
                        openTimeout.Token, yieldOnBackpressure: true).ConfigureAwait(false);
                    if (!accepted)
                    {
                        if (_openingLease == created) _openingLease = null;
                        if (_companionTx == created) _companionTx = null;
                        goto YieldCompanionOpen;
                    }
                    lease = created;
                    break;
                }
                catch
                {
                    if (_openingLease == created) _openingLease = null;
                    if (_companionTx == created) _companionTx = null;
                    if (created.Alias != 0) _channelsByAlias.Remove(created.Alias);
                    throw;
                }
            }
            finally { _commands.Release(); }
        YieldCompanionOpen:
            await Task.Delay(5, openTimeout.Token).ConfigureAwait(false);
        }
        if (lease is null) throw new IOException("Native companion Channel open backpressure did not clear");

        await lease.Ready.Task.WaitAsync(openTimeout.Token).ConfigureAwait(false);
        return lease;
    }

    private bool HasConflictingChannel(ChannelId channel, BusinessInstanceId ownerId) =>
        _waitingChannels.Any(item => !item.Closing && (item.ChannelId == channel || (item.OwnerId == ownerId && item.ChannelId == channel))) ||
        _channelsByAlias.Values.Any(item => !item.IsCompanion && !item.Closing && item.ChannelId == channel);

    private ProtocolHostAudioChannel.Proposal? TryTakePendingProposal(string service, string version, string purpose, byte directions,
        IReadOnlyList<string> allowedProviders)
    {
        var allowedSet = new HashSet<string>(allowedProviders, StringComparer.Ordinal);
        int index = _pendingProposals.FindIndex(item =>
            item.Service == service && item.Version == version && item.Purpose == purpose && item.Directions == directions &&
            item.ProposedProviders.Any(allowedSet.Contains));
        if (index < 0) return null;
        var matched = _pendingProposals[index];
        _pendingProposals.RemoveAt(index);
        return matched;
    }

    private bool CanBufferProposal(ProtocolHostAudioChannel.Proposal proposal)
    {
        if (!proposal.Valid || _closing || _pendingProposals.Count >= 16 || _binding is not { } bound || !IsCurrent(bound))
            return false;
        if (proposal.Service == ProtocolHostCapabilities.AudioService)
            return proposal.Version == ProtocolHostCapabilities.AudioVersion &&
                   proposal.Purpose == "audio.primary" &&
                   proposal.Directions == _audioCommands.ReceiveMask &&
                   _localCapabilities.Any(item => item.CapabilityId.Value == ProtocolHostCapabilities.AudioReceive &&
                                                  item.ContractVersion == ProtocolHostCapabilities.AudioVersion);
        return _localCapabilities.Any(item => item.CapabilityId.Value == proposal.Service && item.ContractVersion == proposal.Version);
    }

    internal ProtocolHostReceipt? ObserveChannel(ushort opcode, byte[] output)
    {
        switch (opcode)
        {
            case 5:
            {
                var defaultAllowed = ResolveDefaultAllowedProviders();
                var defaultSet = new HashSet<string>(defaultAllowed, StringComparer.Ordinal);
                var proposal = _audioCommands.ReadProposal(output, defaultSet.Contains);
                if (!proposal.Valid || _binding is not { } bound || !IsCurrent(bound))
                    return new(_audioCommands.Decide(proposal, null));

                if (proposal.Service == ProtocolHostCapabilities.CompanionService &&
                    proposal.Version == ProtocolHostCapabilities.CompanionVersion &&
                    proposal.Purpose == ProtocolHostCapabilities.CompanionPurpose &&
                    proposal.Directions == _audioCommands.ReceiveMask &&
                    _localCapabilitiesPublished && _companionRx is null)
                {
                    var acceptedProviders = proposal.ProposedProviders.Where(defaultSet.Contains).ToArray();
                    if (acceptedProviders.Length == 0)
                        return new(_audioCommands.Decide(proposal, null));
                    var rx = new NativeChannelLease(this, new(_companionRxOwner), ExecutionGeneration.From(1),
                        ChannelId.Parse("companion/control"), ChannelFlowDirection.ReceiveOnly,
                        proposal.Service, proposal.Version, proposal.Purpose, proposal.Directions, acceptedProviders, isCompanion: true)
                    {
                        Alias = proposal.Alias,
                    };
                    _companionRx = rx;
                    _channelsByAlias[proposal.Alias] = rx;
                    return new(_audioCommands.Decide(proposal, _companionRxOwner, proposal.Directions, acceptedProviders));
                }

                int waitingIndex = _waitingChannels.FindIndex(item =>
                    !item.Closing && item.Alias == 0 &&
                    item.WireService == proposal.Service && item.WireVersion == proposal.Version &&
                    item.WirePurpose == proposal.Purpose && item.WireDirections == proposal.Directions &&
                    proposal.ProposedProviders.Any(p => item.AllowedProviders.Contains(p, StringComparer.Ordinal)));
                if (waitingIndex >= 0)
                {
                    var waiting = _waitingChannels[waitingIndex];
                    _waitingChannels.RemoveAt(waitingIndex);
                    waiting.Alias = proposal.Alias;
                    _channelsByAlias[proposal.Alias] = waiting;
                    var waitingSet = new HashSet<string>(waiting.AllowedProviders, StringComparer.Ordinal);
                    var acceptedProviders = proposal.ProposedProviders.Where(waitingSet.Contains).ToArray();
                    return new(_audioCommands.Decide(proposal, waiting.OwnerId.Value, waiting.WireDirections, acceptedProviders));
                }

                if (CanBufferProposal(proposal))
                {
                    _pendingProposals.Add(proposal);
                    return null;
                }
                return new(_audioCommands.Decide(proposal, null));
            }
            case 6:
            {
                var messageBody = _audioCommands.ReadOutput(6, output);
                if (messageBody.Length < 12)
                    throw new InvalidDataException("Truncated native Channel message");
                uint alias = BinaryPrimitives.ReadUInt32LittleEndian(messageBody[8..]);
                if (!_channelsByAlias.TryGetValue(alias, out var lease))
                    throw new InvalidDataException("Unowned native Channel message");
                lease.MessageOwner ??= _audioCommands.MessageOwner(output, lease.Alias, lease.OwnerId.Value);
                var delivery = lease.MessageOwner.Read(output);
                if (lease.Closing) return new(lease.MessageOwner.Release(delivery), () => _releasedClosingDelivery = true);

                if (lease.IsCompanion)
                {
                    var decoded = ProtocolHostCompanionCodec.Decode(Binding, delivery.Message.Payload.Span);
                    if (!_companionEvents.Writer.TryWrite(decoded))
                        throw new InvalidDataException("Native companion event budget exceeded");
                    return new(lease.MessageOwner.Release(delivery));
                }

                lease.Deliveries.Add(delivery.Lease, delivery);
                if (!lease.Messages.Writer.TryWrite(delivery))
                    throw new InvalidDataException("Native Channel message budget exceeded");
                break;
            }
            case 8:
            {
                var (alias, phase, reason) = _audioCommands.ReadPhase(output);
                if (phase == 1 && _openingLease is { Alias: 0 } opening)
                {
                    opening.Alias = alias;
                    _channelsByAlias[alias] = opening;
                    _openingLease = null;
                    break;
                }
                if (!_channelsByAlias.TryGetValue(alias, out var lease)) break;
                if (phase == 3)
                {
                    lease.Accepted = true;
                    if (lease.Closing) return new(_audioCommands.Close(alias, lease.OwnerId.Value));
                    lease.Ready.TrySetResult();
                }
                else if (phase is 4 or 5 or 6)
                {
                    lease.Closing = true;
                    lease.RemoteClosing = true;
                    lease.Messages.Writer.TryComplete();
                    lease.Properties.Writer.TryComplete();
                    lease.Ready.TrySetException(new IOException($"Native Channel ended with reason {reason}"));
                    if (phase is 4 or 6)
                    {
                        lease.Closed.TrySetResult();
                        if (lease.Deliveries.Count == 0) RemoveChannelReference(lease);
                    }
                }
                break;
            }
            case 10:
            {
                var (scope, id, reason) = _audioCommands.ReadNotice(output);
                if (scope != 2) break;
                var error = new IOException($"Native Channel failed with reason {reason}");
                if (_openingLease is { } opening && (opening.Alias == 0 || opening.Alias == id))
                {
                    _openingLease = null;
                    FailChannel(opening, error);
                    break;
                }
                if (id <= uint.MaxValue && _channelsByAlias.TryGetValue((uint)id, out var failed))
                    FailChannel(failed, error);
                break;
            }
            case 11:
            {
                var (source, revision, properties) = _audioCommands.ReadProperties(output);
                if (_channelsByAlias.TryGetValue(source, out var lease) && !lease.Closing)
                {
                    if (revision <= lease.PropertiesRevision) throw new InvalidDataException("Stale Channel properties");
                    lease.PropertiesRevision = revision;
                    lease.Properties.Writer.TryWrite(properties);
                }
                break;
            }
            case 12:
                _audioCommands.ReadOutput(12, output);
                break;
        }
        return null;
    }

    private void FailChannel(NativeChannelLease lease, Exception error)
    {
        lease.Closing = true;
        lease.Messages.Writer.TryComplete();
        lease.Properties.Writer.TryComplete();
        lease.Ready.TrySetException(error);
        lease.Closed.TrySetException(error);
        if (lease.Deliveries.Count == 0) RemoveChannelReference(lease);
    }

    private void RemoveChannelReference(NativeChannelLease lease)
    {
        if (lease.Alias != 0 && _channelsByAlias.TryGetValue(lease.Alias, out var current) && ReferenceEquals(current, lease))
            _channelsByAlias.Remove(lease.Alias);
        if (ReferenceEquals(_companionTx, lease)) _companionTx = null;
        if (ReferenceEquals(_companionRx, lease)) _companionRx = null;
    }

    internal ProtocolHostReceipt? ReleaseClosingChannelMessage() =>
        ReleaseClosingChannelMessage(out _);

    internal ProtocolHostReceipt? ReleaseClosingChannelMessage(out ulong deliveryLease)
    {
        foreach (var lease in _channelsByAlias.Values)
        {
            if (!lease.Closing || lease.Deliveries.Count == 0) continue;
            foreach (var delivery in lease.Deliveries.Values)
            {
                if (_inFlightReleaseLease == delivery.Lease) continue;
                deliveryLease = delivery.Lease;
                return ReleaseChannelMessage(lease, delivery);
            }
        }
        deliveryLease = 0;
        return null;
    }

    private ProtocolHostReceipt ReleaseChannelMessage(NativeChannelLease lease, ProtocolHostMessage.Delivery delivery) =>
        new(delivery.Owner.Release(delivery), () =>
        {
            _releasedClosingDelivery = true;
            lease.Deliveries.Remove(delivery.Lease);
            if (lease.Closed.Task.IsCompleted && lease.Deliveries.Count == 0)
                RemoveChannelReference(lease);
        });

    private async Task<bool> SendChannelAsync(NativeChannelLease lease, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireActiveChannel(lease);
            return await DriveAsync(_audioCommands.Send(lease.Alias, lease.OwnerId.Value, payload.Span),
                token, yieldOnBackpressure: true).ConfigureAwait(false);
        }
        finally { _commands.Release(); }
    }

    private void RequireActiveChannel(NativeChannelLease lease)
    {
        if (_closing || lease.Closing || !lease.Accepted || lease.Alias == 0 ||
            !_channelsByAlias.TryGetValue(lease.Alias, out var active) || !ReferenceEquals(active, lease) ||
            !IsCurrent(Binding))
            throw new IOException("Channel has closed");
    }

    private async Task ReleaseChannelAsync(NativeChannelLease lease)
    {
        bool waitClose = false;
        for (int retry = 0; retry < 200; retry++)
        {
            await _commands.WaitAsync().ConfigureAwait(false);
            try
            {
                lease.Closing = true;
                lease.Messages.Writer.TryComplete();
                lease.Properties.Writer.TryComplete();
                _waitingChannels.Remove(lease);
                if (ReferenceEquals(_openingLease, lease)) _openingLease = null;
                if (_closing || _failure is not null ||
                    _native.GetSnapshot().Phase is 7 or 8 or 9 or 10 or 11 ||
                    _state.Phase is ProtocolSessionPhase.Recovering or ProtocolSessionPhase.Revoked or ProtocolSessionPhase.Closed or ProtocolSessionPhase.Failed ||
                    _state.GetActivePathScopes().Count == 0 ||
                    lease.Alias == 0 ||
                    !_channelsByAlias.TryGetValue(lease.Alias, out var current) || !ReferenceEquals(current, lease))
                {
                    if (lease.Deliveries.Count == 0) RemoveChannelReference(lease);
                    lease.Closed.TrySetResult();
                    return;
                }
                waitClose = true;
                if (lease.Closed.Task.IsCompleted || lease.RemoteClosing || !lease.Accepted)
                {
                    await DriveAsync([], default).ConfigureAwait(false);
                    break;
                }
                try
                {
                    if (await DriveAsync(_audioCommands.Close(lease.Alias, lease.OwnerId.Value), default, yieldOnBackpressure: true).ConfigureAwait(false))
                        break;
                }
                catch (ProtocolException error) when (error.Status == NativeStatus.WrongState)
                {
                    await DriveAsync([], default).ConfigureAwait(false);
                    if (_closing || _failure is not null || _native.GetSnapshot().Phase is 7 or 8 or 9 or 10 or 11 ||
                        _state.Phase != ProtocolSessionPhase.Authenticated || _state.GetActivePathScopes().Count == 0)
                    {
                        if (lease.Deliveries.Count == 0) RemoveChannelReference(lease);
                        lease.Closed.TrySetResult();
                        return;
                    }
                    break;
                }
                catch (ProtocolException error) when (error.Status == NativeStatus.AuthenticationFailed)
                {
                    RemoveChannelReference(lease);
                    lease.Closed.TrySetResult();
                    return;
                }
            }
            finally { _commands.Release(); }
            await Task.Delay(5).ConfigureAwait(false);
        }
        if (waitClose)
            await lease.Closed.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
    }

    private void UpdatePendingClosingDeliveriesFlag()
    {
        _hasPendingClosingDeliveries = _channelsByAlias.Values.Any(item => item.Closing && item.Deliveries.Count > 0);
    }

    private void CompleteClosingChannelsIfNoActivePaths()
    {
        if (!_closing && _failure is null &&
            _native.GetSnapshot().Phase is not (7 or 8 or 9 or 10 or 11) &&
            _state.Phase is not (ProtocolSessionPhase.Recovering or ProtocolSessionPhase.Revoked or ProtocolSessionPhase.Closed or ProtocolSessionPhase.Failed) &&
            _state.GetActivePathScopes().Count > 0)
        {
            UpdatePendingClosingDeliveriesFlag();
            return;
        }
        foreach (var lease in _channelsByAlias.Values.ToArray())
        {
            if (!lease.Closing) continue;
            if (lease.Deliveries.Count == 0) RemoveChannelReference(lease);
            lease.Closed.TrySetResult();
        }
        UpdatePendingClosingDeliveriesFlag();
    }

    private async Task ReceiveChannelMessageAsync(NativeChannelLease lease, ProtocolHostMessage.Delivery delivery, CancellationToken token)
    {
        for (int retry = 0; retry < 200; retry++)
        {
            await _commands.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_closing || (lease.Closing && !lease.RemoteClosing) || !_channelsByAlias.TryGetValue(lease.Alias, out var current) || !ReferenceEquals(current, lease))
                    throw new IOException("Channel has closed");
                if (!lease.Deliveries.ContainsKey(delivery.Lease))
                    return;
                var release = ReleaseChannelMessage(lease, delivery);
                _inFlightReleaseLease = delivery.Lease;
                try
                {
                    if (await DriveAsync(release.Command, _closing ? CancellationToken.None : _stop.Token, yieldOnBackpressure: true).ConfigureAwait(false))
                    {
                        release.Accepted?.Invoke();
                        return;
                    }
                }
                finally { _inFlightReleaseLease = null; }
            }
            finally { _commands.Release(); }
            await Task.Delay(5, token).ConfigureAwait(false);
        }
        throw new IOException("Native Channel message release backpressure did not clear");
    }

    private async Task CloseAllChannelsBeforeStopAsync()
    {
        if (_openingLease is { } opening)
        {
            _openingLease = null;
            opening.Closing = true;
            opening.Ready.TrySetCanceled();
            opening.Closed.TrySetResult();
        }
        foreach (var waiting in _waitingChannels)
        {
            waiting.Closing = true;
            waiting.Messages.Writer.TryComplete();
            waiting.Properties.Writer.TryComplete();
            waiting.Ready.TrySetCanceled();
            waiting.Closed.TrySetResult();
        }
        _waitingChannels.Clear();

        foreach (var lease in _channelsByAlias.Values)
        {
            lease.Closing = true;
            lease.Messages.Writer.TryComplete();
            lease.Properties.Writer.TryComplete();
            lease.Ready.TrySetCanceled();
        }

        if (_pendingProposals.Count > 0)
        {
            var pending = _pendingProposals.ToArray();
            _pendingProposals.Clear();
            foreach (var proposal in pending)
                await DriveAsync(_audioCommands.Decide(proposal, null), default).ConfigureAwait(false);
        }
    }

    private void ClearAllChannelsAfterStop()
    {
        foreach (var lease in _channelsByAlias.Values)
            lease.Closed.TrySetResult();
        _channelsByAlias.Clear();
        _companionTx = null;
        _companionRx = null;
    }

    private sealed class NativeChannelLease(
        ProtocolIntegrationSession session,
        BusinessInstanceId ownerId,
        ExecutionGeneration generation,
        ChannelId channel,
        ChannelFlowDirection direction,
        string wireService,
        string wireVersion,
        string wirePurpose,
        byte wireDirections,
        IReadOnlyList<string> allowedProviders,
        bool isCompanion)
        : IChannelMessageLease
    {
        private readonly object _releaseGate = new();
        private Task? _release;
        public BusinessInstanceId OwnerId => ownerId;
        public SessionId SessionId => session.Binding.SessionId;
        public ChannelId ChannelId => channel;
        public ExecutionGeneration Generation => generation;
        internal string WireService => wireService;
        internal string WireVersion => wireVersion;
        internal string WirePurpose => wirePurpose;
        internal byte WireDirections => wireDirections;
        internal IReadOnlyList<string> AllowedProviders => allowedProviders;
        internal bool IsCompanion => isCompanion;
        internal uint Alias;
        internal bool Accepted, Closing, RemoteClosing;
        internal ulong PropertiesRevision;
        internal ProtocolHostMessage? MessageOwner;
        internal readonly Dictionary<ulong, ProtocolHostMessage.Delivery> Deliveries = [];
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<ProtocolHostMessage.Delivery> Messages = System.Threading.Channels.Channel.CreateBounded<ProtocolHostMessage.Delivery>(32);
        internal readonly Channel<ChannelProperties> Properties = System.Threading.Channels.Channel.CreateBounded<ChannelProperties>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

        public async Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            if (direction == ChannelFlowDirection.ReceiveOnly)
                throw new InvalidOperationException("Receive-only Channel");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (!await session.SendChannelAsync(this, payload, timeout.Token).ConfigureAwait(false))
                await Task.Delay(10, timeout.Token).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            if (direction == ChannelFlowDirection.SendOnly)
                throw new InvalidOperationException("Send-only Channel");
            await foreach (var message in ReceiveMessagesAsync(token).ConfigureAwait(false))
                yield return message.Payload;
        }

        public async IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken token)
        {
            if (direction == ChannelFlowDirection.SendOnly)
                throw new InvalidOperationException("Send-only Channel");
            await foreach (var delivery in Messages.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await session.ReceiveChannelMessageAsync(this, delivery, token).ConfigureAwait(false);
                yield return delivery.Message;
            }
        }

        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) =>
            session.SubmitAsync(() =>
            {
                session.RequireActiveChannel(this);
                return session._audioCommands.UpdateProperties(Alias, OwnerId.Value, properties);
            }, token);

        public IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync(CancellationToken token) =>
            Properties.Reader.ReadAllAsync(token);

        public Task ReleaseAsync(CancellationToken token)
        {
            lock (_releaseGate)
                return (_release ??= session.ReleaseChannelAsync(this)).WaitAsync(token);
        }
    }
}
#endif
