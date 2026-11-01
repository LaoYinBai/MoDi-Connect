using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class PluginRuntimeHostTests
{
    [Fact]
    public async Task Selected_startup_plugins_follow_dependencies_without_promoting_them_to_core()
    {
        var order = new List<string>(); var host = new PluginRuntimeHost([]);
        var provider = PluginDependencyGraphTests.Manifest("community.z-provider");
        var consumer = PluginDependencyGraphTests.Manifest("community.a-consumer") with { PackageDependencies = [new(provider.Id, "*")] };
        var transport = PluginDependencyGraphTests.Manifest("community.transport") with { Roles = [PluginRole.Transport], PackageDependencies = [new(consumer.Id, "*")] };
        host.RegisterExternal(new(consumer, () => { order.Add("consumer"); return new CoreProbe(); }), true);
        host.RegisterExternal(new(transport, () => { order.Add("transport"); return new TransportProbe(); }), true);
        host.RegisterExternal(new(provider, () => { order.Add("provider"); return new CoreProbe(); }), true);
        await host.InitializeAsync();
        Assert.Equal(new[] { "provider", "consumer", "transport" }, order);
        Assert.All(host.Snapshots, item => { Assert.False(item.Protected); Assert.Equal(PluginRuntimeState.Initialized, item.State); });
        await host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Incompatible_selected_core_versions_fail_before_any_factory_runs()
    {
        var calls = 0;
        var provider = PluginDependencyGraphTests.Manifest("core.provider");
        var consumer = PluginDependencyGraphTests.Manifest("core.consumer") with { PackageDependencies = [new(provider.Id, ">=9.0.0")] };
        var host = new PluginRuntimeHost([new(provider, () => { calls++; return new CoreProbe(); }), new(consumer, () => { calls++; return new CoreProbe(); })]);
        await Assert.ThrowsAsync<ServiceAccessException>(() => host.InitializeAsync());
        Assert.Equal(0, calls); Assert.False(host.CoreBootstrapSucceeded);
        // Shutdown retains the bootstrap failure while still releasing every registered entry.
        var shutdown = await Assert.ThrowsAsync<AggregateException>(() => host.ShutdownAsync(CancellationToken.None));
        Assert.Contains(shutdown.InnerExceptions, error => error is ServiceAccessException);
        Assert.All(host.Snapshots, snapshot => Assert.Equal(PluginRuntimeState.Released, snapshot.State));
    }
    [Fact]
    public async Task Throwing_constructor_cannot_be_reported_as_cleanly_released_or_retried()
    {
        var manifest = PluginDependencyGraphTests.Manifest("community.constructor");
        var calls = 0;
        var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(manifest, () => { calls++; throw new IOException("effects unknown"); }));
        await host.InitializeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => host.ActivateExternalAsync(manifest.Id));
        Assert.Equal(PluginRuntimeState.ReleaseFailed, host.Snapshots.Single().State);
        await Assert.ThrowsAnyAsync<Exception>(() => host.DeactivateExternalAsync(manifest.Id, CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() => host.ActivateExternalAsync(manifest.Id));
        Assert.Equal(1, calls);
        await Assert.ThrowsAnyAsync<Exception>(() => host.ShutdownAsync(CancellationToken.None));
    }
    [Fact]
    public async Task Retained_business_controller_cannot_restart_after_plugin_code_release()
    {
        var manifest = PluginDependencyGraphTests.Manifest("community.local");
        var plugin = new LocalBusinessProbe();
        var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(manifest, () => plugin));
        await host.InitializeAsync();
        await host.ActivateExternalAsync(manifest.Id);
        var old = host.CreateBusiness(manifest.Id, BusinessScope.Local);
        await old.StartAsync();
        await host.DeactivateExternalAsync(manifest.Id, CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => old.StartAsync());
        Assert.Equal(1, plugin.Created);
        await host.ActivateExternalAsync(manifest.Id);
        await Assert.ThrowsAnyAsync<Exception>(() => old.StartAsync());
        Assert.Equal(1, plugin.Created);
        var fresh = host.CreateBusiness(manifest.Id, BusinessScope.Local);
        await fresh.StartAsync();
        Assert.Equal(2, plugin.Created);
        await host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task A_required_owned_worker_failure_invalidates_bootstrap_readiness()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manifest = PluginDependencyGraphTests.Manifest("core.worker") with { Roles = [PluginRole.CoreService] };
        var host = new PluginRuntimeHost([new(manifest, () => new FailingWorker(gate.Task))]);
        await host.InitializeAsync();
        Assert.True(host.CoreBootstrapSucceeded);
        gate.SetResult();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (host.CoreBootstrapSucceeded && DateTime.UtcNow < until) await Task.Delay(1);
        Assert.False(host.CoreBootstrapSucceeded);
        await host.ShutdownAsync(CancellationToken.None);
        Assert.NotNull(host.Snapshots.Single().Failure);
    }

    [Fact]
    public async Task Claiming_a_service_without_publishing_it_cannot_pass_initialization()
    {
        var manifest = PluginDependencyGraphTests.Manifest("core.empty-export") with
        { ProvidedServices = [new(CapabilityId.Parse("test.missing"), "0.1.0")] };
        var host = new PluginRuntimeHost([new(manifest, () => new EmptyExporter())]);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.InitializeAsync());
        Assert.False(host.CoreBootstrapSucceeded);
        Assert.Equal(PluginRuntimeState.InitializeFailed, host.Snapshots.Single().State);
    }
    [Fact]
    public async Task Runtime_bootstraps_without_business_or_official_ui()
    {
        var manifest = PluginDependencyGraphTests.Manifest("core.diagnostics") with { Roles = [PluginRole.CoreService] };
        var core = new CoreProbe();
        var host = new PluginRuntimeHost([new(manifest, () => core)]);
        await host.InitializeAsync();
        Assert.True(host.CoreBootstrapSucceeded);
        Assert.Single(host.Snapshots);
        Assert.True(host.Snapshots[0].Protected);
        Assert.Equal(PluginRuntimeState.Initialized, host.Snapshots[0].State);
        await host.ShutdownAsync(CancellationToken.None);
        Assert.Equal(1, core.CleanupCount);
    }

    [Fact]
    public async Task External_core_role_cannot_self_promote_or_shadow_trusted_core()
    {
        var coreManifest = PluginDependencyGraphTests.Manifest("core.identity") with { Roles = [PluginRole.CoreService] };
        var host = new PluginRuntimeHost([new(coreManifest, () => new CoreProbe())]);
        Assert.Throws<InvalidOperationException>(() => host.RegisterExternal(new(coreManifest, () => new CoreProbe())));
        var external = PluginDependencyGraphTests.Manifest("community.core-role") with { Roles = [PluginRole.CoreService] };
        host.RegisterExternal(new(external, () => new CoreProbe()));
        await host.InitializeAsync();
        await host.ActivateExternalAsync(external.Id);
        Assert.False(host.Snapshots.Single(snapshot => snapshot.Id == external.Id).Protected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeactivateExternalAsync(coreManifest.Id, CancellationToken.None));
        await host.DeactivateExternalAsync(external.Id, CancellationToken.None);
        await host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Optional_failure_does_not_discard_initialized_core()
    {
        var manifest = PluginDependencyGraphTests.Manifest("core.diagnostics");
        var host = new PluginRuntimeHost([new(manifest, () => new CoreProbe())]);
        var optional = PluginDependencyGraphTests.Manifest("community.broken");
        host.RegisterExternal(new(optional, () => new CoreProbe { FailInitialize = true }));
        await host.InitializeAsync();
        await Assert.ThrowsAsync<IOException>(() => host.ActivateExternalAsync(optional.Id));
        Assert.True(host.CoreBootstrapSucceeded);
        Assert.Equal(PluginRuntimeState.Initialized, host.Snapshots.Single(snapshot => snapshot.Id == manifest.Id).State);
        Assert.Equal(PluginRuntimeState.InitializeFailed, host.Snapshots.Single(snapshot => snapshot.Id == optional.Id).State);
        await host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Missing_required_core_dependency_fails_before_any_factory_runs()
    {
        var calls = 0;
        var manifest = PluginDependencyGraphTests.Manifest("core.consumer") with
        { PackageDependencies = [new(PluginId.Parse("missing.core"), "*")] };
        var host = new PluginRuntimeHost([new(manifest, () => { calls++; return new CoreProbe(); })]);
        await Assert.ThrowsAsync<PluginGraphException>(() => host.InitializeAsync());
        Assert.False(host.CoreBootstrapSucceeded);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Required_service_is_real_and_published_before_consumer_initializes()
    {
        var capability = CapabilityId.Parse("test.counter");
        var provider = PluginDependencyGraphTests.Manifest("core.provider") with { ProvidedServices = [new(capability, "0.1.0")] };
        var consumer = PluginDependencyGraphTests.Manifest("core.consumer") with { ServiceDependencies = [new(capability, "*")] };
        var reader = new CounterConsumer();
        var host = new PluginRuntimeHost([new(consumer, () => reader), new(provider, () => new CounterProvider())]);
        await host.InitializeAsync();
        Assert.Equal(42, reader.Value);
        await host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Transport_implementation_cannot_be_hot_deactivated()
    {
        var host = new PluginRuntimeHost([]);
        var transport = PluginDependencyGraphTests.Manifest("community.wan") with { Roles = [PluginRole.Transport] };
        host.RegisterExternal(new(transport, () => new TransportProbe()));
        await host.InitializeAsync();
        Assert.Equal(PluginRuntimeState.Initialized, host.Snapshots.Single().State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeactivateExternalAsync(transport.Id, CancellationToken.None));
        await host.ShutdownAsync(CancellationToken.None);
    }

    private sealed class CoreProbe : IPlugin
    {
        public bool FailInitialize { get; init; }
        public int CleanupCount { get; private set; }
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            context.Resources.Defer(() => { CleanupCount++; return ValueTask.CompletedTask; });
            return FailInitialize ? Task.FromException(new IOException("injected optional init failure")) : Task.CompletedTask;
        }
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
    private sealed class TransportProbe : IPlugin, MoDi.App.Contracts.Transports.ITransport
    {
        public MoDi.App.Contracts.Transports.TransportProviderDescriptor Descriptor { get; } =
            new(TransportProviderId.Parse("community.wan"), MoDi.App.Contracts.Transports.TransportDeliveryMode.Message, 1024);
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
    private sealed class CounterProvider : IPlugin, IServicePlugin, ITestCounter
    {
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher) => publisher.Publish<ITestCounter>(CapabilityId.Parse("test.counter"), _ => this);
        public int Read() => 42;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
    private sealed class CounterConsumer : IPlugin
    {
        public int Value { get; private set; }
        public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            var lease = await context.Services.AcquireAsync<ITestCounter>(CapabilityId.Parse("test.counter"), cancellationToken);
            Value = lease.Service.Read();
        }
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
    private sealed class FailingWorker(Task fail) : IPlugin
    {
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            context.Resources.Run(async token => { await fail.WaitAsync(token); throw new IOException("injected core worker failure"); });
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
    private sealed class EmptyExporter : IPlugin, IServicePlugin
    {
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher) { }
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class LocalBusinessProbe : IPlugin, IBusinessPlugin
    {
        public int Created { get; private set; }
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context)
        { Created++; return new LocalInstance(context.Request); }
    }
    private sealed class LocalInstance(BusinessInstanceRequest request) : IBusinessInstance
    {
        public BusinessInstanceSnapshot Snapshot { get; } = new(request.Id, request.Scope, request.Generation, BusinessInstanceState.Created, null);
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
