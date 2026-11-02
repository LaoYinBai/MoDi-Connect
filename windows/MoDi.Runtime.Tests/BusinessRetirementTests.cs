using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class BusinessRetirementTests
{
    [Fact]
    public async Task Native_owner_retires_finished_businesses_without_reusing_old_handle_or_exhausting_host_budget()
    {
        var manifest = PluginDependencyGraphTests.Manifest("test.retirement"); var host = new PluginRuntimeHost([new(manifest, () => new Plugin())]);
        await host.InitializeAsync();
        for (var i = 0; i < 150; i++) {
            var business = host.CreateBusiness(manifest.Id, BusinessScope.Local); await business.StartAsync(); await business.ReleaseAsync(default);
            Assert.Equal(BusinessInstanceState.Released, business.Snapshot.State); await Assert.ThrowsAnyAsync<Exception>(() => business.StartAsync());
        }
        await host.ShutdownAsync(default);
    }
    private sealed class Plugin : IPlugin, IBusinessPlugin {
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(context.Request);
    }
    private sealed class Instance(BusinessInstanceRequest request) : IBusinessInstance {
        public BusinessInstanceSnapshot Snapshot => new(request.Id, request.Scope, request.Generation, BusinessInstanceState.Created);
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }
}
