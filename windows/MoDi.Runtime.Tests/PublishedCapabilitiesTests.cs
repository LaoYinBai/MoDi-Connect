using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class PublishedCapabilitiesTests
{
    [Fact]
    public async Task Announcement_uses_actual_publication_and_contract_version_not_plugin_version_or_static_claim()
    {
        var capability = CapabilityId.Parse("business.test.ready"); var provider = new Provider(capability);
        var declaration = PluginDependencyGraphTests.Manifest("test.versioned-capability") with {
            Version = "9.4.3", ProvidedServices = [new(capability, "0.1.0")], ProvidedCapabilities = [CapabilityId.Parse("static.claim")]
        };
        var host = new PluginRuntimeHost([new(declaration, () => provider)]);
        Assert.Empty(host.GetPublishedCapabilities());
        await host.InitializeAsync(); var announced = Assert.Single(host.GetPublishedCapabilities());
        Assert.Equal(capability, announced.CapabilityId); Assert.Equal("0.1.0", announced.ContractVersion);
        await provider.Registration!.ReleaseAsync(default);
        Assert.Empty(host.GetPublishedCapabilities()); // Root remains initialized; publication is gone.
        await host.ShutdownAsync(default);
    }
    private sealed class Provider(CapabilityId capability) : IPlugin, IServicePlugin
    {
        internal IServiceRegistration? Registration;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher) => Registration = publisher.Publish<ITestCounter>(capability, _ => new Value());
        private sealed class Value : ITestCounter { public int Read() => 42; }
    }
}
