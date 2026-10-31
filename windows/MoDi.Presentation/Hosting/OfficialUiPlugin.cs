using Avalonia;
using Avalonia.Threading;
using MoDi.App.Contracts.Plugins;
using MoDi.Ui.Avalonia;

namespace MoDi.Presentation.Hosting;

/// <summary>Static bundled UI plugin. Generic Runtime has no Avalonia dependency or UI-specific branch.</summary>
public sealed class OfficialUiPlugin : IAvaloniaUiPlugin
{
    private readonly object _gate = new();
    private bool _initialized, _releasing;
    private OfficialUiAttachment? _active;
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("builtin.ui.avalonia"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.6",
        Deployment = PluginDeployment.SingleEnd, Roles = [PluginRole.Ui], ProvidedCapabilities = [CapabilityId.Parse("ui.avalonia")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_initialized || _releasing) throw new InvalidOperationException("Fresh UI plugin required");
            context.Resources.Defer(() => new ValueTask(ReleaseAsync(CancellationToken.None))); _initialized = true;
        }
        return Task.CompletedTask;
    }
    public IAvaloniaUiAttachment Mount(Application application, IAvaloniaUiBackend backend)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (!ReferenceEquals(Application.Current, application)) throw new ArgumentException("Mount into the current Avalonia application");
        lock (_gate)
        {
            if (!_initialized || _releasing || _active != null) throw new InvalidOperationException("UI is unavailable or previous mount has not stopped");
            var resources = new OfficialUiResources(application);
            Shell.AppShellViewModel? shell = null;
            try
            {
                shell = OfficialUiComposition.Create(backend);
                var window = new OfficialMainWindow { DataContext = shell };
                return _active = new OfficialUiAttachment(window, shell, resources, attachment => { lock (_gate) { if (ReferenceEquals(_active, attachment)) _active = null; } });
            }
            catch { shell?.Dispose(); resources.Dispose(); throw; }
        }
    }
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        OfficialUiAttachment? active;
        lock (_gate) { _releasing = true; active = _active; }
        return active?.UnmountAsync(cancellationToken) ?? Task.CompletedTask;
    }
}
