using System.Reflection;
using System.Runtime.Loader;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

/// <summary>
/// Code loading adapter, not a second Runtime, authorization system or security sandbox.
/// Used only after host admission; native composition requires exact inventory review and explicit confirmation.
/// Logical unload awaits plugin release. Collection of code is cooperative and separately observed.
/// </summary>
public sealed class ManagedPluginLoad
{
    private readonly object _releaseGate = new();
    private ManagedLoadContext? _context;
    private IPlugin? _plugin;
    private Task? _releaseTask;
    private Task? _releasePluginTask;
    private ManagedPluginLoad(ManagedLoadContext context, IPlugin plugin)
    {
        _context = context; _plugin = plugin;
        CodeContext = new WeakReference(context);
    }
    public IPlugin Plugin => Volatile.Read(ref _plugin) ?? throw new ObjectDisposedException(nameof(ManagedPluginLoad));
    public WeakReference CodeContext { get; }

    public static ManagedPluginLoad Create(ManagedPackageSnapshot snapshot, string assemblyName, string entryType)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var context = new ManagedLoadContext(snapshot);
        try
        {
            var assembly = context.LoadFromAssemblyName(new AssemblyName(assemblyName));
            var type = assembly.GetType(entryType, throwOnError: false);
            if (type == null || type.IsAbstract || !type.IsPublic || !typeof(IPlugin).IsAssignableFrom(type) ||
                type.GetConstructor(Type.EmptyTypes) == null)
                throw new InvalidDataException("Entry type is not a public host-SDK IPlugin with a default constructor");
            return new ManagedPluginLoad(context, (IPlugin)Activator.CreateInstance(type)!);
        }
        catch
        {
            // Constructor effects cannot be forcibly undone in-process. Host must not treat a
            // failed activation as a clean Stop or immediately start a replacement (P03/P04).
            context.Unload();
            throw;
        }
    }

    public Task UnloadAsync(CancellationToken cancellationToken)
    {
        lock (_releaseGate) return _releaseTask ??= ReleaseCoreAsync(cancellationToken);
    }

    /// <summary>Host may finish its owned scopes after plugin release, before requesting code unload.</summary>
    public Task ReleasePluginAsync(CancellationToken cancellationToken)
    {
        lock (_releaseGate) return _releasePluginTask ??= Task.Run(() => Plugin.ReleaseAsync(cancellationToken));
    }

    private async Task ReleaseCoreAsync(CancellationToken cancellationToken)
    {
        await ReleasePluginAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _plugin, null);
        Interlocked.Exchange(ref _context, null)!.Unload();
    }

    private sealed class ManagedLoadContext(ManagedPackageSnapshot snapshot) : AssemblyLoadContext(isCollectible: true)
    {
        private static readonly Assembly Sdk = typeof(IPlugin).Assembly;
        private static readonly HashSet<string> FrameworkNames =
            ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => name is "mscorlib" or "netstandard" or "Microsoft.CSharp" || name!.StartsWith("System.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == Sdk.GetName().Name)
            {
                var host = Sdk.GetName();
                if (name.Version != host.Version || (name.CultureName ?? "") != (host.CultureName ?? "") ||
                    !(name.GetPublicKeyToken() ?? []).SequenceEqual(host.GetPublicKeyToken() ?? []))
                    throw new FileLoadException("Incompatible host SDK identity");
                return Sdk;
            }
            if (snapshot.TryImage(name.Name ?? "", out var image, out var version))
            {
                if (name.Version != null && name.Version != version) throw new FileLoadException("Private dependency version mismatch");
                return LoadFromStream(new MemoryStream(image, writable: false));
            }
            if (FrameworkNames.Contains(name.Name ?? "")) return null;
            throw new FileNotFoundException("Missing private dependency in exact package inventory", name.Name);
        }
        protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
            throw new NotSupportedException("Native plugin code requires separate platform/restart admission");
    }
}
