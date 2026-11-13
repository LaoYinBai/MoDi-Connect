using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolUsageHandoffTests
{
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
}
