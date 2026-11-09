using MoDi.App.Contracts;

namespace MoDi.Ui.Avalonia;

/// <summary>Edition profile extension. UI borrows updater commands/state; no credential/provider implementation.</summary>
public interface IOfficialAvaloniaUiBackend : IAvaloniaUiBackend
{
    IUpdateService Updates { get; }
}
