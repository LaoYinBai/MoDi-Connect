using Avalonia;
using MoDi.App.Contracts.Plugins;
using MoDi.Ui.Avalonia;

namespace Community.Sample.Ui;

/// <summary>Independent SDK consumer: no official presentation, runtime implementation or native transport reference.</summary>
public sealed class AlternateUiPlugin : IAvaloniaUiPlugin
{
    private bool _initialized, _releasing;
    private AlternateUiAttachment? _active;
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("community.sample.ui"), Publisher = "community.samples", Version = "0.1.0", ApiRange = "^0.1.6",
        Deployment = PluginDeployment.SingleEnd, Roles = [PluginRole.Ui], ProvidedCapabilities = [CapabilityId.Parse("ui.sample")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_initialized || _releasing) throw new InvalidOperationException("Fresh plugin required");
        context.Resources.Defer(() => new ValueTask(ReleaseAsync(CancellationToken.None))); _initialized = true;
        return Task.CompletedTask;
    }
    public IAvaloniaUiAttachment Mount(Application application, IAvaloniaUiBackend backend)
    {
        Avalonia.Threading.Dispatcher.UIThread.VerifyAccess();
        if (!_initialized || _releasing || _active != null) throw new InvalidOperationException("Previous UI must stop first");
        return _active = new AlternateUiAttachment(backend, () => _active = null);
    }
    public Task ReleaseAsync(CancellationToken token)
    {
        _releasing = true;
        return _active?.UnmountAsync(token) ?? Task.CompletedTask;
    }
}
