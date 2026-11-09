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
using MoDi.App.Contracts.Plugins;
using MoDi.Runtime;

namespace MoDi.Desktop.Composition;

public sealed class ProductionComposition : IDisposable
{
    private readonly IDisposable? _receiverOwner;
    private bool _disposed;
    private AppShellViewModel? _shell;
    private readonly object _initializationGate = new();
    private Task<OperationResult>? _backendInitialization;
    private readonly PluginRuntimeHost _kernel;
    private readonly NextCoreProductComposition? _product;
    private readonly AvaloniaUiPluginRegistration _uiRegistration;
    private IAvaloniaUiPlugin? _uiPlugin;
    private Task? _shutdownTask;
    private bool _uiMounted;

    private ProductionComposition(
        IReceiverRuntime? runtime,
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
        IPluginCatalogService? pluginCatalogOverride, AvaloniaUiPluginRegistration? uiRegistration = null,
        NextCoreProductComposition? product = null, NextCoreWindowsClient? client = null)
    {
        _receiverOwner = receiverOwner;
        _product = product; _kernel = product?.Host ?? new([]);
        Receiver = client is not null ? client : new ReceiverStatusAdapter(runtime!);
        Pairing = client is not null ? client : new PairingAdapter(runtime!, timeProvider, payload => QrCodeHelper.GeneratePng(payload));
        Audio = client is not null ? client : new AudioSettingsAdapter(runtime!);
        Network = client is not null ? client.Network : new NetworkStatusAdapter(runtime!, localAddressResolver);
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
        Plugins = pluginCatalogOverride ?? product?.PluginCatalog ?? new BuiltInFeatureCatalogService([AudioFeature], ApplicationVersion());

        UiServices = new AvaloniaUiBackend(Receiver, Pairing, Audio, Network, Appearance, ImageSelection, Startup,
            PersonalizationReset, Logs, Markdown, ExternalNavigation, Clipboard, Plugins, [AudioFeature],
            ApplicationVersion(), timeProvider, onboardingService, product?.PluginImports, product?.PluginCompanions, product?.BusinessInstances, product?.PeerConnections);
        _uiRegistration = uiRegistration ?? new(OfficialUiPlugin.Declaration, () => new OfficialUiPlugin());
        if (product == null) _kernel.RegisterExternal(new(_uiRegistration.Manifest, () =>
            _uiPlugin = _uiRegistration.Create() ?? throw new InvalidOperationException("UI factory returned null")));
    }

    public IReceiverStatusSource Receiver { get; }
    public IPairingService Pairing { get; }
    public IAudioSettingsCommands Audio { get; }
    public IStateSource<NetworkStatusSnapshot> Network { get; }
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
    internal bool KernelBootstrapped => _kernel.CoreBootstrapSucceeded;
    internal PluginRuntimeHost ApplicationHost => _kernel;
    // Compatibility entry until the window host migrates to IAvaloniaUiPlugin.
    public AppShellViewModel Shell => _shell ??= OfficialUiComposition.Create(UiServices);

    public static async Task<ProductionComposition> CreateAsync(
        ProductionHostContext hostContext,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        ProductionComposition? composition = null; NextCoreProductComposition? product = null;
        var presentationContext = SynchronizationContext.Current;
        var client = new NextCoreWindowsClient(() => product!, presentationContext);
        var registration = hostContext.UiPlugin ?? new(OfficialUiPlugin.Declaration, () => new OfficialUiPlugin());
        var paths = hostContext.ProfileRootOverride is { } profile ? new ApplicationDataPaths(profile) : ApplicationDataPaths.CreateDefault();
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
        product = NextCoreProductComposition.OpenNative(paths.RootDirectory, [
            new(NextCoreWindowsClient.Declaration, () => client),
            new(registration.Manifest, () => composition!._uiPlugin = registration.Create())]);
        composition = new ProductionComposition(
            null,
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
            null,
            startupOverride: null,
            appearanceOverride: null,
            markdownOverride: null,
            logExportOverride: null,
            pluginCatalogOverride: null, uiRegistration: registration, product: product, client: client);
        return composition;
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
            dependencies.PluginCatalogOverride, dependencies.UiPlugin);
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
        lock (_initializationGate) return _backendInitialization ??= InitializeBackendCoreAsync(cancellationToken);
    }
    private async Task<OperationResult> InitializeBackendCoreAsync(CancellationToken token)
    {
        if (_product != null) await _product.InitializeAsync(token).ConfigureAwait(false);
        else await _kernel.InitializeAsync().WaitAsync(token).ConfigureAwait(false);
        return await Receiver.InitializeAsync(token).ConfigureAwait(false);
    }
    public async Task<IAvaloniaUiAttachment> MountUiAsync(Avalonia.Application application, CancellationToken token)
    {
        await InitializeBackendAsync(token);
        if (_product == null) await _kernel.ActivateExternalAsync(_uiRegistration.Manifest.Id).WaitAsync(token);
        token.ThrowIfCancellationRequested();
        var attachment = (_uiPlugin ?? throw new InvalidOperationException("Selected UI not activated")).Mount(application, UiServices); _uiMounted = true; return attachment;
    }

    public void Dispose()
    {
        var cleanup = ShutdownAsync(CancellationToken.None);
        if (!cleanup.IsCompleted && _uiMounted && Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("Await ShutdownAsync before exiting the UI dispatcher");
        cleanup.GetAwaiter().GetResult();
    }

    public Task ShutdownAsync(CancellationToken cancellationToken)
    {
        // Starts native UI detach inline when called on dispatcher, before asynchronous host teardown.
        var ui = _uiPlugin?.ReleaseAsync(CancellationToken.None) ?? Task.CompletedTask;
        Task cleanup; lock (_initializationGate) cleanup = _shutdownTask ??= ShutdownCoreAsync(ui);
        return cancellationToken.CanBeCanceled ? cleanup.WaitAsync(cancellationToken) : cleanup;
    }
    private async Task ShutdownCoreAsync(Task ui)
    {
        var errors = new List<Exception>();
        try { await ui.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { if (_product != null) await _product.ShutdownAsync(default).ConfigureAwait(false); else await _kernel.ShutdownAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        if (_backendInitialization != null)
        {
            try { await _backendInitialization.ConfigureAwait(false); }
            catch (Exception error) { MoDi.Core.Infrastructure.Log.D("Shutdown", $"Backend initialization ended: {error.GetType().Name}"); }
        }
        if (_disposed) return;
        _disposed = true;
        MoDi.Core.Infrastructure.Log.I("Shutdown", "Production composition teardown started");
        try { _shell?.Dispose(); } catch (Exception error) { errors.Add(error); }
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Shell disposed");
        try { (Network as IDisposable)?.Dispose(); } catch (Exception error) { errors.Add(error); }
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Network disposed");
        try { (Audio as IDisposable)?.Dispose(); } catch (Exception error) { errors.Add(error); }
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Audio disposed");
        try { Pairing.Dispose(); } catch (Exception error) { errors.Add(error); }
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Pairing disposed");
        try { Receiver.Dispose(); } catch (Exception error) { errors.Add(error); }
        MoDi.Core.Infrastructure.Log.D("Shutdown", "Receiver disposed");
        try { _receiverOwner?.Dispose(); } catch (Exception error) { errors.Add(error); }
        MoDi.Core.Infrastructure.Log.I("Shutdown", "Production composition teardown completed");
        if (errors.Count > 0) throw new AggregateException("Application cleanup incomplete", errors);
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
