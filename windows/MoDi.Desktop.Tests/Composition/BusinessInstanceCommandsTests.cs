using MoDi.App.Contracts.Plugins;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Tests.TestDoubles;
using Xunit;
namespace MoDi.Desktop.Tests.Composition;
public sealed class BusinessInstanceCommandsTests
{
    [Fact]
    public async Task Actual_product_public_commands_start_local_business_and_final_stop_does_not_accept_old_handles()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        var manifest = new PluginManifest { Id = PluginId.Parse("test.public-business"), Publisher = "test", Version = "0.1.0", ApiRange = "*", Roles = [PluginRole.Business] };
        var plugin = new Probe(); product.Host.RegisterExternal(new(manifest, () => plugin));
        await product.InitializeAsync(default); await product.Host.ActivateExternalAsync(manifest.Id);
        var first = await product.BusinessInstances.PrepareAsync(manifest.Id, null, default);
        Assert.Equal(BusinessInstanceState.Running, (await product.BusinessInstances.StartAsync(first, default)).State);
        Assert.Equal(BusinessInstanceState.Released, (await product.BusinessInstances.StopAsync(first, default)).State);
        var next = await product.BusinessInstances.PrepareAsync(manifest.Id, null, default); await product.BusinessInstances.StartAsync(next, default);
        await Assert.ThrowsAsync<ServiceAccessException>(() => product.BusinessInstances.StartAsync(first, default));
        await product.BusinessInstances.StopAsync(first, default);
        Assert.Contains(product.BusinessInstances.GetSnapshots(), item => item.Id == next.Id && item.State == BusinessInstanceState.Running);
        await product.BusinessInstances.StopAsync(next, default); Assert.Equal(2, plugin.Starts); Assert.Equal(2, plugin.Stops);
    }
    [Fact]
    public async Task Failed_business_is_isolated_and_repeated_finished_instances_do_not_consume_lifetime_budget()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        var good = new PluginManifest { Id = PluginId.Parse("test.public-good"), Publisher = "test", Version = "0.1.0", ApiRange = "*", Roles = [PluginRole.Business] };
        var bad = good with { Id = PluginId.Parse("test.public-bad") };
        product.Host.RegisterExternal(new(good, () => new Probe())); product.Host.RegisterExternal(new(bad, () => new Probe(true)));
        await product.InitializeAsync(default); await product.Host.ActivateExternalAsync(good.Id); await product.Host.ActivateExternalAsync(bad.Id);
        var healthy = await product.BusinessInstances.PrepareAsync(good.Id, null, default); await product.BusinessInstances.StartAsync(healthy, default);
        var broken = await product.BusinessInstances.PrepareAsync(bad.Id, null, default);
        await Assert.ThrowsAnyAsync<Exception>(() => product.BusinessInstances.StartAsync(broken, default));
        await product.BusinessInstances.StopAsync(broken, default);
        Assert.Contains(product.BusinessInstances.GetSnapshots(), item => item.Id == healthy.Id && item.State == BusinessInstanceState.Running);
        for (var count = 0; count < 150; count++) {
            var request = await product.BusinessInstances.PrepareAsync(good.Id, null, default); await product.BusinessInstances.StartAsync(request, default); await product.BusinessInstances.StopAsync(request, default);
        }
        Assert.True(product.BusinessInstances.GetSnapshots().Count <= 65);
        await product.BusinessInstances.StopAsync(healthy, default);
    }
    private sealed class Probe(bool failStart = false) : IPlugin, IBusinessPlugin {
        private bool Fails => failStart;
        public int Starts, Stops;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new Instance(this, context.Request);
        private sealed class Instance(Probe root, BusinessInstanceRequest request) : IBusinessInstance {
            public BusinessInstanceSnapshot Snapshot => new(request.Id, request.Scope, request.Generation, BusinessInstanceState.Created);
            public Task StartAsync(CancellationToken token) { root.Starts++; return root.Fails ? Task.FromException(new IOException("controlled business failure")) : Task.CompletedTask; }
            public Task StopAsync(CancellationToken token) { root.Stops++; return Task.CompletedTask; }
        }
    }
}
