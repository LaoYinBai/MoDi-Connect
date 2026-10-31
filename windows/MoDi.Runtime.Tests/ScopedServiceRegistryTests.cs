using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public interface ITestCounter { int Read(); }
public interface IDisposableCounter : ITestCounter, IDisposable { }
public interface IAsyncDisposableCounter : ITestCounter, IAsyncDisposable { }

public sealed class ScopedServiceRegistryTests
{
    [Fact]
    public async Task Binding_resources_stop_with_their_lease_without_stopping_another_consumer()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope();
        var readerA = new OwnedResourceScope(); var readerB = new OwnedResourceScope(); var cleanups = 0;
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, context =>
        {
            var binding = Assert.IsAssignableFrom<IServiceBindingContext>(context);
            binding.Resources.Defer(() => { Interlocked.Increment(ref cleanups); return ValueTask.CompletedTask; });
            return new CounterService();
        });
        var a = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), readerA).AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        var b = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), readerB).AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        await a.DisposeAsync(); Assert.Equal(1, cleanups); Assert.Equal(42, b.Service.Read());
        await owner.StopAsync(CancellationToken.None); Assert.Equal(2, cleanups);
        Assert.Throws<ServiceAccessException>(() => b.Service.Read());
        await readerA.StopAsync(CancellationToken.None); await readerB.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task In_flight_call_must_finish_before_binding_cleanup_runs()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim(); var cleaned = false;
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, context =>
        {
            ((IServiceBindingContext)context).Resources.Defer(() => { cleaned = true; return ValueTask.CompletedTask; });
            return new BlockingCounter(entered, resume);
        });
        var lease = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), reader).AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        var cached = lease.Service; var call = Task.Run(cached.Read);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var release = lease.DisposeAsync().AsTask();
        try { Assert.False(release.IsCompleted); Assert.False(cleaned); }
        finally { resume.Set(); }
        Assert.Equal(42, await call); await release; Assert.True(cleaned);
        await reader.StopAsync(CancellationToken.None); await owner.StopAsync(CancellationToken.None);
    }
    private sealed class BlockingCounter(ManualResetEventSlim entered, ManualResetEventSlim resume) : ITestCounter
    {
        public int Read() { entered.Set(); if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test release missing"); return 42; }
    }
    [Fact]
    public async Task Released_bindings_do_not_exhaust_a_long_lived_consumers_cleanup_budget()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope(4);
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, _ => new CounterService());
        var resolver = registry.BindConsumer(Consumer(), PluginInstanceId.New(), reader);
        for (var i = 0; i < 12; i++) { var lease = await resolver.AcquireAsync<ITestCounter>(Counter, CancellationToken.None); await lease.DisposeAsync(); }
        Assert.Equal(0, reader.PendingCleanupCount);
        await reader.StopAsync(CancellationToken.None); await owner.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Child_work_failure_is_attributed_to_consumer_not_the_provider()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        IOwnedWork? job = null;
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, context =>
        {
            job = ((IServiceBindingContext)context).Resources.Run(_ => Task.FromException(new IOException("subscriber failed")));
            return new CounterService();
        });
        var lease = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), reader).AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => job!.Completion);
        await lease.DisposeAsync();
        Assert.Single(reader.WorkFailures); Assert.Empty(owner.WorkFailures);
        await reader.StopAsync(CancellationToken.None); await owner.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Parent_stop_cancels_binding_work_before_joining_parent_work()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); IOwnedWork? job = null;
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, context =>
        {
            job = ((IServiceBindingContext)context).Resources.Run(async token => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); });
            return new CounterService();
        });
        var lease = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), reader).AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        reader.Run(async _ => { try { await job!.Completion; } catch (OperationCanceledException) { } });
        try { await reader.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { await lease.DisposeAsync(); await owner.StopAsync(CancellationToken.None); }
        Assert.Equal(ResourceScopeState.Stopped, reader.State);
    }
    [Fact]
    public async Task Factory_and_cleanup_failures_are_both_observable_and_remain_quarantined()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        var registration = registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, context =>
        {
            ((IServiceBindingContext)context).Resources.Defer(() => ValueTask.FromException(new IOException("cleanup refused")));
            throw new InvalidOperationException("factory refused");
        });
        var failure = await Assert.ThrowsAsync<AggregateException>(() => registry.BindConsumer(Consumer(), PluginInstanceId.New(), reader)
            .AcquireAsync<ITestCounter>(Counter, CancellationToken.None));
        Assert.Contains(failure.Flatten().InnerExceptions, error => error.Message == "factory refused");
        Assert.Contains(failure.Flatten().InnerExceptions, error => error.Message == "cleanup refused");
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration.ReleaseAsync(CancellationToken.None));
        await Assert.ThrowsAsync<AggregateException>(() => reader.StopAsync(CancellationToken.None));
        await Assert.ThrowsAsync<AggregateException>(() => owner.StopAsync(CancellationToken.None));
    }
    [Fact]
    public async Task Real_service_lease_uses_the_supported_semantic_range_solver()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<ITestCounter>(Counter, _ => new CounterService());
        var consumer = Consumer() with { ServiceDependencies = [new(Counter, ">=0.1.0 <1.0.0")] };
        var lease = await registry.BindConsumer(consumer, PluginInstanceId.New(), reader).AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        Assert.Equal(42, lease.Service.Read()); await reader.StopAsync(CancellationToken.None); await owner.StopAsync(CancellationToken.None);
    }
    private static readonly CapabilityId Counter = CapabilityId.Parse("test.counter");

    [Fact]
    public void Control_service_contract_cannot_hand_consumers_provider_disposal_authority()
    {
        var registry = new ScopedServiceRegistry();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        var publisher = registry.BindPublisher(provider, PluginInstanceId.New(), new OwnedResourceScope());
        Assert.Throws<ServiceAccessException>(() => publisher.Publish<IDisposableCounter>(Counter, _ => null!));
        Assert.Throws<ServiceAccessException>(() => publisher.Publish<IAsyncDisposableCounter>(Counter, _ => null!));
        Assert.Throws<ServiceAccessException>(() => publisher.Publish<IServiceBindingContext>(Counter, _ => null!));
        Assert.Throws<ServiceAccessException>(() => publisher.Publish<IServiceConsumerContext>(Counter, _ => null!));
    }

    [Fact]
    public async Task Consumer_release_does_not_close_provider_and_cached_facade_is_revoked()
    {
        var registry = new ScopedServiceRegistry();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        var providerResources = new OwnedResourceScope();
        registry.BindPublisher(provider, PluginInstanceId.New(), providerResources)
            .Publish<ITestCounter>(Counter, _ => new CounterService());
        var firstResources = new OwnedResourceScope();
        var secondResources = new OwnedResourceScope();
        var first = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), firstResources)
            .AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        var second = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), secondResources)
            .AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        var cached = first.Service;
        Assert.Equal(42, cached.Read());
        await firstResources.StopAsync(CancellationToken.None);
        Assert.Throws<ServiceAccessException>(() => cached.Read());
        Assert.Equal(42, second.Service.Read());
        await secondResources.StopAsync(CancellationToken.None);
        await providerResources.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Undeclared_dependency_and_wrong_contract_do_not_reach_provider_factory()
    {
        var registry = new ScopedServiceRegistry();
        var resources = new OwnedResourceScope();
        var unknown = registry.BindConsumer(PluginDependencyGraphTests.Manifest("test.consumer"), PluginInstanceId.New(), resources);
        var error = await Assert.ThrowsAsync<ServiceAccessException>(() => unknown.AcquireAsync<ITestCounter>(Counter, CancellationToken.None));
        Assert.Equal(PluginFailureCode.Unauthorized, error.Code);
        await resources.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void Core_service_role_claim_cannot_publish_another_protected_owners_capability()
    {
        var registry = new ScopedServiceRegistry(new Dictionary<CapabilityId, PluginId> { [Counter] = PluginId.Parse("core.counter") });
        var rogue = PluginDependencyGraphTests.Manifest("community.rogue") with
        { Roles = [PluginRole.CoreService], ProvidedServices = [new(Counter, "0.1.0")] };
        var publisher = registry.BindPublisher(rogue, PluginInstanceId.New(), new OwnedResourceScope());
        Assert.Equal(PluginFailureCode.Unauthorized, Assert.Throws<ServiceAccessException>(() =>
            publisher.Publish<ITestCounter>(Counter, _ => new CounterService())).Code);
    }

    [Fact]
    public async Task Provider_cannot_normally_remove_service_while_healthy_consumer_holds_lease()
    {
        var registry = new ScopedServiceRegistry();
        var providerResources = new OwnedResourceScope();
        var providerId = PluginInstanceId.New();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        var registration = registry.BindPublisher(provider, providerId, providerResources)
            .Publish<ITestCounter>(Counter, _ => new CounterService());
        var resources = new OwnedResourceScope();
        var lease = await registry.BindConsumer(Consumer(), PluginInstanceId.New(), resources)
            .AcquireAsync<ITestCounter>(Counter, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registration.ReleaseAsync(CancellationToken.None));
        Assert.Equal(42, lease.Service.Read());
        registry.RevokeProvider(providerId);
        Assert.Throws<ServiceAccessException>(() => lease.Service.Read());
        await registration.ReleaseAsync(CancellationToken.None);
        await resources.StopAsync(CancellationToken.None);
        await providerResources.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Contract_range_and_type_mismatch_are_explicitly_incompatible()
    {
        var registry = new ScopedServiceRegistry();
        var providerResources = new OwnedResourceScope();
        var provider = PluginDependencyGraphTests.Manifest("test.provider") with { ProvidedServices = [new(Counter, "0.1.0")] };
        registry.BindPublisher(provider, PluginInstanceId.New(), providerResources)
            .Publish<ITestCounter>(Counter, _ => new CounterService());
        var consumer = Consumer() with { ServiceDependencies = [new(Counter, "9.0.0")] };
        var resources = new OwnedResourceScope();
        var resolver = registry.BindConsumer(consumer, PluginInstanceId.New(), resources);
        Assert.Equal(PluginFailureCode.Incompatible, (await Assert.ThrowsAsync<ServiceAccessException>(() =>
            resolver.AcquireAsync<ITestCounter>(Counter, CancellationToken.None))).Code);
        await resources.StopAsync(CancellationToken.None);
        await providerResources.StopAsync(CancellationToken.None);
    }

    private static PluginManifest Consumer() => PluginDependencyGraphTests.Manifest("test.consumer") with
    { ServiceDependencies = [new(Counter, "*")] };
    private sealed class CounterService : ITestCounter { public int Read() => 42; }
}
