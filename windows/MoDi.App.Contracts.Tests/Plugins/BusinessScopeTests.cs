using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class BusinessScopeTests
{
    [Fact]
    public void Local_instance_requires_neither_peer_nor_session()
    {
        Assert.IsType<BusinessScope.LocalScope>(BusinessScope.Local);
    }

    [Fact]
    public void Peer_scope_binds_one_peer_and_does_not_replace_it_in_place()
    {
        var first = Assert.IsType<BusinessScope.PeerScope>(BusinessScope.ForPeer(PeerId.Parse("device-a")));
        var second = BusinessScope.ForPeer(PeerId.Parse("device-b"));
        Assert.Equal(PeerId.Parse("device-a"), first.PeerId);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Uninitialized_peer_cannot_enter_a_peer_scope()
    {
        Assert.Throws<ArgumentException>(() => BusinessScope.ForPeer(default));
    }
}
