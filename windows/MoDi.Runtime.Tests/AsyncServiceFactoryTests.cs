using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class AsyncServiceFactoryTests
{
    private static readonly CapabilityId Capability = CapabilityId.Parse("test.async-factory");
    private static PluginManifest Provider() => PluginDependencyGraphTests.Manifest("test.async-provider") with { ProvidedServices = [new(Capability, "0.1.0")] };
    private static PluginManifest Consumer() => PluginDependencyGraphTests.Manifest("test.async-consumer") with { ServiceDependencies = [new(Capability, "^0.1.0")] };
    private sealed class Counter : ITestCounter { public int Read() => 42; }
    [Fact]
    public async Task Async_factory_is_lazy_and_pending_creation_does_not_hold_registry_lock_or_escape_before_completion()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0; var cleanups = 0; var reader = PluginInstanceId.New();
        registry.BindPublisher(Provider(), PluginInstanceId.New(), owner).PublishAsyncFactory<ITestCounter>(Capability, async (context, token) => {
            Interlocked.Increment(ref calls); context.Resources.Defer(() => { Interlocked.Increment(ref cleanups); return ValueTask.CompletedTask; });
            if (context.InstanceId == reader) { entered.TrySetResult(); await finish.Task.WaitAsync(token); }
            return new Counter();
        });
        Assert.Equal(0, calls);
        var first = registry.BindConsumer(Consumer(), reader, a).AcquireAsync<ITestCounter>(Capability, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(first.IsCompleted);
        var second = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), b).AcquireAsync<ITestCounter>(Capability, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, second.Service.Read()); finish.SetResult(); var one = await first;
        await one.DisposeAsync(); Assert.Equal(1, cleanups); Assert.Equal(42, second.Service.Read());
        await second.DisposeAsync(); await a.StopAsync(default); await b.StopAsync(default); await owner.StopAsync(default); Assert.Equal(2, cleanups);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_stop_cancels_factory_and_waits_for_actual_binding_cleanup(bool stopProvider)
    {
        var registry = new ScopedServiceRegistry(); var provider = new OwnedResourceScope(); var consumer = new OwnedResourceScope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.BindPublisher(Provider(), PluginInstanceId.New(), provider).PublishAsyncFactory<ITestCounter>(Capability, async (context, token) => {
            context.Resources.Defer(async () => { cleanup.TrySetResult(); await finish.Task; }); entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token); return new Counter();
        });
        var acquiring = registry.BindConsumer(Consumer(), PluginInstanceId.New(), consumer).AcquireAsync<ITestCounter>(Capability, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var stopping = (stopProvider ? provider : consumer).StopAsync(default);
        await cleanup.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(stopping.IsCompleted); Assert.False(acquiring.IsCompleted);
        finish.SetResult(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring); await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        await provider.StopAsync(default); await consumer.StopAsync(default);
    }
    [Fact]
    public async Task Caller_cancel_during_factory_cannot_return_a_late_service_and_cleanup_failure_is_not_hidden()
    {
        var registry = new ScopedServiceRegistry(); var provider = new OwnedResourceScope(); var consumer = new OwnedResourceScope(); using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.BindPublisher(Provider(), PluginInstanceId.New(), provider).PublishAsyncFactory<ITestCounter>(Capability, async (context, token) => {
            context.Resources.Defer(() => ValueTask.FromException(new IOException("Synthetic cleanup failure"))); entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token); return new Counter();
        });
        var acquiring = registry.BindConsumer(Consumer(), PluginInstanceId.New(), consumer).AcquireAsync<ITestCounter>(Capability, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel();
        await Assert.ThrowsAsync<AggregateException>(() => acquiring);
        await Assert.ThrowsAsync<AggregateException>(() => consumer.StopAsync(default)); await Assert.ThrowsAsync<AggregateException>(() => provider.StopAsync(default));
    }
    [Fact]
    public async Task Provider_revoked_while_factory_is_suspended_cannot_grant_late_service()
    {
        var registry = new ScopedServiceRegistry(); var provider = new OwnedResourceScope(); var reader = new OwnedResourceScope(); var id = PluginInstanceId.New();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var cleaned = false;
        registry.BindPublisher(Provider(), id, provider).PublishAsyncFactory<ITestCounter>(Capability, async (context, token) => {
            context.Resources.Defer(() => { cleaned = true; return ValueTask.CompletedTask; }); entered.SetResult(); await finish.Task.WaitAsync(token); return new Counter();
        });
        var acquire = registry.BindConsumer(Consumer(), PluginInstanceId.New(), reader).AcquireAsync<ITestCounter>(Capability, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); registry.RevokeProvider(id); finish.SetResult();
        await Assert.ThrowsAsync<ServiceAccessException>(() => acquire); Assert.True(cleaned); Assert.Equal(0, reader.PendingCleanupCount);
        await reader.StopAsync(default); await provider.StopAsync(default);
    }
    [Fact]
    public async Task Async_factory_does_not_bypass_native_management_contract_guard()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope();
        var publisher = registry.BindPublisher(Provider(), PluginInstanceId.New(), owner);
        var error = Assert.Throws<ServiceAccessException>(() => publisher.PublishAsyncFactory<IPluginImportCommands>(Capability,
            (_, _) => throw new Exception("Factory must not execute during registration")));
        Assert.Equal(PluginFailureCode.Unauthorized, error.Code); await owner.StopAsync(default);
    }
}
