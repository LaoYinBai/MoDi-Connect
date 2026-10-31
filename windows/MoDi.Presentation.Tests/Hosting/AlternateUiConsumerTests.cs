using Avalonia.Controls;
using Avalonia.Interactivity;
using Community.Sample.Ui;
using MoDi.App.Contracts.Plugins;
using MoDi.Presentation.Tests.TestDoubles;
using MoDi.Runtime;

namespace MoDi.Presentation.Tests.Hosting;

[Collection("Avalonia UI")]
public sealed class AlternateUiConsumerTests
{
    [Fact]
    public void Independent_ui_uses_public_backend_commands_and_unmount_preserves_backend()
    {
        var app = TestApplicationHost.Ensure(); var root = new AlternateUiPlugin(); var scope = new OwnedResourceScope();
        OfficialUiPluginTests.Complete(root.InitializeAsync(new Context(scope), CancellationToken.None));
        var receiver = new RecordingReceiverStatusSource(); var backend = OfficialUiPluginTests.Backend(receiver);
        var mount = root.Mount(app, backend);
        var button = Assert.IsType<StackPanel>(mount.Window.Content).Children.OfType<Button>().Single();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        // The provided test backend completes synchronously. A real UI must track/cancel its own response task.
        Assert.Equal(0.5, backend.Audio.Snapshot.Volume);
        OfficialUiPluginTests.Complete(mount.UnmountAsync(CancellationToken.None));
        receiver.Publish(SnapshotFactory.Receiver(MoDi.App.Contracts.ReceiverState.Streaming));
        Assert.Equal(MoDi.App.Contracts.ReceiverState.Streaming, backend.Receiver.Snapshot.State);
        OfficialUiPluginTests.Complete(root.ReleaseAsync(CancellationToken.None)); OfficialUiPluginTests.Complete(scope.StopAsync(CancellationToken.None));
    }
    private sealed record Context(IResourceScope Resources) : IPluginContext
    {
        public PluginId PluginId => AlternateUiPlugin.Declaration.Id;
        public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public IServiceResolver Services => throw new InvalidOperationException("Example must not reach private host services");
    }
}
