using Avalonia;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Ui.Avalonia;

/// <summary>Platform-scoped plugin role. Mount/unmount operate on the UI dispatcher.
/// Generic Runtime sees only IPlugin and never needs to reference Avalonia.</summary>
public interface IAvaloniaUiPlugin : IPlugin
{
    IAvaloniaUiAttachment Mount(Application application, IAvaloniaUiBackend backend);
}
