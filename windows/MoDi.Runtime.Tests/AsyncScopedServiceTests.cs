using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public interface IOwnedAsyncCounter
{
    Task<int> ReadAsync(CancellationToken token);
    ValueTask<int> ReadValueAsync(CancellationToken token);
}

public sealed class AsyncScopedServiceTests
{
    private static readonly CapabilityId Counter = CapabilityId.Parse("test.async-counter");

    [Fact]
    public async Task Release_waits_for_in_flight_Task_and_rejects_its_late_result_and_new_calls()
    {
        var resume = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await Create(_ => resume.Task);
        var cached = fixture.Lease.Service;
        var pending = cached.ReadAsync(CancellationToken.None);
        var release = fixture.Lease.DisposeAsync().AsTask();
        Assert.False(release.IsCompleted);
        Assert.Equal(0, fixture.Cleanups);
        Assert.Throws<ServiceAccessException>(() => { _ = cached.ReadAsync(CancellationToken.None); });
        resume.SetResult(42);
        await Assert.ThrowsAsync<ServiceAccessException>(() => pending);
        await release.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Cleanups);
        await fixture.Reader.StopAsync(CancellationToken.None);
        await fixture.Owner.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Owner_stop_cancels_the_actual_operation_before_binding_cleanup()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = await Create(async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return 0; });
        var pending = fixture.Lease.Service.ReadAsync(CancellationToken.None);
        await entered.Task;
        var stop = fixture.Reader.StopAsync(CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fixture.Cleanups);
        await fixture.Owner.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ValueTask_result_and_original_error_are_observed_without_wrapping_or_early_release()
    {
        var fixture = await Create(_ => Task.FromResult(42));
        Assert.Equal(42, await fixture.Lease.Service.ReadValueAsync(CancellationToken.None));
        await fixture.Lease.DisposeAsync();
        await fixture.Reader.StopAsync(CancellationToken.None); await fixture.Owner.StopAsync(CancellationToken.None);
        var failure = await Create(_ => Task.FromException<int>(new IOException("actual service error")));
        var error = await Assert.ThrowsAsync<IOException>(() => failure.Lease.Service.ReadAsync(CancellationToken.None));
        Assert.Equal("actual service error", error.Message);
        await failure.Lease.DisposeAsync();
        await failure.Reader.StopAsync(CancellationToken.None); await failure.Owner.StopAsync(CancellationToken.None);
    }

    private static async Task<Fixture> Create(Func<CancellationToken, Task<int>> read)
    {
        var fixture = new Fixture(); var registry = new ScopedServiceRegistry();
        var provider = PluginDependencyGraphTests.Manifest("test.async-provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), fixture.Owner).Publish<IOwnedAsyncCounter>(Counter, context =>
        {
            ((IServiceBindingContext)context).Resources.Defer(() => { fixture.Cleanups++; return ValueTask.CompletedTask; });
            return new CounterService(read);
        });
        var consumer = PluginDependencyGraphTests.Manifest("test.async-consumer") with { ServiceDependencies = [new(Counter, "*")] };
        fixture.Lease = await registry.BindConsumer(consumer, PluginInstanceId.New(), fixture.Reader)
            .AcquireAsync<IOwnedAsyncCounter>(Counter, CancellationToken.None);
        return fixture;
    }
    private sealed class Fixture
    {
        public OwnedResourceScope Owner = new(), Reader = new();
        public IServiceLease<IOwnedAsyncCounter> Lease = null!;
        public int Cleanups;
    }
    private sealed class CounterService(Func<CancellationToken, Task<int>> read) : IOwnedAsyncCounter
    {
        public Task<int> ReadAsync(CancellationToken token) => read(token);
        public ValueTask<int> ReadValueAsync(CancellationToken token) => new(read(token));
    }
}
