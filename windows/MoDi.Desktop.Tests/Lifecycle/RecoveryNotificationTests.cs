using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Desktop.Platform.Notifications;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Desktop.Tests.Lifecycle;

public sealed class RecoveryNotificationTests
{
    [Fact]
    public async Task Five_attempts_submit_once_without_window_and_denial_remains_queryable()
    {
        var calls = 0;
        var target = new RecoveryTarget(PeerId.Parse("confirmed.peer"), SessionId.Parse(Guid.NewGuid().ToString()),
            BusinessInstanceId.New(), ExecutionGeneration.From(1), TransportProviderId.Parse("transport.lan"));
        var sink = new WindowsRecoveryNotificationSink(target, (_, _) => { calls++; throw new UnauthorizedAccessException(); });
        var recovery = new RecoveryOperation(target, () => true, _ => Task.FromResult(true),
            (_, _, _) => Task.FromResult<ITransportConnection?>(null), sink.NotifyExhausted, TimeSpan.Zero);
        await recovery.RunAsync(); await recovery.RunAsync();
        Assert.Equal(5, recovery.Snapshot.Attempts); Assert.Equal(1, calls);
        Assert.True(recovery.Snapshot.NotificationFailed); Assert.NotNull(sink.LastFailureCode);
        await recovery.StopAsync();
    }
    [Fact]
    public void Asynchronous_OS_rejection_is_not_misreported_as_confirmed_delivery()
    {
        Action<string>? reject = null;
        var target = new RecoveryTarget(PeerId.Parse("confirmed.peer"), SessionId.Parse(Guid.NewGuid().ToString()),
            BusinessInstanceId.New(), ExecutionGeneration.From(1), TransportProviderId.Parse("transport.lan"));
        var calls = 0;
        var sink = new WindowsRecoveryNotificationSink(target, (tag, callback) => { calls++; Assert.Equal(16, tag.Length); reject = callback; });
        sink.NotifyExhausted(target); Assert.Null(sink.LastFailureCode);
        sink.NotifyExhausted(target); Assert.Equal(1, calls);
        Assert.Throws<ArgumentException>(() => sink.NotifyExhausted(target with { Business = BusinessInstanceId.New() }));
        Assert.False(sink.DeliveryConfirmed);
        reject!("OS_REJECTED"); Assert.Equal("OS_REJECTED", sink.LastFailureCode);
    }
}
