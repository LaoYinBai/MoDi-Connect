using Avalonia;
using MoDi.App.Contracts.Plugins;
using MoDi.Presentation.Hosting;
using MoDi.Presentation.Tests.TestDoubles;
using MoDi.Runtime;
using MoDi.Ui.Avalonia;

namespace MoDi.Presentation.Tests.Hosting;

[Collection("Avalonia UI")]
public sealed class OfficialUiPluginTests
{
    [Fact]
    public void Plugin_owns_window_mount_but_not_backend_and_can_remount_only_after_cleanup()
    {
        var app = TestApplicationHost.Ensure(); var root = new OfficialUiPlugin(); var scope = new OwnedResourceScope();
        Complete(root.InitializeAsync(new Context(scope), CancellationToken.None));
        var receiver = new RecordingReceiverStatusSource(); var backend = Backend(receiver);
        var mounted = root.Mount(app, backend); var exit = 0; mounted.ExitRequested += (_, _) => exit++;
        Assert.Equal("墨堤", mounted.Window.Title); Assert.Equal(1280, mounted.Window.Width); Assert.Equal(720, mounted.Window.Height);
        Assert.Throws<InvalidOperationException>(() => root.Mount(app, backend));
        Complete(mounted.UnmountAsync(CancellationToken.None)); Assert.Equal(0, exit); Assert.Null(mounted.Window.DataContext);
        receiver.Publish(SnapshotFactory.Receiver(MoDi.App.Contracts.ReceiverState.Streaming));
        var next = root.Mount(app, backend); Assert.NotSame(mounted.Window, next.Window);
        Complete(next.UnmountAsync(CancellationToken.None)); Complete(root.ReleaseAsync(CancellationToken.None));
        Complete(scope.StopAsync(CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => root.Mount(app, backend));
    }
    [Fact]
    public void Resources_added_by_plugin_are_removed_without_removing_host_resources()
    {
        var app = TestApplicationHost.Ensure(); var styles = app.Styles.Count; var dictionaries = app.Resources.MergedDictionaries.Count;
        var localKeys = app.Resources.Keys.Select(key => key.ToString()).Order(StringComparer.Ordinal).ToArray();
        var root = new OfficialUiPlugin(); var scope = new OwnedResourceScope();
        Complete(root.InitializeAsync(new Context(scope), CancellationToken.None));
        var mount = root.Mount(app, Backend(new RecordingReceiverStatusSource()));
        Complete(mount.UnmountAsync(CancellationToken.None));
        Assert.Equal(styles, app.Styles.Count); Assert.Equal(dictionaries, app.Resources.MergedDictionaries.Count);
        Assert.Equal(localKeys, app.Resources.Keys.Select(key => key.ToString()).Order(StringComparer.Ordinal).ToArray());
        Complete(root.ReleaseAsync(CancellationToken.None)); Complete(scope.StopAsync(CancellationToken.None));
    }
    [Fact]
    public void Explicit_window_close_reports_user_exit_but_does_not_dispose_backend()
    {
        var app = TestApplicationHost.Ensure(); var root = new OfficialUiPlugin(); var scope = new OwnedResourceScope();
        Complete(root.InitializeAsync(new Context(scope), CancellationToken.None));
        var receiver = new RecordingReceiverStatusSource(); var mount = root.Mount(app, Backend(receiver)); var exits = 0;
        mount.ExitRequested += (_, _) => exits++;
        mount.Window.Close(); Assert.Equal(1, exits);
        receiver.Publish(SnapshotFactory.Receiver(MoDi.App.Contracts.ReceiverState.Streaming));
        Complete(root.ReleaseAsync(CancellationToken.None)); Complete(scope.StopAsync(CancellationToken.None));
    }
    internal static void Complete(Task work)
    {
        // Pump the real dispatcher in this synchronous native-window test; never block it on a queued detach.
        if (!work.IsCompleted)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            _ = work.ContinueWith(_ => deadline.Cancel(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            Avalonia.Threading.Dispatcher.UIThread.MainLoop(deadline.Token);
        }
        Assert.True(work.IsCompletedSuccessfully, work.Exception?.ToString() ?? "UI cleanup did not finish");
    }
    internal static AvaloniaUiBackend Backend(RecordingReceiverStatusSource receiver) => new(receiver,
        new RecordingPairingService(), new RecordingAudioSettingsService(), new RecordingNetworkStatusSource(),
        new RecordingAppearanceService(), new RecordingImageSelectionService(), new RecordingStartupService(),
        new RecordingPersonalizationResetService(), new RecordingLogExportService(), new RecordingMarkdownContentProvider(),
        new RecordingExternalNavigationService(), new RecordingClipboardService(), new RecordingPluginCatalogService(), [], "1.0.8", TimeProvider.System);
    private sealed record Context(IResourceScope Resources) : IPluginContext
    {
        public PluginId PluginId => OfficialUiPlugin.Declaration.Id;
        public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public IServiceResolver Services => throw new InvalidOperationException("UI initialization must not start backend");
    }
}
