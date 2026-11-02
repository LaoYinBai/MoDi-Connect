using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MoDi.Transports.Usb.Windows;

/// <summary>
/// Runs the bundled ADB client against the standard local ADB server endpoint.
/// ADB permits only one server to own a USB device, so a second private server cannot coexist
/// with Android Studio or other normal ADB clients. This runtime never resolves adb from PATH
/// and never sends kill-server to the shared endpoint.
/// </summary>
internal sealed class BundledAdbRuntime : IUsbAdbRuntime
{
    private const int StandardServerPort = 5037;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _lifecycle = new();
    private readonly SemaphoreSlim _ensure = new(1, 1);
    private readonly string applicationRoot, stateRoot;
    private readonly Func<int, CancellationToken, Task<int>> _probe;
    private readonly Func<CancellationToken, Task>? _startOverride;
    private readonly HashSet<Process> _ownedProcesses = [];
    private Task? _dispose;
    private bool _disposed;
    internal BundledAdbRuntime(string applicationRoot, string stateRoot,
        Func<int, CancellationToken, Task<int>>? probe = null, Func<CancellationToken, Task>? startOverride = null)
    {
        if (!Path.IsPathFullyQualified(applicationRoot) || !Path.IsPathFullyQualified(stateRoot)) throw new ArgumentException("Owned absolute runtime roots required");
        this.applicationRoot = Path.GetFullPath(applicationRoot); this.stateRoot = Path.GetFullPath(stateRoot);
        _probe = probe ?? UsbAdbConnector.QueryServerVersionAsync; _startOverride = startOverride;
    }
    private static string ResolveExecutable(string applicationRoot) => UsbProcessEnvironment.RequireFile(Path.Combine(Path.GetFullPath(applicationRoot), "tools", "adb", "adb.exe"));
    public async Task EnsureReadyAsync(CancellationToken token)
    {
        CancellationTokenSource linked;
        lock (_lifecycle) { ObjectDisposedException.ThrowIf(_disposed, this); linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token); }
        using (linked)
        {
            linked.CancelAfter(TimeSpan.FromSeconds(8));
            await _ensure.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                lock (_lifecycle) ObjectDisposedException.ThrowIf(_disposed, this);
                int? version;
                try { version = await _probe(StandardServerPort, linked.Token).ConfigureAwait(false); }
                catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { version = null; }
                if (version is { } existing)
                {
                    if (existing != 41) throw new IOException("Incompatible shared ADB server; no client or kill-server was launched");
                    return;
                }
                if (_startOverride != null) await _startOverride(linked.Token).ConfigureAwait(false);
                else await RunAsync(["start-server"], linked.Token).ConfigureAwait(false);
                if (await _probe(StandardServerPort, linked.Token).ConfigureAwait(false) != 41) throw new IOException("Bundled ADB startup did not provide the expected server version");
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested && !_disposed) { throw new TimeoutException("Bundled ADB preparation timed out; no global reset attempted", error); }
            finally { _ensure.Release(); }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string applicationRoot, string stateRoot, int port, string[] arguments)
    {
        if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var executable = ResolveExecutable(applicationRoot);
        var bin = Path.GetDirectoryName(executable)!;
        foreach (var dll in new[] { "AdbWinApi.dll", "AdbWinUsbApi.dll" }) UsbProcessEnvironment.RequireFile(Path.Combine(bin, dll));
        var start = new ProcessStartInfo(executable) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = bin
        };
        UsbProcessEnvironment.Apply(start, stateRoot, bin);
        start.Environment["ADB_VENDOR_KEYS"] = PrivateKeyPath(stateRoot);
        // Explicit CLI options and a clean environment prevent ADB_SERVER_SOCKET/ANDROID_SERIAL overrides.
        start.ArgumentList.Add("-L");
        // Windows ADB does not support a hostname in its listener specification. tcp:PORT
        // binds loopback by default (never pass -a); the client uses the same local endpoint.
        start.ArgumentList.Add("tcp:" + port.ToString(CultureInfo.InvariantCulture));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private async Task<string> RunAsync(string[] arguments, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await _gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await EnsurePrivateKeyAsync(timeout.Token).ConfigureAwait(false);
            var result = await ExecuteAsync(CreateStartInfo(applicationRoot, stateRoot, StandardServerPort, arguments), timeout.Token).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new IOException($"Bundled ADB command failed ({result.ExitCode}): {result.Error.Trim()}");
            return result.Output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        { throw new TimeoutException("内置 ADB 响应超时；不会回退或重启系统 ADB。"); }
        finally { _gate.Release(); }
    }

    private async Task EnsurePrivateKeyAsync(CancellationToken token)
    {
        var key = PrivateKeyPath(stateRoot);
        var publicKey = key + ".pub";
        if (File.Exists(key) && File.Exists(publicKey)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);
        // An interrupted first launch must not leave a half-key that ADB later trusts.
        if (File.Exists(key)) File.Delete(key);
        if (File.Exists(publicKey)) File.Delete(publicKey);
        var executable = ResolveExecutable(applicationRoot);
        var bin = Path.GetDirectoryName(executable)!;
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = bin,
        };
        UsbProcessEnvironment.Apply(start, stateRoot, bin);
        start.ArgumentList.Add("keygen");
        start.ArgumentList.Add(key);
        var result = await ExecuteAsync(start, token).ConfigureAwait(false);
        if (result.ExitCode != 0 || !File.Exists(key) || !File.Exists(publicKey))
            throw new IOException($"Bundled ADB key initialization failed ({result.ExitCode}): {result.Error.Trim()}");
    }
    private async Task<(int ExitCode, string Output, string Error)> ExecuteAsync(ProcessStartInfo start, CancellationToken token)
    {
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(token);
        var process = new Process { StartInfo = start };
        try
        {
            lock (_lifecycle)
            {
                ObjectDisposedException.ThrowIf(_disposed, this); token.ThrowIfCancellationRequested();
                process.Start(); _ownedProcesses.Add(process); // Launch and shutdown admission have one linearization point.
            }
        }
        catch { process.Dispose(); throw; }
        var output = process.StandardOutput.ReadToEndAsync(reads.Token); var error = process.StandardError.ReadToEndAsync(reads.Token);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            var text = await Task.WhenAll(output, error).ConfigureAwait(false);
            return (process.ExitCode, text[0], text[1]);
        }
        catch (Exception operation)
        {
            Exception? cleanup = null;
            try { StopOwned(process); } catch (Exception failure) { cleanup = failure; }
            await reads.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(output, error).ConfigureAwait(false); } catch { /* Pipe tasks joined; original/cleanup outcome remains authoritative. */ }
            if (cleanup != null) throw new AggregateException(operation, cleanup);
            throw;
        }
        finally
        {
            lock (_lifecycle) if (process.HasExited) { _ownedProcesses.Remove(process); process.Dispose(); }
            // A failed process termination retains its actual handle for runtime shutdown; never report it disposed/clean.
        }
    }

    private static string PrivateKeyPath(string root) =>
        Path.Combine(Path.GetFullPath(root), "auth", "adbkey");

    private static void StopOwned(Process process)
    {
        try { if (!process.HasExited) { process.Kill(); if (!process.WaitForExit(2000)) throw new IOException("Owned ADB client did not terminate"); } }
        catch (InvalidOperationException) { }
    }
    public ValueTask DisposeAsync()
    {
        lock (_lifecycle)
        {
            _disposed = true; // Revoke new launch admission before canceling/joining current work.
            return new(_dispose ??= Task.Run(async () => {
                await _lifetime.CancelAsync().ConfigureAwait(false);
                await _ensure.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _gate.WaitAsync().ConfigureAwait(false); _gate.Release();
                    Process[] commands; lock (_lifecycle) commands = _ownedProcesses.ToArray();
                    var failures = new List<Exception>();
                    foreach (var command in commands)
                    {
                        try { StopOwned(command); lock (_lifecycle) { _ownedProcesses.Remove(command); command.Dispose(); } }
                        catch (Exception error) { failures.Add(error); }
                    }
                    if (failures.Count > 0) throw new AggregateException("Owned ADB clients remain unclosed", failures);
                    _lifetime.Dispose();
                }
                finally { _ensure.Release(); }
            }));
        }
    }
}
