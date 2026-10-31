using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace MoDi.Presentation.Hosting;

internal partial class OfficialMainWindow : Window
{
    private bool _unmounting;
    public event EventHandler? ExitRequested;
    public OfficialMainWindow()
    {
        InitializeComponent();
        ShellHost.MinimizeRequested += OnMinimizeRequested; ShellHost.CloseRequested += OnCloseRequested; ShellHost.DragRequested += OnDragRequested;
        Closed += OnClosed;
    }
    internal void Unmount()
    {
        _unmounting = true;
        DataContext = null;
        ShellHost.DataContext = null;
        ShellHost.MinimizeRequested -= OnMinimizeRequested; ShellHost.CloseRequested -= OnCloseRequested; ShellHost.DragRequested -= OnDragRequested;
        Close(); Closed -= OnClosed;
    }
    private void OnMinimizeRequested(object? sender, EventArgs args) => WindowState = WindowState.Minimized;
    private void OnCloseRequested(object? sender, EventArgs args) => Close();
    private void OnDragRequested(object? sender, PointerPressedEventArgs args)
    {
        if (args.Source is Visual source && source.FindAncestorOfType<Button>() != null) return;
        if (args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(args);
    }
    private void OnClosed(object? sender, EventArgs args)
    {
        if (!_unmounting) ExitRequested?.Invoke(this, EventArgs.Empty);
    }
}
