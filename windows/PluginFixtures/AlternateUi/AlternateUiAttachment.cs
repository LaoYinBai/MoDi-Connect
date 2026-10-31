using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MoDi.App.Contracts;
using MoDi.Ui.Avalonia;

namespace Community.Sample.Ui;

internal sealed class AlternateUiAttachment : IAvaloniaUiAttachment
{
    private readonly IAvaloniaUiBackend _backend;
    private readonly Action _stopped;
    private readonly TextBlock _status;
    private readonly Button _volume;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private readonly TaskCompletionSource _detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _command = Task.CompletedTask;
    private Task? _cleanup;
    private int _closing;
    public AlternateUiAttachment(IAvaloniaUiBackend backend, Action stopped)
    {
        _backend = backend; _stopped = stopped;
        _status = new TextBlock { Text = backend.Receiver.Snapshot.StatusMessage };
        _volume = new Button { Content = "音量设为 50%" }; _volume.Click += OnVolume;
        Window = new Window { Title = "墨堤", Width = 480, Height = 240, Content = new StackPanel { Children = { _status, _volume } } };
        Window.Closed += OnClosed; backend.Receiver.SnapshotChanged += OnSnapshot;
    }
    public Window Window { get; }
    public event EventHandler? ExitRequested;
    private void OnClosed(object? sender, EventArgs args) { if (Volatile.Read(ref _closing) == 0) ExitRequested?.Invoke(this, EventArgs.Empty); }
    private void OnSnapshot(ReceiverSnapshot snapshot) => Dispatcher.UIThread.Post(() => { if (Volatile.Read(ref _closing) == 0) _status.Text = snapshot.StatusMessage; });
    private void OnVolume(object? sender, RoutedEventArgs args)
    {
        if (Volatile.Read(ref _closing) == 0 && _command.IsCompleted) _command = SetVolumeAsync();
    }
    private async Task SetVolumeAsync()
    {
        try
        {
            var result = await _backend.Audio.SetVolumeAsync(0.5, _lifetime.Token).ConfigureAwait(false);
            if (!result.IsSuccess) Dispatcher.UIThread.Post(() => { if (Volatile.Read(ref _closing) == 0) ShowFailure("AUDIO_SETTINGS", result.UserMessage ?? "操作失败"); });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) { Dispatcher.UIThread.Post(() => { if (Volatile.Read(ref _closing) == 0) ShowFailure("UI_COMMAND_FAILED", error.GetType().Name); }); }
    }
    public Task OnBackendInitializedAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public void ShowFailure(string code, string message) { Dispatcher.UIThread.VerifyAccess(); if (Volatile.Read(ref _closing) == 0) _status.Text = $"{code}: {message}"; }
    public Task UnmountAsync(CancellationToken token)
    {
        if (Dispatcher.UIThread.CheckAccess()) Detach(); else Dispatcher.UIThread.Post(Detach);
        Task task; lock (_gate) task = _cleanup ??= FinishAsync();
        return token.CanBeCanceled ? task.WaitAsync(token) : task;
    }
    private void Detach()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        try
        {
            _lifetime.Cancel(); _backend.Receiver.SnapshotChanged -= OnSnapshot; _volume.Click -= OnVolume;
            Window.Closed -= OnClosed; Window.Close(); Window.DataContext = null; _detached.TrySetResult();
        }
        catch (Exception error) { _detached.TrySetException(error); }
    }
    private async Task FinishAsync()
    {
        await _detached.Task.ConfigureAwait(false); await _command.ConfigureAwait(false);
        _lifetime.Dispose(); _stopped();
    }
    public ValueTask DisposeAsync() => new(UnmountAsync(CancellationToken.None));
}
