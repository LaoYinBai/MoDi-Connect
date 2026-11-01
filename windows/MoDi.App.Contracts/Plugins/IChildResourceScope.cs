namespace MoDi.App.Contracts.Plugins;

/// <summary>Release only this child and await real cleanup. No parent or host-wide Stop authority.</summary>
public interface IChildResourceScope : IAsyncDisposable
{
    IResourceScope Resources { get; }
}
/// <summary>Optional scope capability, bound to the scope the host supplied to this caller.</summary>
public interface IChildResourceScopeFactory : IResourceScope
{
    IChildResourceScope CreateChild();
}
public static class ResourceScopeExtensions
{
    public static IChildResourceScope CreateChild(this IResourceScope scope) => scope is IChildResourceScopeFactory factory
        ? factory.CreateChild() : throw new ServiceAccessException(PluginFailureCode.Unavailable);
}
