using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public interface INestedTaskService { Task<Task<int>> ReadAsync(); }
public interface ICustomSequence : IAsyncEnumerable<int> { }
public interface ICustomSequenceService { ICustomSequence Read(); }
public interface ILeakedScopeService { Task<IResourceScope> GetScopeAsync(); }

public sealed class AsyncServiceAdmissionTests
{
    [Fact] public Task Nested_untracked_task_is_rejected() => Reject<INestedTaskService>();
    [Fact] public Task Unwrapped_stream_subtype_is_rejected() => Reject<ICustomSequenceService>();
    [Fact] public Task Resource_authority_cannot_escape_in_an_async_result() => Reject<ILeakedScopeService>();
    private static async Task Reject<T>() where T : class
    {
        var scope = new OwnedResourceScope(); var registry = new ScopedServiceRegistry(); var cap = CapabilityId.Parse("test.admission");
        var manifest = PluginDependencyGraphTests.Manifest("test.admission-provider") with { ProvidedServices = [new(cap, "0.1.0")] };
        Assert.Throws<ServiceAccessException>(() => registry.BindPublisher(manifest, PluginInstanceId.New(), scope).Publish<T>(cap, _ => null!));
        await scope.StopAsync(CancellationToken.None);
    }
}
