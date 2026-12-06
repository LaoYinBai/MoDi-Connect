using System.Reflection;
using System.Runtime.ExceptionServices;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

namespace MoDi.Runtime;

/// <summary>
/// Scoped Task/ValueTask calls and cold asynchronous streams. Provider disposal authority is
/// never exported. Factories register resources
/// only through IServiceBindingContext. This is cooperative API protection, never a security sandbox.
/// </summary>
public sealed class ScopedServiceRegistry
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly IReadOnlyDictionary<CapabilityId, PluginId> _reserved;
    private readonly Func<string, string, bool> _compatible;

    public ScopedServiceRegistry(IReadOnlyDictionary<CapabilityId, PluginId>? reserved = null,
        Func<string, string, bool>? compatible = null)
    {
        _reserved = new Dictionary<CapabilityId, PluginId>(reserved ?? new Dictionary<CapabilityId, PluginId>());
        _compatible = compatible ?? PluginVersionRange.Matches;
    }

    public IServicePublisher BindPublisher(PluginManifest manifest, PluginInstanceId instance, OwnedResourceScope resources)
    {
        ValidateOwner(manifest, instance);
        return new Publisher(this, manifest, instance, resources);
    }

    public IServiceResolver BindConsumer(PluginManifest manifest, PluginInstanceId instance, OwnedResourceScope resources,
        BusinessInstanceRequest? business = null)
    {
        ValidateOwner(manifest, instance);
        return new Resolver(this, manifest, new ConsumerContext(manifest.Id, instance, business), resources);
    }

    /// <summary>Eligibility revocation only, not proof of provider/physical-resource cleanup.</summary>
    public void RevokeProvider(PluginInstanceId instance)
    {
        lock (_gate)
            foreach (var entry in _entries.Where(entry => entry.Provider == instance)) Volatile.Write(ref entry.Active, 0);
    }

    internal IReadOnlyList<ProvidedService> GetPublished(IReadOnlySet<PluginInstanceId> owners)
    {
        lock (_gate) return Array.AsReadOnly(_entries.Where(entry => owners.Contains(entry.Provider) && entry.Active == 1 && entry.Scope.State == ResourceScopeState.Active)
            .GroupBy(entry => entry.Capability).Where(group => group.Count() == 1).Select(group => new ProvidedService(group.Key, group.Single().Version))
            .OrderBy(item => item.CapabilityId.Value, StringComparer.Ordinal).ToArray());
    }

    internal bool HasPublished(PluginInstanceId instance, CapabilityId capability)
    {
        lock (_gate) return _entries.Any(entry => entry.Provider == instance && entry.Capability == capability && entry.Active == 1);
    }

    internal bool HasHealthyConsumers(PluginInstanceId instance)
    {
        lock (_gate) return _entries.Any(entry => entry.Provider == instance && entry.Active == 1 && Volatile.Read(ref entry.Consumers) > 0);
    }

    private static void ValidateOwner(PluginManifest manifest, PluginInstanceId instance)
    {
        if (instance.Value == Guid.Empty || PluginManifestValidator.CheckShape(manifest).Count != 0)
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
    }

    private static void ValidateControlContract(Type contract)
    {
        var interfaces = new[] { contract }.Concat(contract.GetInterfaces()).ToArray();
        if (interfaces.Any(ServiceContractShape.IsManagementControl)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        if (!contract.IsInterface || interfaces.Any(type => !type.IsVisible) ||
            typeof(IDisposable).IsAssignableFrom(contract) || typeof(IAsyncDisposable).IsAssignableFrom(contract))
            throw new ServiceAccessException(PluginFailureCode.Incompatible);
        ServiceContractShape.Validate(contract);
        if (interfaces.Any(type => type.Namespace == "MoDi.App.Contracts.Transports" || type == typeof(IServicePublisher) ||
            type == typeof(IServiceResolver) || type == typeof(IResourceScope) || type == typeof(IServiceConsumerContext)))
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
    }

    private IServiceRegistration Publish<T>(PluginManifest manifest, PluginInstanceId instance, OwnedResourceScope scope,
        CapabilityId capability, Func<IServiceConsumerContext, T> factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        return PublishFactory(manifest, instance, scope, capability, (context, _) => Task.FromResult(factory(context)));
    }
    private IServiceRegistration PublishFactory<T>(PluginManifest manifest, PluginInstanceId instance, OwnedResourceScope scope,
        CapabilityId capability, Func<IServiceBindingContext, CancellationToken, Task<T>> factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        ValidateControlContract(typeof(T));
        var declaration = manifest.ProvidedServices.SingleOrDefault(service => service.CapabilityId == capability);
        if (declaration == null ||
            (_reserved.TryGetValue(capability, out var protectedOwner) && protectedOwner != manifest.Id))
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var version = declaration.ContractVersion;
        var entry = new Entry(instance, capability, version, typeof(T), async (context, token) => await factory(context, token).ConfigureAwait(false), scope);
        var registration = new Registration(this, entry);
        entry.Cleanup = scope.TrackCleanup(() => new ValueTask(registration.ReleaseAsync(CancellationToken.None)));
        lock (_gate)
        {
            if (scope.State != ResourceScopeState.Active || entry.Released)
                throw new ServiceAccessException(PluginFailureCode.Unavailable);
            if (_entries.Count >= 256 || _entries.Any(existing => existing.Provider == instance && existing.Capability == capability))
                throw new InvalidOperationException("Duplicate service or registry budget exceeded");
            entry.Active = 1;
            _entries.Add(entry);
        }
        return registration;
    }

    private async Task<IServiceLease<T>> AcquireAsync<T>(PluginManifest manifest, ConsumerContext context,
        OwnedResourceScope scope, CapabilityId capability, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateControlContract(typeof(T));
        var dependency = manifest.ServiceDependencies.SingleOrDefault(dependency => dependency.CapabilityId == capability)
            ?? throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        Entry entry;
        lock (_gate)
        {
            if (scope.State != ResourceScopeState.Active) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            var candidates = _entries.Where(item => item.Capability == capability && item.Active == 1 &&
                item.Scope.State == ResourceScopeState.Active).ToArray();
            if (candidates.Length == 0) throw new ServiceAccessException(PluginFailureCode.DependencyMissing);
            if (candidates.Length != 1) throw new ServiceAccessException(PluginFailureCode.Incompatible);
            entry = candidates[0];
            if (entry.Contract != typeof(T) || !_compatible(dependency.ContractRange, entry.Version))
                throw new ServiceAccessException(PluginFailureCode.Incompatible);
            Interlocked.Increment(ref entry.Consumers);
        }
        var lease = new Lease<T>(entry, scope, binding => { lock (_gate) entry.Bindings.Remove(binding); });
        lock (_gate) entry.Bindings.Add(lease);
        try
        {
            lease.AttachOwners();
            cancellationToken.ThrowIfCancellationRequested();
            lease.CheckActive();
            using (lease.EnterCall())
            using (var factoryLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Resources.StoppingToken))
            {
                factoryLifetime.Token.ThrowIfCancellationRequested();
                var target = await entry.Factory(new BindingContext(context.PluginId, context.InstanceId, context.Business, lease.Resources), factoryLifetime.Token).ConfigureAwait(false);
                lease.SetTarget((T)(target ?? throw new InvalidOperationException("Service factory returned null")));
            }
            cancellationToken.ThrowIfCancellationRequested();
            lease.CheckActive();
            return lease;
        }
        catch (Exception error)
        {
            try { await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            throw;
        }
    }

    private Task ReleaseAsync(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Release != null) return entry.Release;
            if (entry.Active == 1 && entry.Scope.State == ResourceScopeState.Active && Volatile.Read(ref entry.Consumers) > 0)
                return Task.FromException(new InvalidOperationException("Healthy consumers still use this provider"));
            entry.Released = true;
            Volatile.Write(ref entry.Active, 0);
            var bindings = entry.Bindings.ToArray();
            return entry.Release = Task.Run(async () =>
            {
                await Task.WhenAll(bindings.Select(binding => binding.ReleaseAsync().AsTask())).ConfigureAwait(false);
                lock (_gate) _entries.Remove(entry);
                entry.Cleanup?.Dispose();
            });
        }
    }

    private sealed class Entry(PluginInstanceId provider, CapabilityId capability, string version, Type contract,
        Func<IServiceBindingContext, CancellationToken, Task<object>> factory, OwnedResourceScope scope)
    {
        internal PluginInstanceId Provider { get; } = provider;
        internal CapabilityId Capability { get; } = capability;
        internal string Version { get; } = version;
        internal Type Contract { get; } = contract;
        internal Func<IServiceBindingContext, CancellationToken, Task<object>> Factory { get; } = factory;
        internal OwnedResourceScope Scope { get; } = scope;
        internal int Active, Consumers;
        internal bool Released;
        internal Task? Release;
        internal IDisposable? Cleanup;
        internal HashSet<IBinding> Bindings { get; } = [];
    }
    private interface IBinding { ValueTask ReleaseAsync(); }
    private sealed record ConsumerContext(PluginId PluginId, PluginInstanceId InstanceId, BusinessInstanceRequest? Business) : IServiceConsumerContext;
    private sealed record BindingContext(PluginId PluginId, PluginInstanceId InstanceId, BusinessInstanceRequest? Business,
        IResourceScope Resources) : IServiceBindingContext;
    private sealed class Publisher(ScopedServiceRegistry registry, PluginManifest manifest, PluginInstanceId instance, OwnedResourceScope resources) : IServicePublisher
    {
        public IServiceRegistration Publish<T>(CapabilityId capability, Func<IServiceConsumerContext, T> factory) where T : class =>
            registry.Publish(manifest, instance, resources, capability, factory);
        public IServiceRegistration PublishAsyncFactory<T>(CapabilityId capability, Func<IServiceBindingContext, CancellationToken, Task<T>> factory) where T : class =>
            registry.PublishFactory(manifest, instance, resources, capability, factory);
    }
    private sealed class Resolver(ScopedServiceRegistry registry, PluginManifest manifest, ConsumerContext context, OwnedResourceScope resources) : IServiceResolver
    {
        public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class =>
            registry.AcquireAsync<T>(manifest, context, resources, capability, cancellationToken);
    }
    private sealed class Registration(ScopedServiceRegistry registry, Entry entry) : IServiceRegistration
    {
        public Task ReleaseAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return registry.ReleaseAsync(entry);
        }
    }
    private sealed class Lease<T>(Entry entry, OwnedResourceScope consumer, Action<IBinding> removed) : IServiceLease<T>, IBinding where T : class
    {
        private readonly object _gate = new();
        private int _released;
        private int _calls;
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _release;
        private IDisposable? _consumerCleanup, _providerCleanup;
        private Exception? _cleanupFailure;
        internal OwnedResourceScope Resources { get; } = CreateBindingResources(consumer);
        private static OwnedResourceScope CreateBindingResources(OwnedResourceScope consumer)
        {
            var scope = new OwnedResourceScope();
            scope.WorkFaulted += consumer.ReportChildWorkFailure;
            return scope;
        }
        private T? _facade;
        internal void CheckActive()
        {
            if (Volatile.Read(ref _released) != 0 || Volatile.Read(ref entry.Active) != 1 ||
                consumer.State != ResourceScopeState.Active || entry.Scope.State != ResourceScopeState.Active || Resources.State != ResourceScopeState.Active ||
                Volatile.Read(ref _cleanupFailure) != null)
                throw new ServiceAccessException(PluginFailureCode.Unavailable);
        }
        internal void AttachOwners()
        {
            lock (_gate)
            {
                CheckActive();
                _consumerCleanup = consumer.TrackCleanup(DisposeAsync, Resources);
                _providerCleanup = entry.Scope.TrackCleanup(DisposeAsync, Resources);
            }
        }
        internal IDisposable EnterCall()
        {
            lock (_gate) { CheckActive(); _calls++; return new Call(this); }
        }
        internal void SetTarget(T target)
        {
            _facade = DispatchProxy.Create<T, ScopeCheckedServiceProxy>();
            ((ScopeCheckedServiceProxy)(object)_facade).Configure(target, EnterCall, CheckActive, Resources.StoppingToken,
                error => Interlocked.CompareExchange(ref _cleanupFailure, OwnedResourceScope.SanitizeCrossContextException(error), null));
        }
        public T Service { get { CheckActive(); return _facade ?? throw new ServiceAccessException(PluginFailureCode.Unavailable); } }
        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                Volatile.Write(ref _released, 1);
                if (_calls == 0) _drained.TrySetResult();
                return new ValueTask(_release ??= Task.Run(async () =>
                {
                    try { await Resources.RequestStopAsync().ConfigureAwait(false); }
                    catch (Exception) { /* StopAsync below retains this same invalidation failure. */ }
                    await _drained.Task.ConfigureAwait(false);
                    var errors = new List<Exception>();
                    try { await Resources.StopAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception error) { errors.Add(error); }
                    if (Volatile.Read(ref _cleanupFailure) is { } failure) errors.Add(failure);
                    if (errors.Count != 0) throw new AggregateException("Service binding cleanup incomplete", errors);
                    _consumerCleanup?.Dispose(); _providerCleanup?.Dispose();
                    Interlocked.Decrement(ref entry.Consumers); removed(this);
                }));
            }
        }
        public ValueTask ReleaseAsync() => DisposeAsync();
        private sealed class Call(Lease<T> owner) : IDisposable
        {
            private int _returned;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _returned, 1) != 0) return;
                lock (owner._gate) if (--owner._calls == 0 && owner._released != 0) owner._drained.TrySetResult();
            }
        }
    }
}

/// <summary>Control-call guard; reflection/same-process malicious code is outside its guarantee.</summary>
public class ScopeCheckedServiceProxy : DispatchProxy
{
    private object _target = null!;
    private Func<IDisposable> _enter = null!;
    private Action _check = null!;
    private CancellationToken _stopping;
    private Action<Exception> _cleanupFailed = null!;
    internal void Configure(object target, Func<IDisposable> enter, Action check, CancellationToken stopping, Action<Exception> cleanupFailed)
    { _target = target; _enter = enter; _check = check; _stopping = stopping; _cleanupFailed = cleanupFailed; }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.ReturnType.IsGenericType && targetMethod.ReturnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            _check();
            return ScopedStreamCall.Create(_target, targetMethod, args, _enter, _check, _stopping, _cleanupFailed);
        }
        return ScopedAsyncCall.Invoke(_target, targetMethod, args, _enter, _check, _stopping);
    }
}
