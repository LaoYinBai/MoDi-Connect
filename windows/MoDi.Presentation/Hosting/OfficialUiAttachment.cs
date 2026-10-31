using Avalonia.Controls;
using Avalonia.Threading;
using MoDi.Presentation.Shell;
using MoDi.Ui.Avalonia;

namespace MoDi.Presentation.Hosting;

internal sealed class OfficialUiAttachment : IAvaloniaUiAttachment
{
    private readonly OfficialMainWindow _window;
    private readonly AppShellViewModel _shell;
    private readonly OfficialUiResources _resources;
    private readonly Action<OfficialUiAttachment> _stopped;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _detachStarted;
    private Task? _cleanup;
    private readonly CancellationTokenSource _uiLifetime = new();
    private Task? _loading;
    public OfficialUiAttachment(OfficialMainWindow window, AppShellViewModel shell, OfficialUiResources resources, Action<OfficialUiAttachment> stopped)
    {
        _window = window; _shell = shell; _resources = resources; _stopped = stopped;
        _window.ExitRequested += OnExitRequested;
    }
    public Window Window => _window;
    public event EventHandler? ExitRequested;
    public void ShowFailure(string code, string userMessage)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (Volatile.Read(ref _detachStarted) != 0) return;
        if (_window.Content is not Control shell) return;
        var overlay = new Border
        {
            Margin = new Avalonia.Thickness(24, 64, 24, 0), Padding = new Avalonia.Thickness(16, 12),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Background = Avalonia.Media.Brushes.DarkRed, CornerRadius = new Avalonia.CornerRadius(8),
            Child = new TextBlock { Foreground = Avalonia.Media.Brushes.White, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = $"{code} · {userMessage}" },
        };
        var root = new Grid(); _window.Content = null; root.Children.Add(shell); root.Children.Add(overlay); _window.Content = root;
    }
    private void OnExitRequested(object? sender, EventArgs args) => ExitRequested?.Invoke(this, EventArgs.Empty);
    public Task OnBackendInitializedAsync(CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (Volatile.Read(ref _detachStarted) != 0) throw new InvalidOperationException("UI is unmounting");
        lock (_gate) return _loading ??= LoadAsync(cancellationToken);
    }
    private async Task LoadAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _uiLifetime.Token);
        _shell.Onboarding?.ShowIfIncomplete(); await _shell.About.PreloadAsync(linked.Token);
    }
    public Task UnmountAsync(CancellationToken cancellationToken)
    {
        // An exit on the dispatcher can complete a previously queued detach inline, rather than
        // blocking the dispatcher on its own queued work during synchronous native Exit.
        if (Dispatcher.UIThread.CheckAccess()) DetachOnUiThread(); else Dispatcher.UIThread.Post(DetachOnUiThread);
        Task cleanup; lock (_gate) cleanup = _cleanup ??= FinishAsync();
        return cancellationToken.CanBeCanceled ? cleanup.WaitAsync(cancellationToken) : cleanup;
    }
    private void DetachOnUiThread()
    {
        if (Interlocked.Exchange(ref _detachStarted, 1) != 0) return;
        var errors = new List<Exception>();
        try { _uiLifetime.Cancel(); } catch (Exception error) { errors.Add(error); }
        _window.ExitRequested -= OnExitRequested;
        try { _window.Unmount(); } catch (Exception error) { errors.Add(error); }
        try { _shell.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { _shell.Stage.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { _resources.Dispose(); } catch (Exception error) { errors.Add(error); }
        if (errors.Count == 0) _detached.TrySetResult(); else _detached.TrySetException(new AggregateException(errors));
    }
    private async Task FinishAsync()
    {
        var errors = new List<Exception>();
        try { await _detached.Task.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { await _shell.Stage.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception error) { errors.Add(error); }
        Task? loading; lock (_gate) loading = _loading;
        try { if (loading != null) await loading.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception error) { errors.Add(error); }
        _uiLifetime.Dispose();
        if (errors.Count > 0) throw new AggregateException("UI cleanup incomplete", errors);
        _stopped(this);
    }
    public ValueTask DisposeAsync() => new(UnmountAsync(CancellationToken.None));
}
