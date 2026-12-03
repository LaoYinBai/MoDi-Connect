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
    private AudioReceiveLease? _audio;
    private readonly ProtocolHostAudioChannel _audioCommands;

    public async Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IResourceScope resources, CancellationToken token)
    {
        if (channel.Value != "audio/primary" || purpose.Value != ProtocolHostCapabilities.AudioReceive ||
            direction != ChannelFlowDirection.ReceiveOnly)
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_HOST");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var lease = new AudioReceiveLease(this, request, channel);
        await _commands.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            if (!IsCurrent(Binding) || request.Scope is not BusinessScope.PeerScope scope ||
                scope.PeerId != Binding.ExpectedPeer || owner.Value == Guid.Empty || request.Id.Value == Guid.Empty)
                throw new InvalidOperationException("Audio Channel has no current authorization");
            if (_audio is not null) throw new InvalidOperationException("An audio Channel is already bound");
            _audio = lease;
        }
        finally { _commands.Release(); }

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

    internal ProtocolHostReceipt? ObserveChannel(ushort opcode, byte[] output)
    {
        var lease = _audio;
        switch (opcode)
        {
            case 5:
                var proposal = _audioCommands.ReadProposal(output);
                if (lease is not null && lease.Alias == 0 && !lease.Closing &&
                    proposal.MatchesAudio && IsCurrent(Binding))
                {
                    lease.Alias = proposal.Alias;
                    return new(_audioCommands.Decide(proposal, lease.OwnerId.Value));
                }
                return new(_audioCommands.Decide(proposal, null));
            case 6:
                var messageBody = _audioCommands.ReadOutput(6, output);
                if (lease is null || messageBody.Length < 12 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(messageBody[8..]) != lease.Alias)
                    throw new InvalidDataException("Unowned native audio message");
                lease.MessageOwner ??= _audioCommands.MessageOwner(output, lease.Alias, lease.OwnerId.Value);
                var delivery = lease.MessageOwner.Read(output);
                if (lease.Closing) return new(lease.MessageOwner.Release(delivery));
                lease.Deliveries.Add(delivery.Lease, delivery);
                if (!lease.Messages.Writer.TryWrite(delivery))
                    throw new InvalidDataException("Native audio message budget exceeded");
                break;
            case 8:
                var (alias, phase, reason) = _audioCommands.ReadPhase(output);
                if (lease is null || lease.Alias != alias) break;
                if (phase == 3 && !lease.Closing) lease.Ready.TrySetResult();
                if (phase is 4 or 5 or 6)
                {
                    lease.Closing = true;
                    lease.RemoteClosing = true;
                    lease.Messages.Writer.TryComplete();
                    lease.Properties.Writer.TryComplete();
                    lease.Ready.TrySetException(new IOException($"Native audio Channel ended with reason {reason}"));
                    if (phase is 4 or 6)
                    {
                        lease.Closed.TrySetResult();
                        if (lease.Deliveries.Count == 0) _audio = null;
                    }
                }
                break;
            case 11:
                var (source, revision, properties) = _audioCommands.ReadProperties(output);
                if (lease is not null && lease.Alias == source && !lease.Closing)
                {
                    if (revision <= lease.PropertiesRevision) throw new InvalidDataException("Stale Channel properties");
                    lease.PropertiesRevision = revision;
                    lease.Properties.Writer.TryWrite(properties);
                }
                break;
            case 12:
                _audioCommands.ReadOutput(12, output);
                break;
        }
        return null;
    }

    internal ProtocolHostReceipt? ReleaseClosingAudioMessage()
    {
        if (_audio is not { Closing: true } lease || lease.Deliveries.Count == 0) return null;
        var delivery = lease.Deliveries.Values.First();
        return ReleaseAudioMessage(lease, delivery);
    }

    private ProtocolHostReceipt ReleaseAudioMessage(AudioReceiveLease lease, ProtocolHostMessage.Delivery delivery) =>
        new(delivery.Owner.Release(delivery), () =>
        {
            lease.Deliveries.Remove(delivery.Lease);
            if (lease.Closed.Task.IsCompletedSuccessfully && lease.Deliveries.Count == 0 && ReferenceEquals(_audio, lease))
                _audio = null;
        });

    private async Task ReleaseAudioAsync(AudioReceiveLease lease)
    {
        await _commands.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_audio, lease)) return;
            lease.Closing = true;
            lease.Messages.Writer.TryComplete();
            lease.Properties.Writer.TryComplete();
            if (_closing || _failure is not null) return;
            if (lease.Alias == 0)
            {
                _audio = null;
                return;
            }
            await DriveAsync(lease.Closed.Task.IsCompleted || lease.RemoteClosing
                ? [] : _audioCommands.Close(lease.Alias, lease.OwnerId.Value), default).ConfigureAwait(false);
        }
        finally { _commands.Release(); }
        await lease.Closed.Task.WaitAsync(TimeSpan.FromSeconds(30), _stop.Token).ConfigureAwait(false);
    }

    private async Task ReceiveAudioMessageAsync(AudioReceiveLease lease, ProtocolHostMessage.Delivery delivery, CancellationToken token)
    {
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closing || lease.Closing || !ReferenceEquals(_audio, lease))
                throw new IOException("Audio Channel has closed");
            var release = ReleaseAudioMessage(lease, delivery);
            await DriveAsync(release.Command, _stop.Token).ConfigureAwait(false);
            release.Accepted?.Invoke();
        }
        finally { _commands.Release(); }
    }

    private sealed class AudioReceiveLease(ProtocolIntegrationSession session, BusinessInstanceRequest request, ChannelId channel)
        : IChannelMessageLease
    {
        private readonly object _releaseGate = new();
        private Task? _release;
        public BusinessInstanceId OwnerId => request.Id;
        public SessionId SessionId => session.Binding.SessionId;
        public ChannelId ChannelId => channel;
        public ExecutionGeneration Generation => request.Generation;
        internal uint Alias;
        internal bool Closing, RemoteClosing;
        internal ulong PropertiesRevision;
        internal ProtocolHostMessage? MessageOwner;
        internal readonly Dictionary<ulong, ProtocolHostMessage.Delivery> Deliveries = [];
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Channel<ProtocolHostMessage.Delivery> Messages = System.Threading.Channels.Channel.CreateBounded<ProtocolHostMessage.Delivery>(32);
        internal readonly Channel<ChannelProperties> Properties = System.Threading.Channels.Channel.CreateBounded<ChannelProperties>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) =>
            Task.FromException(new InvalidOperationException("Receive-only Channel"));

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var message in ReceiveMessagesAsync(token).ConfigureAwait(false))
                yield return message.Payload;
        }

        public async IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var delivery in Messages.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await session.ReceiveAudioMessageAsync(this, delivery, token).ConfigureAwait(false);
                yield return delivery.Message;
            }
        }

        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) =>
            session.SubmitAsync(() =>
            {
                if (Closing || !ReferenceEquals(session._audio, this)) throw new IOException("Audio Channel has closed");
                return session._audioCommands.UpdateProperties(Alias, OwnerId.Value, properties);
            }, token);

        public IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync(CancellationToken token) =>
            Properties.Reader.ReadAllAsync(token);

        public Task ReleaseAsync(CancellationToken token)
        {
            lock (_releaseGate)
                return (_release ??= session.ReleaseAudioAsync(this)).WaitAsync(token);
        }
    }
}
#endif
