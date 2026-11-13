using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolRecordRoutesTests
{
    [Fact]
    public void Revoking_an_old_route_cannot_remove_its_replacement_or_route_to_another_session()
    {
        var routes = new ProtocolRecordRoutes<object>(2);
        var oldOwner = new object();
        var newOwner = new object();
        var other = new object();
        var first = new byte[16]; first[0] = 1;
        var second = new byte[16]; second[0] = 2;
        var unrelated = new byte[16]; unrelated[0] = 3;
        var stale = routes.Register(first, oldOwner);
        var survivor = routes.Register(second, other);
        Assert.Throws<InvalidOperationException>(() => { routes.Register(first, newOwner); });
        Assert.Throws<InvalidOperationException>(() => { routes.Register(unrelated, newOwner); });
        Assert.True(routes.Remove(stale));
        var current = routes.Register(first, newOwner);
        Assert.False(routes.Remove(stale));
        Assert.Same(newOwner, routes.Find(first));
        Assert.Same(other, routes.Find(second));
        Assert.Null(routes.Find(unrelated));
        Assert.True(routes.Remove(current));
        Assert.True(routes.Remove(survivor));
    }
}
