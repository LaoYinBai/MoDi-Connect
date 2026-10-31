using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public interface IOwnedSequence { IAsyncEnumerable<int> Read(CancellationToken token); }

public sealed class StreamScopedServiceTests
{
    [Fact]
    public async Task Stream_is_cold_and_cached_stream_cannot_start_after_lease_release()
    {
        var factoryCalls = 0;
        var fixture = await Create(token => { factoryCalls++; return One(token); });
        var cached = fixture.Lease.Service.Read(CancellationToken.None);
        Assert.Equal(0, factoryCalls);
        await using (var iterator = cached.GetAsyncEnumerator())
        { Assert.True(await iterator.MoveNextAsync()); Assert.Equal(42, iterator.Current); }
        Assert.Equal(1, factoryCalls);
        await fixture.Lease.DisposeAsync();
        await using (var stale = cached.GetAsyncEnumerator())
            await Assert.ThrowsAsync<ServiceAccessException>(async () => { await stale.MoveNextAsync(); });
        Assert.Equal(1, factoryCalls);
        await fixture.Reader.StopAsync(CancellationToken.None); await fixture.Owner.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Release_waits_for_actual_iterator_cleanup_after_requesting_cancel()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Source([EnumeratorCancellation] CancellationToken token)
        {
            try { yield return 42; entered.SetResult(); await Task.Delay(Timeout.Infinite, token); }
            finally { cleaning.SetResult(); await finish.Task; }
        }
        var fixture = await Create(Source);
        var read = Task.Run(async () => { await foreach (var _ in fixture.Lease.Service.Read(CancellationToken.None)) { } });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var release = fixture.Lease.DisposeAsync().AsTask();
        await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { Assert.False(release.IsCompleted); Assert.Equal(0, fixture.Cleanups); }
        finally { finish.SetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Cleanups);
        await fixture.Reader.StopAsync(CancellationToken.None); await fixture.Owner.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Failed_iterator_disposal_remains_failed_on_lease_and_parent_stop()
    {
        var fixture = await Create(_ => new FailedDisposal());
        await Assert.ThrowsAsync<IOException>(async () => { await foreach (var _ in fixture.Lease.Service.Read(CancellationToken.None)) { } });
        await Assert.ThrowsAsync<AggregateException>(() => fixture.Lease.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<AggregateException>(() => fixture.Reader.StopAsync(CancellationToken.None));
        Assert.Equal(ResourceScopeState.Failed, fixture.Reader.State);
        await Assert.ThrowsAsync<AggregateException>(() => fixture.Owner.StopAsync(CancellationToken.None));
    }

    private static async IAsyncEnumerable<int> One([EnumeratorCancellation] CancellationToken token)
    { token.ThrowIfCancellationRequested(); yield return 42; await Task.CompletedTask; }
    private sealed class FailedDisposal : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        public int Current => 0;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken token = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);
        public ValueTask DisposeAsync() => ValueTask.FromException(new IOException("iterator cleanup failed"));
    }
    private sealed class Fixture
    {
        public OwnedResourceScope Owner = new(), Reader = new();
        public IServiceLease<IOwnedSequence> Lease = null!;
        public int Cleanups;
    }
    private sealed class Sequence(Func<CancellationToken, IAsyncEnumerable<int>> read) : IOwnedSequence
    { public IAsyncEnumerable<int> Read(CancellationToken token) => read(token); }
    private static async Task<Fixture> Create(Func<CancellationToken, IAsyncEnumerable<int>> read)
    {
        var f = new Fixture(); var registry = new ScopedServiceRegistry(); var cap = CapabilityId.Parse("test.sequence");
        var provider = PluginDependencyGraphTests.Manifest("test.stream-provider") with { ProvidedServices = [new(cap, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), f.Owner).Publish<IOwnedSequence>(cap, context =>
        {
            ((IServiceBindingContext)context).Resources.Defer(() => { f.Cleanups++; return ValueTask.CompletedTask; }); return new Sequence(read);
        });
        var consumer = PluginDependencyGraphTests.Manifest("test.stream-consumer") with { ServiceDependencies = [new(cap, "*")] };
        f.Lease = await registry.BindConsumer(consumer, PluginInstanceId.New(), f.Reader).AcquireAsync<IOwnedSequence>(cap, CancellationToken.None);
        return f;
    }
}
