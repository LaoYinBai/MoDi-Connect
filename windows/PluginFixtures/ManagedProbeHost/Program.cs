using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

// Development-only entry for self-authored fixtures. Not an installer/admission bypass
// and never referenced by shipping Desktop composition.
if (args.Length == 2 && args[0] == "--exercise-template-packages")
    return await TemplatePackageExercise.RunAsync(args[1]);
if (args.Length == 3 && args[0] == "--compare-private-inventories")
{
    ManagedPluginLoad LoadInventory(string path)
    {
        var claims = Directory.GetFiles(path).Select(file => new PackageFileClaim(Path.GetFileName(file),
            new FileInfo(file).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))))).ToArray();
        return ManagedPluginLoad.Create(ManagedPackageSnapshot.Capture(path, claims), "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin");
    }
    var first = LoadInventory(args[1]); var second = LoadInventory(args[2]);
    try
    {
        string? Value(ManagedPluginLoad load) => load.Plugin.GetType().GetProperty("DependencyIdentity")!.GetValue(load.Plugin) as string;
        var one = Value(first); var two = Value(second);
        var independent = AssemblyLoadContext.GetLoadContext(first.Plugin.GetType().Assembly) != AssemblyLoadContext.GetLoadContext(second.Plugin.GetType().Assembly);
        Console.WriteLine(JsonSerializer.Serialize(new { first = one, second = two, independent, maliciousCodeIsolation = false }));
        return one == "private-dependency-v1" && two == "private-dependency-v2" && independent ? 0 : 1;
    }
    finally { await first.UnloadAsync(CancellationToken.None); await second.UnloadAsync(CancellationToken.None); }
}
if (args.Length == 3 && args[0] == "--resolve-source")
{
    var capture = new PublicMetadataCapture();
    using var metadata = new PluginSourceMetadataClient(capture);
    try
    {
        var result = await metadata.ResolveAsync(PluginSource.Parse(args[1]), args[2], CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(new { httpStatus = capture.Status, capture.Calls, capture.HadAuthorization,
            resolution = "artifact", result.Version, result.Platform, result.Sha256, payloadRequested = false }));
        return 0;
    }
    catch (Exception error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { httpStatus = capture.Status, capture.Calls, capture.HadAuthorization,
            resolution = "unavailable-or-not-a-plugin", failure = error.GetType().Name, payloadRequested = false }));
        return capture.Status == 200 && capture.Calls == 1 && !capture.HadAuthorization ? 0 : 1;
    }
}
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

sealed class PublicMetadataCapture : DelegatingHandler
{
    public int Status, Calls;
    public bool HadAuthorization;
    public PublicMetadataCapture() : base(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false }) { }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++; HadAuthorization |= request.Headers.Authorization != null;
        var response = await base.SendAsync(request, cancellationToken);
        Status = (int)response.StatusCode; return response;
    }
}

sealed class ProbeBusinessContext(BusinessInstanceRequest request) : IBusinessContext
{
    public BusinessInstanceRequest Request => request;
    public IResourceScope Resources => throw new NotSupportedException("P02 loader-only probe owns its explicit test work");
    public IServiceResolver Services => throw new NotSupportedException("No business services requested");
}
