using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class NativeAttachmentTests
{
    private sealed class Probe : IPlugin {
        public bool Initialized;
        public Task InitializeAsync(IPluginContext context, CancellationToken token) { Initialized = true; return Task.CompletedTask; }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }
    [Fact]
    public async Task Trusted_attachment_receives_actual_initialized_instance_and_scope_before_publication()
    {
        var manifest = PluginDependencyGraphTests.Manifest("test.native-hook"); var probe = new Probe(); var detached = 0; PluginInstanceId owner = default;
        var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(manifest, () => probe, AttachNative: async (implementation, context, token) => {
            Assert.Same(probe, implementation); Assert.True(probe.Initialized); Assert.Equal(manifest.Id, context.PluginId); owner = context.InstanceId;
            Assert.False(host.IsCurrentPlugin(owner));
            await Task.Run(() => host.Snapshots).WaitAsync(TimeSpan.FromSeconds(2)); // No host lock held across callback.
            context.Resources.Defer(() => { detached++; return ValueTask.CompletedTask; });
        }));
        await host.InitializeAsync(); await host.ActivateExternalAsync(manifest.Id); Assert.True(host.IsCurrentPlugin(owner));
        await host.DeactivateExternalAsync(manifest.Id, default); Assert.False(host.IsCurrentPlugin(owner)); Assert.Equal(1, detached);
        var previous = owner; await host.ActivateExternalAsync(manifest.Id); Assert.False(host.IsCurrentPlugin(previous)); Assert.True(host.IsCurrentPlugin(owner));
        await host.ShutdownAsync(default); Assert.False(host.IsCurrentPlugin(owner)); Assert.Equal(2, detached);
    }
    [Fact]
    public async Task Failed_attachment_rolls_back_owned_registration_and_is_never_active()
    {
        var manifest = PluginDependencyGraphTests.Manifest("test.native-failure"); var detached = 0; PluginInstanceId owner = default;
        var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(manifest, () => new Probe(), AttachNative: (_, context, _) => {
            owner = context.InstanceId; context.Resources.Defer(() => { detached++; return ValueTask.CompletedTask; });
            throw new IOException("Synthetic native attachment failure");
        }));
        await host.InitializeAsync(); await Assert.ThrowsAsync<IOException>(() => host.ActivateExternalAsync(manifest.Id));
        Assert.False(host.IsCurrentPlugin(owner)); Assert.Equal(1, detached); await host.ShutdownAsync(default);
    }
}
