using MoDi.App.Contracts.Transports;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolUsageHandoffTests
{
    [Fact]
    public async Task Binding_rejects_active_provisional_reader_and_foreign_usage_then_transfers_once()
    {
        var local = PeerId.Parse("local");
        var remote = PeerId.Parse("remote");
        var connection = ConnectionId.New();
        var owner = PluginInstanceId.New();
        var old = new Provisional(new(local, remote, connection, ExecutionGeneration.From(7), false));
        var binding = new ProtocolSessionBinding(local, remote, SessionId.Parse("bound"), connection, ExecutionGeneration.From(1));
        var session = new Session(binding);
        var use = new Bound(binding, owner, old.Descriptor);
        int binds = 0, closes = 0;
        var admission = new ProtocolAdmissionHandoff(old, owner, remote, () => true,
            (usage, _) => { Assert.Same(use, usage); binds++; return Task.FromResult<IProtocolSessionLease>(session); },
            () => { closes++; return Task.CompletedTask; });
        await Assert.ThrowsAsync<InvalidOperationException>(() => admission.BindSessionAsync(binding, use, default));
        old.IsActive = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            admission.BindSessionAsync(binding, use with { OwnerId = PluginInstanceId.New() }, default));
        Assert.Same(session, await admission.BindSessionAsync(binding, use, default));
        Assert.False(admission.IsCurrent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => admission.BindSessionAsync(binding, use, default));
        await admission.CloseAsync(default);
        Assert.Equal(1, binds);
        Assert.Equal(0, closes);
    }

    [Fact]
    public async Task Native_cleanup_can_retry_a_failed_final_release_without_reopening_the_usage()
    {
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int releases = 0;
        var use = new ProtocolUsageHandoff((_, _) => throw new InvalidOperationException());
        await use.TransferAsync((_, _) => throw new InvalidOperationException(),
            _ => ++releases == 1 ? firstRelease.Task : Task.CompletedTask, default);
        var first = use.ReleaseAsync();
        var duplicate = use.ReleaseAsync();
        Assert.Same(first, duplicate);
        firstRelease.SetException(new IOException("Synthetic release failure"));
        await Assert.ThrowsAsync<IOException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => use.SendAsync(new byte[] { 1 }, default));
        await use.ReleaseAsync();
        await use.ReleaseAsync();
        Assert.Equal(2, releases);
    }

    [Fact]
    public async Task Handoff_waits_for_the_provisional_write_before_using_the_new_owner()
    {
        var releaseWrite = new TaskCompletionSource<TransportSendReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        int finalWrites = 0;
        int releases = 0;
        var use = new ProtocolUsageHandoff((_, _) => releaseWrite.Task);
        var oldWrite = use.SendAsync(new byte[] { 1 }, default);
        var transfer = use.TransferAsync((data, _) =>
        {
            finalWrites++;
            return Task.FromResult(new TransportSendReceipt(data.Length));
        }, _ => { releases++; return Task.CompletedTask; }, default);
        Assert.False(transfer.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => use.SendAsync(new byte[] { 2 }, default));
        releaseWrite.SetResult(new(1));
        await oldWrite;
        await transfer;
        Assert.Equal(1, (await use.SendAsync(new byte[] { 3 }, default)).BytesTransferred);
        Assert.Equal(1, finalWrites);
        await use.ReleaseAsync();
        await use.ReleaseAsync();
        Assert.Equal(1, releases);
    }

    private sealed class Provisional(ProtocolAdmissionBinding binding) : IProtocolAdmissionUsage
    {
        public ProtocolAdmissionBinding Binding => binding;
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("community.test"), TransportDeliveryMode.Message, 1200);
        public bool IsActive { get; set; } = true;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed record Bound(ProtocolSessionBinding Binding, PluginInstanceId OwnerId, TransportProviderDescriptor Descriptor)
        : IProtocolConnectionUsage
    {
        public bool IsActive => true;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => throw new NotSupportedException();
        public Task ReleaseAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Session(ProtocolSessionBinding binding) : IProtocolSessionLease
    {
        public ProtocolSessionSnapshot GetSnapshot() => new(binding, ProtocolSessionPhase.Authenticated, []);
        public IAsyncEnumerable<ProtocolSessionSnapshot> WatchAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<MoDi.App.Contracts.Channels.IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request,
            ChannelId channel, CapabilityId purpose, MoDi.App.Contracts.Channels.ChannelFlowDirection direction,
            IResourceScope resources, CancellationToken token) => throw new NotSupportedException();
        public Task CloseAsync(CancellationToken token) => Task.CompletedTask;
    }
}
