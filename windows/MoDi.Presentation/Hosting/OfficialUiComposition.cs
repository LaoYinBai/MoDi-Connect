using MoDi.App.Contracts;
using MoDi.Presentation.About;
using MoDi.Presentation.Onboarding;
using MoDi.Presentation.P2p;
using MoDi.Presentation.Settings;
using MoDi.Presentation.Shell;
using MoDi.Presentation.Stage;
using MoDi.Ui.Avalonia;

namespace MoDi.Presentation.Hosting;

/// <summary>Official UI assembly owns the complete existing page/view-model graph. Services are borrowed.</summary>
public static class OfficialUiComposition
{
    public static AppShellViewModel Create(IAvaloniaUiBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var navigation = new NavigationViewModel();
        var features = backend.Features.Select(feature => new NavigatingFeature(feature, navigation));
        return new AppShellViewModel(backend.Appearance, navigation,
            new TopBarViewModel(navigation, backend.Appearance), new FeatureRailViewModel(backend.Appearance, features),
            new StatusBarViewModel(backend.Receiver, backend.Audio), new BridgeStageViewModel(backend.Receiver, backend.Appearance, backend.Clock),
            new PairedDevicesViewModel(backend.Pairing), new QrPairingViewModel(backend.Pairing, backend.Clock),
            new SettingsPageViewModel(new StartupCardViewModel(backend.Startup), new ThemeCardViewModel(backend.Appearance),
                new CustomAppearanceCardViewModel(backend.Appearance, backend.Images), new NetworkStatusCardViewModel(backend.Network),
                new PersonalizationResetCardViewModel(backend.Personalization), new PluginManagerCardViewModel(backend.Plugins), new LogExportCardViewModel(backend.Logs)),
            new AboutPageViewModel(backend.Content, backend.Navigation, backend.Clipboard, backend.Logs, backend.ProductVersion),
            backend.Onboarding == null ? null : new OnboardingViewModel(backend.Onboarding));
    }
    private sealed class NavigatingFeature(IBuiltInFeature feature, NavigationViewModel navigation) : IBuiltInFeature
    {
        public BuiltInFeatureDescriptor Descriptor => feature.Descriptor;
        public async Task<OperationResult> ActivateAsync(CancellationToken token)
        {
            var result = await feature.ActivateAsync(token);
            if (result.IsSuccess && Descriptor.Id == "audio") navigation.NavigateCommand.Execute(AppPage.Main);
            return result;
        }
    }
}
