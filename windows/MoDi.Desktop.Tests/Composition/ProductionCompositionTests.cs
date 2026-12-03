using MoDi.Desktop.Adapters;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Platform.Appearance;
using MoDi.Desktop.Platform.Startup;
using MoDi.Desktop.Tests.Adapters;
using MoDi.Desktop.Tests.TestDoubles;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;

public sealed class ProductionCompositionTests
{
    [Fact]
    public void Shipped_desktop_assembly_has_no_Core1_orchestration_or_protocol_codec_dependency()
    {
        var assembly = typeof(ProductionComposition).Assembly;
        Assert.DoesNotContain(assembly.GetTypes(), type => type.FullName is "MoDi.Desktop.AudioEngine" or "MoDi.Desktop.Services.ReceiverController" or "MoDi.Desktop.Connectivity.Receiver.ReceiverLinkRuntime" || type.FullName!.StartsWith("MoDi.Desktop.Links."));
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == "MoDi.Protocol");
    }
    [Fact]
    public async Task Real_production_factory_owns_one_protected_NextCore_host_and_missing_protocol_does_not_prevent_local_ui()
    {
        using var temp = TempDirectory.Create();
        using var composition = await ProductionComposition.CreateAsync(new ProductionHostContext(() => null, () => null, "https://modiconnect.cn") { ProfileRootOverride = temp.Path }, default);
        Assert.Contains(composition.ApplicationHost.Declarations, entry => entry.Id.Value == "core.peers");
        await composition.InitializeBackendAsync(default);
        Assert.True(composition.KernelBootstrapped);
        Assert.Contains(composition.ApplicationHost.Snapshots, entry => entry.Id.Value == "builtin.business.audio" && entry.Protected);
        Assert.Contains(composition.ApplicationHost.Snapshots, entry => entry.Id.Value == "builtin.transport.lan" && entry.Protected);
        Assert.True(composition.Plugins.Snapshot.CanImportExternal);
        Assert.NotNull(composition.UiServices.Connections);
        Assert.NotNull(composition.UiServices.BusinessInstances);
        Assert.NotNull(composition.UiServices.PluginImports);
        Assert.NotNull(composition.UiServices.PluginCompanions);
        Assert.Equal(MoDi.App.Contracts.ReceiverState.Idle, composition.Receiver.Snapshot.State);
        Assert.NotNull(composition.Receiver.Snapshot.ErrorCode);
        var invitation = await composition.Pairing.RefreshQrAsync(default);
        Assert.False(invitation.IsSuccess);
        Assert.Equal("APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION", invitation.ErrorCode);
        Assert.Equal(invitation.ErrorCode, composition.Pairing.Snapshot.ErrorCode);
        Assert.Empty(composition.Pairing.Snapshot.QrPng.ToArray());
        Assert.False((await composition.Pairing.ConnectAsync("not-a-target", default)).IsSuccess);
        Assert.True((await composition.UiServices.Audio.SetVolumeAsync(.35, default)).IsSuccess);
        Assert.Equal(.35, composition.UiServices.Audio.Snapshot.Volume);
        Assert.Contains(composition.ApplicationHost.Snapshots, entry => entry.Id.Value == "builtin.ui.avalonia" && entry.Protected);
        await composition.ShutdownAsync(default);
    }

    [Fact]
    public async Task Selected_ui_is_activated_by_host_without_creating_official_pages_or_owning_backend()
    {
        using var temp = TempDirectory.Create();
        var root = new SelectedUi();
        using var composition = await ProductionComposition.CreateAsync(new ProductionHostContext(() => null, () => null, "https://modiconnect.cn") {
            ProfileRootOverride = temp.Path, UiPlugin = new MoDi.Ui.Avalonia.AvaloniaUiPluginRegistration(SelectedUi.Manifest, () => root)
        }, default);
        await composition.InitializeBackendAsync(CancellationToken.None);
        Assert.Equal(1, root.InitializeCalls);
        await Assert.ThrowsAsync<UiMountObservedException>(() => composition.MountUiAsync(new Avalonia.Application(), CancellationToken.None));
        Assert.Equal(1, root.InitializeCalls);
        Assert.Same(composition.UiServices, root.Backend);
        Assert.Equal(0.5, composition.UiServices.Audio.Snapshot.Volume);
        Assert.False(composition.IsPresentationCreated);
        Assert.True(composition.ApplicationHost.CoreBootstrapSucceeded);
        Assert.Contains(composition.ApplicationHost.Snapshots, item => item.Id.Value == "core.sessions" && item.Protected);
        await root.ReleaseAsync(CancellationToken.None);
        Assert.NotNull(composition.UiServices.Receiver.Snapshot);
    }

    private sealed class SelectedUi : MoDi.Ui.Avalonia.IAvaloniaUiPlugin
    {
        public static MoDi.App.Contracts.Plugins.PluginManifest Manifest => new()
        {
            Id = MoDi.App.Contracts.Plugins.PluginId.Parse("test.selected.ui"), Publisher = "test.community",
            Version = "0.1.0", ApiRange = "^0.1.6", Roles = [MoDi.App.Contracts.Plugins.PluginRole.Ui],
        };
        public int InitializeCalls;
        public MoDi.Ui.Avalonia.IAvaloniaUiBackend? Backend;
        public Task InitializeAsync(MoDi.App.Contracts.Plugins.IPluginContext context, CancellationToken token)
        { InitializeCalls++; return Task.CompletedTask; }
        public MoDi.Ui.Avalonia.IAvaloniaUiAttachment Mount(Avalonia.Application app, MoDi.Ui.Avalonia.IAvaloniaUiBackend backend)
        {
            Backend = backend;
            backend.Audio.SetVolumeAsync(0.5, CancellationToken.None).GetAwaiter().GetResult();
            throw new UiMountObservedException();
        }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }
    private sealed class UiMountObservedException : Exception;
    [Fact]
    public async Task Backend_initializes_without_a_shell_and_detaching_a_ui_does_not_dispose_it()
    {
        using var temp = TempDirectory.Create(); using var composition = Create(temp.Path, out var runtime);
        Assert.False(composition.IsPresentationCreated);
        await composition.InitializeBackendAsync(CancellationToken.None); await composition.InitializeBackendAsync(CancellationToken.None);
        Assert.Equal(1, runtime.InitializeCalls); Assert.False(composition.IsPresentationCreated);
        Assert.True(composition.KernelBootstrapped);
        Assert.False(composition.UiServices.Receiver is IDisposable); Assert.False(composition.UiServices.Pairing is IDisposable);
        var subscriptions = runtime.SnapshotSubscriberCount;
        using (var shell = MoDi.Presentation.Hosting.OfficialUiComposition.Create(composition.UiServices)) { Assert.NotNull(shell.Settings); }
        Assert.Equal(subscriptions, runtime.SnapshotSubscriberCount);
        Assert.True(composition.UiServices.Receiver.Snapshot.StatusMessage.Length > 0);
    }
    [Fact]
    public void Production_composition_builds_each_module_from_real_contracts()
    {
        using var temp = TempDirectory.Create();
        using var composition = Create(temp.Path, out _);

        Assert.IsType<ReceiverStatusAdapter>(composition.Receiver);
        Assert.IsType<PairingAdapter>(composition.Pairing);
        Assert.IsType<AudioSettingsAdapter>(composition.Audio);
        Assert.IsType<NetworkStatusAdapter>(composition.Network);
        Assert.IsType<WindowsStartupService>(composition.Startup);
        Assert.IsType<AppearanceService>(composition.Appearance);
        Assert.NotNull(composition.Shell.Settings);
        Assert.NotNull(composition.Shell.About);
        Assert.DoesNotContain("Build", composition.Shell.About.Version, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch("[0-9a-f]{7,40}", composition.Shell.About.Version);
    }

    [Fact]
    public async Task Initialize_starts_receiver_once_and_loads_all_packaged_markdown()
    {
        using var temp = TempDirectory.Create();
        using var composition = Create(temp.Path, out var runtime);

        var result = await composition.InitializeAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, runtime.InitializeCalls);
        Assert.True(composition.Shell.About.Stories.SelectedItem?.Document.IsLoaded);
        Assert.True(composition.Shell.About.SupportLibrary.SelectedItem?.Document.IsLoaded);
        Assert.True(composition.Shell.About.Sponsors.SelectedItem?.Document.IsLoaded);
        Assert.True(composition.Shell.About.ReleaseNotes.IsLoaded);
        Assert.True(composition.Shell.About.ThirdPartyNotices.IsLoaded);
    }

    [Fact]
    public void Sponsor_destination_defaults_to_the_official_Afdian_page()
    {
        var destinations = ProductionComposition.BuildDestinations("https://modiconnect.cn");

        Assert.Equal(
            new Uri("https://ifdian.net/a/modiconnect"),
            destinations[MoDi.App.Contracts.ExternalDestination.SponsorPage]);
    }

    private static ProductionComposition Create(string root, out TestReceiverRuntime runtime,
        MoDi.Ui.Avalonia.AvaloniaUiPluginRegistration? ui = null)
    {
        runtime = new TestReceiverRuntime();
        return ProductionComposition.CreateForTest(new TestProductionDependencies(
            new MoDi.Desktop.Adapters.ReceiverStatusAdapter(runtime),
            new MoDi.Desktop.Adapters.PairingAdapter(runtime, TimeProvider.System, _ => new byte[] { 1 }),
            new MoDi.Desktop.Adapters.AudioSettingsAdapter(runtime),
            new MoDi.Desktop.Adapters.NetworkStatusAdapter(runtime, new FixedLocalAddressResolver("192.168.1.20")),
            new MemoryRegistryStore(),
            root,
            new RecordingImageSelectionService(),
            new RecordingExternalNavigationService(),
            new RecordingClipboardService(),
            TimeProvider.System) { UiPlugin = ui });
    }
}
