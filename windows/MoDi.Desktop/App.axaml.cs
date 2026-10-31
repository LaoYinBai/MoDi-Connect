/*
 * MoDi Connect - Cross-device interconnection protocol
 * Copyright (C) 2026 Silvite
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Diagnostics;
using MoDi.Ui.Avalonia;

namespace MoDi.Desktop;

/// <summary>Native bootstrap bridge. Window, pages, resources and error presentation belong to UI plugin.</summary>
public partial class App : Application
{
    private readonly CancellationTokenSource _shutdown = new();
    private ProductionComposition? _composition;
    private IAvaloniaUiAttachment? _ui;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private Window? _mainWindow;
    private int _initializationStarted, _exitStarted;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += OnDesktopExit;
            desktop.ShutdownRequested += OnShutdownRequested;
            GlobalExceptionBoundary.Observe(CreateMainWindowAsync(desktop), "App.CreateMainWindow");
        }
        base.OnFrameworkInitializationCompleted();
    }
    private async Task CreateMainWindowAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            var host = new ProductionHostContext(() => _mainWindow?.StorageProvider, () => _mainWindow?.Clipboard, "https://modiconnect.cn");
            _composition = await ProductionComposition.CreateAsync(host, _shutdown.Token);
            _ui = await _composition.MountUiAsync(this, _shutdown.Token);
            _mainWindow = _ui.Window;
            _ui.ExitRequested += OnUiExitRequested;
            _mainWindow.Loaded += OnMainWindowLoaded;
            desktop.MainWindow = _mainWindow;
            _mainWindow.Show();
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            GlobalExceptionBoundary.ReportInitializationFailure(error);
            await ExitApplicationAsync();
        }
    }
    private async void OnMainWindowLoaded(object? sender, RoutedEventArgs args)
    {
        if (Interlocked.Exchange(ref _initializationStarted, 1) != 0 || _composition == null || _ui == null) return;
        try
        {
            var result = await _composition.InitializeBackendAsync(_shutdown.Token);
            if (!result.IsSuccess)
                PublishShellError(GlobalExceptionBoundary.ReportInitializationFailure(new InvalidOperationException(result.UserMessage ?? "Application initialization failed")));
            await _ui.OnBackendInitializedAsync(_shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception error) { PublishShellError(GlobalExceptionBoundary.ReportInitializationFailure(error)); }
    }
    private void PublishShellError(InitializationFailure failure)
    {
        try { _ui?.ShowFailure(failure.Code, failure.UserMessage); }
        catch (Exception error) { MoDi.Core.Infrastructure.Log.E("App", "APP_INITIALIZE_ERROR_PRESENTATION_FAILED", error); }
    }
    private async void OnUiExitRequested(object? sender, EventArgs args) => await ExitApplicationAsync();
    private async void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs args)
    {
        if (Volatile.Read(ref _exitStarted) == 2) return;
        args.Cancel = true;
        await ExitApplicationAsync();
    }
    private async Task ExitApplicationAsync()
    {
        if (Interlocked.CompareExchange(ref _exitStarted, 1, 0) != 0) return;
        Links.UsbDeviceHelper.BeginShutdown(); _shutdown.Cancel();
        if (_mainWindow != null) _mainWindow.Loaded -= OnMainWindowLoaded;
        if (_ui != null) _ui.ExitRequested -= OnUiExitRequested;
        try { if (_composition != null) await _composition.ShutdownAsync(CancellationToken.None); }
        catch (Exception error) { MoDi.Core.Infrastructure.Log.E("Shutdown", "APPLICATION_CLEANUP_FAILED", error); }
        finally { Volatile.Write(ref _exitStarted, 2); _desktop?.Shutdown(); }
    }
    private static void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs args) =>
        args.Handled = GlobalExceptionBoundary.HandleDispatcherException(args.Exception);
    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs args)
    {
        Links.UsbDeviceHelper.BeginShutdown(); _shutdown.Cancel();
        Dispatcher.UIThread.UnhandledException -= OnDispatcherUnhandledException;
        if (_desktop != null) { _desktop.Exit -= OnDesktopExit; _desktop.ShutdownRequested -= OnShutdownRequested; }
        try { _composition?.Dispose(); }
        catch (Exception error) { MoDi.Core.Infrastructure.Log.E("Shutdown", "APPLICATION_NATIVE_EXIT_CLEANUP_PENDING_OR_FAILED", error); }
        _shutdown.Dispose();
    }
}
