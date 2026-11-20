using MoDi.App.Contracts.Connectivity;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class TemporaryAuthorizationTests
{
    [Fact]
    public void Delayed_completion_uses_original_timestamp_and_cannot_restore_expired_access()
    {
        long now = 800;
        var peer = PeerId.Parse("peer");
        var session = SessionId.Parse("session");
        var window = new TemporaryAuthorization(peer, session, () => now);
        Assert.False(window.RecordVerifiedReconnect(peer, session, 1, 801));
        Assert.Null(window.DeadlineUs);
        Assert.True(window.RecordVerifiedReconnect(peer, session, 1, 100));
        Assert.Equal(100 + TemporaryAuthorization.WindowUs, window.DeadlineUs);

        var delayed = new TemporaryAuthorization(peer, session, () => now);
        now = 100 + TemporaryAuthorization.WindowUs;
        Assert.False(delayed.RecordVerifiedReconnect(peer, session, 1, 100));
        Assert.False(delayed.IsActive);
        Assert.False(delayed.RecordVerifiedReconnect(peer, session, 2, now));
    }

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
        Assert.False(window.RecordVerifiedReconnect(PeerId.Parse("other"), session, 1, now));
        Assert.False(window.RecordVerifiedReconnect(remote, SessionId.Parse("other"), 1, now));
        Assert.Null(window.DeadlineUs);
        Assert.True(window.RecordVerifiedReconnect(remote, session, 1, now));
        var cutoff = now + TemporaryAuthorization.WindowUs;
        Assert.Equal(cutoff, window.DeadlineUs);
        now += 100;
        Assert.True(window.RecordVerifiedReconnect(remote, session, 1, now));
        Assert.True(window.RecordVerifiedReconnect(remote, session, 2, now));
        Assert.False(window.RecordVerifiedReconnect(remote, session, 1, now));
        Assert.Equal(cutoff, window.DeadlineUs);
        now = cutoff;
        Assert.False(window.IsActive);
        Assert.False(window.RecordVerifiedReconnect(remote, session, 3, now));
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
        Assert.False(window.RecordVerifiedReconnect(remote, session, 1, 10));
        Assert.False(window.IsActive);
        Assert.Null(window.DeadlineUs);
    }
}
