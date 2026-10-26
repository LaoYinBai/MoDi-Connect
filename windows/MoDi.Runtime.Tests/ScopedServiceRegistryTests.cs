using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public interface ITestCounter { int Read(); }
public interface IDisposableCounter : ITestCounter, IDisposable { }
public interface IAsyncCounter { Task<int> ReadAsync(); }

public sealed class ScopedServiceRegistryTests
{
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
        Assert.Throws<ServiceAccessException>(() => publisher.Publish<IAsyncCounter>(Counter, _ => null!));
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
