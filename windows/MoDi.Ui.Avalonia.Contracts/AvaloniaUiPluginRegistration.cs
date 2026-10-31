using MoDi.App.Contracts.Plugins;

namespace MoDi.Ui.Avalonia;

/// <summary>Trusted platform composition selects one admitted, bundled UI root.
/// A declaration is not package admission or permission to execute arbitrary code.</summary>
public sealed class AvaloniaUiPluginRegistration
{
    public PluginManifest Manifest { get; }
    public Func<IAvaloniaUiPlugin> Create { get; }
    public AvaloniaUiPluginRegistration(PluginManifest manifest, Func<IAvaloniaUiPlugin> create)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(create);
        if (!manifest.Roles.Contains(PluginRole.Ui)) throw new ArgumentException("UI role is required", nameof(manifest));
        Manifest = manifest;
        Create = create;
    }
}
