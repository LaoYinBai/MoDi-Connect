using MoDi.App.Contracts.Plugins;

namespace MoDi.Runtime;

public sealed partial class OwnedResourceScope
{
    private readonly int _childDepth;
    public IChildResourceScope CreateChild()
    {
        lock (_gate)
        {
            EnsureActive(); if (_childDepth >= 32) throw new InvalidOperationException("Resource nesting budget exceeded");
            var resources = new OwnedResourceScope(_maximumEntries, _childDepth + 1);
            var child = new ChildScope(resources);
            child.Registration = TrackCleanup(child.DisposeAsync, resources);
            return child;
        }
    }
    private sealed class ChildScope(OwnedResourceScope resources) : IChildResourceScope
    {
        private readonly object _gate = new();
        private Task? _release;
        internal IDisposable? Registration;
        public IResourceScope Resources => resources;
        public ValueTask DisposeAsync()
        {
            lock (_gate) return new(_release ??= Task.Run(async () =>
            {
                await resources.StopAsync(CancellationToken.None).ConfigureAwait(false);
                Registration?.Dispose(); // Detach only after success; failed ownership stays in parent.
            }));
        }
    }
}
