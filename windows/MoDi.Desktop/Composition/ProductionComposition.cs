using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using MoDi.App.Contracts;
using MoDi.Desktop.Adapters;
using MoDi.Desktop.Connectivity.Receiver;
using MoDi.Desktop.Links;
using MoDi.Desktop.Platform.Appearance;
using MoDi.Desktop.Platform.Content;
using MoDi.Desktop.Platform.Features;
using MoDi.Desktop.Platform.Logging;
using MoDi.Desktop.Platform.Onboarding;
using MoDi.Desktop.Platform.Startup;
using MoDi.Desktop.Services;
using MoDi.Presentation.About;
using MoDi.Presentation.Markdown;
using MoDi.Presentation.Onboarding;
using MoDi.Presentation.P2p;
using MoDi.Presentation.Settings;
using MoDi.Presentation.Shell;
using MoDi.Presentation.Stage;
using MoDi.Presentation.Hosting;
using MoDi.Ui.Avalonia;

namespace MoDi.Desktop.Composition;

public sealed class ProductionComposition : IDisposable
{
    private readonly IDisposable? _receiverOwner;
    private bool _disposed;
    private AppShellViewModel? _shell;
    private readonly object _initializationGate = new();
    private Task<OperationResult>? _backendInitialization;

    private ProductionComposition(
        IReceiverRuntime runtime,
        ILocalAddressResolver localAddressResolver,
        IRegistryStore registryStore,
        ApplicationDataPaths paths,
        AppearanceService storedAppearance,
        IOnboardingService? onboardingService,
        IImageSelectionService imageSelection,
        IExternalNavigationService externalNavigation,
        IClipboardService clipboard,
        Func<IStorageProvider?> storageProviderAccessor,
        TimeProvider timeProvider,
        string executablePath,
        string? communityWebsite,
        IDisposable? receiverOwner,
        IStartupService? startupOverride,
        IAppearanceService? appearanceOverride,
        IMarkdownContentProvider? markdownOverride,
        ILogExportService? logExportOverride,
        IPluginCatalogService? pluginCatalogOverride)
    {
        _receiverOwner = receiverOwner;
        Receiver = new ReceiverStatusAdapter(runtime);
        Pairing = new PairingAdapter(runtime, timeProvider, payload => QrCodeHelper.GeneratePng(payload));
        Audio = new AudioSettingsAdapter(runtime);
        Network = new NetworkStatusAdapter(runtime, localAddressResolver);
        Appearance = appearanceOverride ?? storedAppearance;
        ImageSelection = imageSelection;
        Startup = startupOverride ?? new WindowsStartupService(registryStore, executablePath);
        PersonalizationReset = new PersonalizationResetService(storedAppearance);
        Logs = logExportOverride ?? new WindowsLogExportService(
            paths,
            timeProvider,
            new AvaloniaLogArchiveSaveService(storageProviderAccessor));
        Markdown = markdownOverride ?? new EmbeddedMarkdownContentProvider(typeof(ProductionComposition).Assembly);
        ExternalNavigation = externalNavigation;
        Clipboard = clipboard;

        AudioFeature = new BuiltInAudioFeature();
        Plugins = pluginCatalogOverride ?? new BuiltInFeatureCatalogService([AudioFeature], ApplicationVersion());

        UiServices = new AvaloniaUiBackend(Receiver, Pairing, Audio, Network, Appearance, ImageSelection, Startup,
            PersonalizationReset, Logs, Markdown, ExternalNavigation, Clipboard, Plugins, [AudioFeature],
            ApplicationVersion(), timeProvider, onboardingService);
    }

    public ReceiverStatusAdapter Receiver { get; }
    public PairingAdapter Pairing { get; }
    public AudioSettingsAdapter Audio { get; }
    public NetworkStatusAdapter Network { get; }
    public IStartupService Startup { get; }
    public IAppearanceService Appearance { get; }
    public IImageSelectionService ImageSelection { get; }
    public PersonalizationResetService PersonalizationReset { get; }
    public ILogExportService Logs { get; }
    public IMarkdownContentProvider Markdown { get; }
    public IExternalNavigationService ExternalNavigation { get; }
    public IClipboardService Clipboard { get; }
    public BuiltInAudioFeature AudioFeature { get; }
    public IPluginCatalogService Plugins { get; }
    public IAvaloniaUiBackend UiServices { get; }
    internal bool IsPresentationCreated => _shell != null;
    // Compatibility entry until the window host migrates to IAvaloniaUiPlugin.
    public AppShellViewModel Shell => _shell ??= OfficialUiComposition.Create(UiServices);

