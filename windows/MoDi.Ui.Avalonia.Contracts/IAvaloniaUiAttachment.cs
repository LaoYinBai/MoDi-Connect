using Avalonia.Controls;

namespace MoDi.Ui.Avalonia;

/// <summary>One UI-owned window and resource lifetime, never a backend/application lifetime.</summary>
public interface IAvaloniaUiAttachment : IAsyncDisposable
{
    Window Window { get; }
    /// <summary>Explicit user exit intent. Unmounting must never emit this event.</summary>
    event EventHandler? ExitRequested;
    void ShowFailure(string code, string userMessage);
    Task OnBackendInitializedAsync(CancellationToken cancellationToken);
    /// <summary>Caller cancellation ends only the wait; retained cleanup must still finish.</summary>
    Task UnmountAsync(CancellationToken cancellationToken);
}
