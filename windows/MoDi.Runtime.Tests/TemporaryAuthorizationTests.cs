using MoDi.App.Contracts.Connectivity;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class TemporaryAuthorizationTests
{
    [Fact]
    public void First_verified_reconnect_starts_a_fixed_window_and_late_receipts_cannot_reopen_it()
    {
        long now = 1_000_000;
        var remote = PeerId.Parse("peer");
        var session = SessionId.Parse("session");
        var window = new TemporaryAuthorization(remote, session, () => now);
        Assert.True(window.IsActive);
        Assert.Null(window.DeadlineUs);
        now += TemporaryAuthorization.WindowUs * 2;
        Assert.True(window.IsActive);
        Assert.False(window.RecordVerifiedReconnect(PeerId.Parse("other"), session, 1));
        Assert.False(window.RecordVerifiedReconnect(remote, SessionId.Parse("other"), 1));
        Assert.Null(window.DeadlineUs);
        Assert.True(window.RecordVerifiedReconnect(remote, session, 1));
        var cutoff = now + TemporaryAuthorization.WindowUs;
        Assert.Equal(cutoff, window.DeadlineUs);
        now += 100;
        Assert.True(window.RecordVerifiedReconnect(remote, session, 1));
        Assert.True(window.RecordVerifiedReconnect(remote, session, 2));
        Assert.False(window.RecordVerifiedReconnect(remote, session, 1));
        Assert.Equal(cutoff, window.DeadlineUs);
        now = cutoff;
        Assert.False(window.IsActive);
        Assert.False(window.RecordVerifiedReconnect(remote, session, 3));
        now -= 1;
        Assert.False(window.IsActive);
    }

    [Fact]
    public void Revocation_wins_over_a_reconnect_receipt()
    {
        var remote = PeerId.Parse("peer");
        var session = SessionId.Parse("session");
        var window = new TemporaryAuthorization(remote, session, () => 10);
        window.Revoke();
        Assert.False(window.RecordVerifiedReconnect(remote, session, 1));
        Assert.False(window.IsActive);
        Assert.Null(window.DeadlineUs);
    }
}
