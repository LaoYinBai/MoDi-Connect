using System;
using MoDi.App.Contracts;
using MoDi.Desktop.Platform.Startup;

namespace MoDi.Desktop.Composition;

internal sealed record TestProductionDependencies(
    IReceiverStatusSource Receiver,
    IPairingService Pairing,
    IAudioSettingsCommands Audio,
    IStateSource<NetworkStatusSnapshot> Network,
    IRegistryStore RegistryStore,
    string ApplicationDataRoot,
    IImageSelectionService ImageSelection,
    IExternalNavigationService ExternalNavigation,
    IClipboardService Clipboard,
    TimeProvider TimeProvider)
{
    public IStartupService? StartupOverride { get; init; }
    public IAppearanceService? AppearanceOverride { get; init; }
    public IMarkdownContentProvider? MarkdownOverride { get; init; }
    public ILogExportService? LogExportOverride { get; init; }
    public IPluginCatalogService? PluginCatalogOverride { get; init; }
    public MoDi.Ui.Avalonia.AvaloniaUiPluginRegistration? UiPlugin { get; init; }
}
