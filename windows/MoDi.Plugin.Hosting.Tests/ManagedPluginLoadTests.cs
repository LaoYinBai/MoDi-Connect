using System.Runtime.Loader;
using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class ManagedPluginLoadTests
{
    [Fact]
    public async Task Stop_failure_retains_context_and_does_not_report_logical_unload()
    {
        using var package = CaptureProbe(out var snapshot);
        var loaded = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
        var plugin = loaded.Plugin;
        var owner = new TestContext();
        await plugin.InitializeAsync(owner, CancellationToken.None);
        var instance = ((IBusinessPlugin)plugin).CreateInstance(new TestBusinessContext(new(BusinessInstanceId.New(), BusinessScope.Local, ExecutionGeneration.From(1))));
        await instance.StartAsync(CancellationToken.None);
        var failureFlag = plugin.GetType().GetProperty("FailRelease")!;
        failureFlag.SetValue(plugin, true);
        try
        {
            var release = loaded.UnloadAsync(CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => release);
            Assert.Same(release, loaded.UnloadAsync(CancellationToken.None));
            Assert.Same(plugin, loaded.Plugin);
            Assert.True(loaded.CodeContext.IsAlive);
            Assert.Equal(BusinessInstanceState.Running, instance.Snapshot.State);
        }
        finally
        {
            failureFlag.SetValue(plugin, false);
            await plugin.ReleaseAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reload_creates_independent_instance_after_successful_release()
    {
        using var package = CaptureProbe(out var snapshot);
        var first = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
        await first.Plugin.InitializeAsync(new TestContext(), CancellationToken.None);
        var firstContext = first.CodeContext.Target;
        await first.UnloadAsync(CancellationToken.None);
        var second = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
        Assert.NotSame(firstContext, second.CodeContext.Target);
        await second.Plugin.InitializeAsync(new TestContext(), CancellationToken.None);
        await second.UnloadAsync(CancellationToken.None);
    }

    [Fact]
    public async Task External_plugin_uses_host_sdk_and_private_dependency_then_releases_owned_work()
    {
        using var package = CaptureProbe(out var snapshot);
        var loaded = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
        var plugin = loaded.Plugin;
        Assert.IsAssignableFrom<IBusinessPlugin>(plugin);
        Assert.NotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly));
        Assert.DoesNotContain(AssemblyLoadContext.Default.Assemblies, assembly => assembly.GetName().Name == "MoDi.Probe.Local");
        Assert.Equal("private-dependency-v1", plugin.GetType().GetProperty("DependencyIdentity")!.GetValue(plugin));
        var owner = new TestContext();
        await plugin.InitializeAsync(owner, CancellationToken.None);
        Assert.Equal(1, owner.ActiveLeases);
        var instance = ((IBusinessPlugin)plugin).CreateInstance(new TestBusinessContext(new(BusinessInstanceId.New(), BusinessScope.Local, ExecutionGeneration.From(1))));
        await instance.StartAsync(CancellationToken.None);
        Assert.Equal(BusinessInstanceState.Running, instance.Snapshot.State);
        await loaded.UnloadAsync(CancellationToken.None);
        Assert.Equal(0, owner.ActiveLeases);
        Assert.Equal(BusinessInstanceState.Stopped, instance.Snapshot.State);
        Assert.Throws<ObjectDisposedException>(() => { _ = loaded.Plugin; });
        await loaded.UnloadAsync(CancellationToken.None);
        // Instance/plugin references are intentionally still held: no claim of physical GC unloading.
    }

    [Fact]
    public async Task Missing_private_dependency_fails_instead_of_binding_unrelated_host_assembly()
    {
        using var package = CaptureProbe(out _, includeDependency: false);
        var snapshot = ManagedPackageSnapshot.Capture(package.Root,
            Directory.GetFiles(package.Root).Select(package.Claim));
        var loaded = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            { _ = loaded.Plugin.GetType().GetProperty("DependencyIdentity")!.GetValue(loaded.Plugin); });
        Assert.IsType<FileNotFoundException>(error.InnerException);
        await loaded.UnloadAsync(CancellationToken.None);
    }

    [Fact]
    public void Invalid_entry_type_is_rejected_before_constructor_execution()
    {
        using var package = CaptureProbe(out var snapshot);
        Assert.Throws<InvalidDataException>(() => ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "System.String"));
    }

    internal static PackageFixture CaptureProbe(out ManagedPackageSnapshot snapshot, bool includeDependency = true)
    {
        var root = FindRoot();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var output = Path.Combine(root, "windows/PluginFixtures/LocalProbe/bin", configuration, "net10.0");
        var package = new PackageFixture();
        package.CopyAssembly(Path.Combine(output, "MoDi.Probe.Local.dll"));
        if (includeDependency) package.CopyAssembly(Path.Combine(output, "MoDi.Probe.Private.dll"));
        snapshot = ManagedPackageSnapshot.Capture(package.Root, Directory.GetFiles(package.Root).Select(package.Claim));
        return package;
    }
    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "version.json"))) return directory.FullName;
        throw new DirectoryNotFoundException();
    }

    private sealed class TestContext : IPluginContext, IServiceResolver, IProgress<string>
    {
        public PluginId PluginId => PluginId.Parse("test.local");
        public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public IServiceResolver Services => this;
        public IResourceScope Resources => throw new NotSupportedException("P02 loader fixture owns its explicit test task");
        public int ActiveLeases { get; private set; }
        public void Report(string value) { }
        public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class
        {
            if (typeof(T) != typeof(IProgress<string>) || capability != CapabilityId.Parse("test.events"))
                throw new NotSupportedException("Unknown fixture service");
            ActiveLeases++;
            return Task.FromResult((IServiceLease<T>)(object)new EventLease(this));
        }
        private sealed class EventLease(TestContext context) : IServiceLease<IProgress<string>>
        {
            private bool _released;
            public IProgress<string> Service => context;
            public ValueTask DisposeAsync()
            {
                if (!_released) { _released = true; context.ActiveLeases--; }
                return ValueTask.CompletedTask;
            }
        }
    }
    private sealed class TestBusinessContext(BusinessInstanceRequest request) : IBusinessContext
    {
        public BusinessInstanceRequest Request => request;
        public IResourceScope Resources => throw new NotSupportedException("Loader-only fixture owns its explicit test task");
        public IServiceResolver Services => throw new NotSupportedException("No business services requested");
    }
}