    public static async Task<ProductionComposition> CreateAsync(
        ProductionHostContext hostContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        var controller = new ReceiverController(new ReceiverLinkRuntime(new LinkManager()));
        var paths = ApplicationDataPaths.CreateDefault();
        var destinations = BuildDestinations(hostContext.CommunityWebsiteUrl);
        var externalNavigation = new WindowsExternalNavigationService(destinations);
        var executablePath = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "MoDi.Desktop.exe");
        var appearance = await AppearanceService.CreateAsync(
            paths,
            TimeProvider.System,
            cancellationToken).ConfigureAwait(false);
        var onboarding = await WindowsOnboardingService.CreateAsync(
            paths,
            TimeProvider.System,
            cancellationToken).ConfigureAwait(false);
        return new ProductionComposition(
            new ReceiverRuntime(controller),
            new LocalAddressResolver(),
            new RegistryStore(),
            paths,
            appearance,
            onboarding,
            new WindowsImageSelectionService(hostContext.StorageProviderAccessor),
            externalNavigation,
            new AvaloniaClipboardService(hostContext.ClipboardAccessor),
            hostContext.StorageProviderAccessor,
            TimeProvider.System,
            executablePath,
            hostContext.CommunityWebsiteUrl,
            controller,
            startupOverride: null,
            appearanceOverride: null,
            markdownOverride: null,
            logExportOverride: null,
            pluginCatalogOverride: null);
    }

    internal static ProductionComposition CreateForTest(TestProductionDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        var paths = new ApplicationDataPaths(dependencies.ApplicationDataRoot);
        return new ProductionComposition(
            dependencies.ReceiverRuntime,
            dependencies.LocalAddressResolver,
            dependencies.RegistryStore,
            paths,
            new AppearanceService(paths),
            onboardingService: null,
            dependencies.ImageSelection,
            dependencies.ExternalNavigation,
            dependencies.Clipboard,
            () => null,
            dependencies.TimeProvider,
            Path.Combine(paths.RootDirectory, "MoDi.Desktop.exe"),
            communityWebsite: null,
            receiverOwner: null,
            dependencies.StartupOverride,
            dependencies.AppearanceOverride,
            dependencies.MarkdownOverride,
            dependencies.LogExportOverride,
            dependencies.PluginCatalogOverride);
    }

    public async Task<OperationResult> InitializeAsync(CancellationToken cancellationToken)
    {
        var receiverResult = await InitializeBackendAsync(cancellationToken);
        Shell.Onboarding?.ShowIfIncomplete();
        await LoadPackagedContentAsync(cancellationToken);
        return receiverResult;
    }

    public Task<OperationResult> InitializeBackendAsync(CancellationToken cancellationToken)
    {
        lock (_initializationGate) return _backendInitialization ??= Receiver.InitializeAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        MoDi.Core.Infrastructure.Log.I("Shutdown", "Production composition teardown started");
        _shell?.Dispose();
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Shell disposed");
        Network.Dispose();
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Network disposed");
        Audio.Dispose();
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Audio disposed");
        Pairing.Dispose();
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Pairing disposed");
        Receiver.Dispose();
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Receiver disposed");
        _receiverOwner?.Dispose();
        MoDi.Core.Infrastructure.Log.I("Shutdown", "Production composition teardown completed");
    }

    private async Task LoadPackagedContentAsync(CancellationToken cancellationToken)
    {
        var about = Shell.About;
        await about.PreloadAsync(cancellationToken);
    }

    internal static Dictionary<ExternalDestination, Uri> BuildDestinations(string? communityWebsite)
    {
        var destinations = new Dictionary<ExternalDestination, Uri>
        {
            [ExternalDestination.SponsorPage] = new("https://ifdian.net/a/modiconnect"),
        };
        if (Uri.TryCreate(communityWebsite, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            destinations[ExternalDestination.CommunityWebsite] = uri;
        return destinations;
    }

    private static string ApplicationVersion()
    {
        var assembly = typeof(ProductionComposition).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return informational?.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

}
