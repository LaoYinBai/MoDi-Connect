using System;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace MoDi.Desktop.Composition;

public sealed record ProductionHostContext(
    Func<IStorageProvider?> StorageProviderAccessor,
    Func<IClipboard?> ClipboardAccessor,
    string? CommunityWebsiteUrl)
{
    public MoDi.Ui.Avalonia.AvaloniaUiPluginRegistration? UiPlugin { get; init; }
    internal string? ProfileRootOverride { get; init; }
}
