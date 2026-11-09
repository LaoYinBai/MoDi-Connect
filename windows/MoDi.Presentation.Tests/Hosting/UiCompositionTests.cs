using MoDi.App.Contracts;
using MoDi.Presentation.Hosting;
using MoDi.Presentation.Shell;
using MoDi.Presentation.Tests.TestDoubles;
using MoDi.Ui.Avalonia;

namespace MoDi.Presentation.Tests.Hosting;

public sealed class UiCompositionTests
{
    [Fact]
    public void Ui_surface_has_no_backend_lifetime_or_initialization_authority()
    {
        foreach (var property in typeof(IAvaloniaUiBackend).GetProperties())
        {
            Assert.False(typeof(IDisposable).IsAssignableFrom(property.PropertyType));
            Assert.DoesNotContain(property.PropertyType.GetMethods(), method => method.Name is "InitializeAsync" or "Dispose" or "ShutdownAsync" ||
                method.Name == "StopAsync" && !method.GetParameters().Any(parameter => parameter.ParameterType == typeof(MoDi.App.Contracts.Plugins.BusinessInstanceRequest)));
            if (property.PropertyType == typeof(MoDi.App.Contracts.Plugins.IBusinessInstanceCommands)) {
                var stop = property.PropertyType.GetMethod("StopAsync")!;
                Assert.Equal(typeof(MoDi.App.Contracts.Plugins.BusinessInstanceRequest), stop.GetParameters()[0].ParameterType);
                Assert.Equal(typeof(CancellationToken), stop.GetParameters()[1].ParameterType);
            }
        }
    }
    [Fact]
    public void Shell_disposal_does_not_dispose_backend_and_a_new_shell_reads_the_current_snapshot()
    {
        var receiver = new Receiver(); var backend = Backend(receiver);
        var shell = OfficialUiComposition.Create(backend); Assert.NotNull(shell.Settings); Assert.Equal("1.0.8", shell.About.Version);
        shell.Dispose(); Assert.Equal(0, receiver.Disposes);
        receiver.Publish(SnapshotFactory.Receiver(ReceiverState.Streaming));
        using var next = OfficialUiComposition.Create(backend);
        Assert.Equal("已连接", next.StatusBar.StateText); Assert.Equal(0, receiver.Disposes);
    }
    [Fact]
    public async Task Feature_activation_stays_in_backend_but_navigation_is_owned_by_the_ui()
    {
        var feature = new StubBuiltInFeature(); var backend = Backend(new Receiver(), [feature]);
        using var shell = OfficialUiComposition.Create(backend);
        shell.Navigation.NavigateCommand.Execute(AppPage.About);
        await shell.FeatureRail.Items[0].ActivateCommand.ExecuteAsync();
        Assert.Equal(AppPage.Main, shell.Navigation.CurrentPage);
    }
    private static AvaloniaUiBackend Backend(Receiver receiver, IReadOnlyList<IBuiltInFeature>? features = null) => new(
        receiver, new RecordingPairingService(), new RecordingAudioSettingsService(), new RecordingNetworkStatusSource(),
        new RecordingAppearanceService(), new RecordingImageSelectionService(), new RecordingStartupService(),
        new RecordingPersonalizationResetService(), new RecordingLogExportService(), new RecordingMarkdownContentProvider(),
        new RecordingExternalNavigationService(), new RecordingClipboardService(), new RecordingPluginCatalogService(), features ?? [], "1.0.8", TimeProvider.System);
    private sealed class Receiver : IReceiverStatusSource
    {
        public int Disposes; public ReceiverSnapshot Snapshot { get; private set; } = SnapshotFactory.Receiver();
        public event Action<ReceiverSnapshot>? SnapshotChanged;
        public Task<OperationResult> InitializeAsync(CancellationToken token) => throw new InvalidOperationException("UI must not initialize backend");
        public void Publish(ReceiverSnapshot value) { Snapshot = value; SnapshotChanged?.Invoke(value); }
        public void Dispose() => Disposes++;
    }
}
