using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

// Development-only entry for self-authored fixtures. Not an installer/admission bypass
// and never referenced by shipping Desktop composition.
if (args.Length != 1) { Console.Error.WriteLine("Expected self-authored fixture inventory directory"); return 2; }
try
{
    var root = Path.GetFullPath(args[0]);
    var claims = Directory.GetFiles(root).Select(path => new PackageFileClaim(Path.GetFileName(path),
        new FileInfo(path).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))).ToArray();
    var package = ManagedPackageSnapshot.Capture(root, claims);
    var loaded = ManagedPluginLoad.Create(package, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
    var plugin = loaded.Plugin;
    var sharedSdk = plugin is IBusinessPlugin;
    var separateContext = AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly) != AssemblyLoadContext.Default;
    var dependency = plugin.GetType().GetProperty("DependencyIdentity")!.GetValue(plugin) as string;
    var owner = new ProbeContext();
    await plugin.InitializeAsync(owner, CancellationToken.None);
    var instance = ((IBusinessPlugin)plugin).CreateInstance(new ProbeBusinessContext(new(BusinessInstanceId.New(), BusinessScope.Local, ExecutionGeneration.From(1))));
    await instance.StartAsync(CancellationToken.None);
    var started = instance.Snapshot.State == BusinessInstanceState.Running && owner.ActiveLeases == 1;
    await loaded.UnloadAsync(CancellationToken.None);
    var cleaned = instance.Snapshot.State == BusinessInstanceState.Stopped && owner.ActiveLeases == 0;
    var report = new
    {
        framework = RuntimeInformation.FrameworkDescription, sharedSdk, separateContext, dependency,
        started, cleaned, logicalUnload = true, codeCollectionObserved = !loaded.CodeContext.IsAlive,
        maliciousCodeIsolation = false, events = owner.Events,
    };
    Console.WriteLine(JsonSerializer.Serialize(report));
    return sharedSdk && separateContext && dependency == "private-dependency-v1" && started && cleaned ? 0 : 3;
}
catch (Exception error) { Console.Error.WriteLine("Probe failed: " + error.GetType().Name); return 1; }

sealed class ProbeContext : IPluginContext, IServiceResolver, IProgress<string>
{
    public PluginId PluginId => PluginId.Parse("test.local");
    public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
    public IServiceResolver Services => this;
    public IResourceScope Resources => throw new NotSupportedException("P02 loader-only probe owns its explicit test work");
    public int ActiveLeases { get; private set; }
    public List<string> Events { get; } = [];
    public void Report(string value) => Events.Add(value);
    public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (typeof(T) != typeof(IProgress<string>) || capability != CapabilityId.Parse("test.events"))
            throw new NotSupportedException("Unknown fixture capability");
        ActiveLeases++;
        return Task.FromResult((IServiceLease<T>)(object)new EventLease(this));
    }
    private sealed class EventLease(ProbeContext owner) : IServiceLease<IProgress<string>>
    {
        private bool _released;
        public IProgress<string> Service => owner;
        public ValueTask DisposeAsync()
        {
            if (!_released) { owner.ActiveLeases--; _released = true; }
            return ValueTask.CompletedTask;
        }
    }
}

sealed class ProbeBusinessContext(BusinessInstanceRequest request) : IBusinessContext
{
    public BusinessInstanceRequest Request => request;
    public IResourceScope Resources => throw new NotSupportedException("P02 loader-only probe owns its explicit test work");
    public IServiceResolver Services => throw new NotSupportedException("No business services requested");
}
