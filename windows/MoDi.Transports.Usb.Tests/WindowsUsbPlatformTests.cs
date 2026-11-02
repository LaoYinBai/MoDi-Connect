using System.Diagnostics;
using System.Net.Sockets;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Runtime;
using MoDi.Transports.Usb.Windows;
using Xunit;

namespace MoDi.Transports.Usb.Tests;
public sealed class WindowsUsbPlatformTests
{
    [Fact]
    public async Task Existing_incompatible_daemon_is_rejected_without_executing_any_bundled_client()
    {
        var starts = 0; await using var runtime = new BundledAdbRuntime(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            (_, _) => Task.FromResult(40), _ => { starts++; return Task.CompletedTask; });
        await Assert.ThrowsAsync<IOException>(() => runtime.EnsureReadyAsync(default)); Assert.Equal(0, starts);
    }
    [Fact]
    public async Task Missing_daemon_is_started_only_for_explicit_operation_and_shutdown_blocks_new_launches()
    {
        var starts = 0; var reads = 0; var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var runtime = new BundledAdbRuntime(Path.GetTempPath(), root,
            (_, _) => ++reads == 1 ? Task.FromException<int>(new SocketException((int)SocketError.ConnectionRefused)) : Task.FromResult(41),
            _ => { starts++; return Task.CompletedTask; });
        Assert.Equal(0, starts); await runtime.EnsureReadyAsync(default); Assert.Equal(1, starts); await runtime.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => runtime.EnsureReadyAsync(default)); Assert.Equal(1, starts);
    }
    [Fact]
    public async Task Native_plugin_initializes_without_process_and_owns_real_ADB_service_stream_until_stop()
    {
        await using var server = new UsbAdbConnectorTests.AdbStub(); var runtime = new Runtime(); var plugin = new WindowsUsbTransportPlugin(runtime, server.Port, 41);
        var host = new PluginRuntimeHost([new(UsbTransportPlugin.Declaration, () => plugin)]); await host.InitializeAsync(); Assert.Equal(0, runtime.Ensures);
        var wire = await plugin.ConnectAsync(Request(), default); Assert.Equal(1, runtime.Ensures);
        await host.ShutdownAsync(default); Assert.Equal(TransportConnectionState.Closed, wire.State); Assert.Equal(1, runtime.Disposals);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plugin.ConnectAsync(Request(), default)); Assert.Equal(1, runtime.Ensures);
    }
    [Fact]
    public async Task Shutdown_cancels_and_joins_server_preparation_and_invalid_target_never_starts_it()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var runtime = new Runtime { Prepare = async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); } };
        var plugin = new WindowsUsbTransportPlugin(runtime, 5037, 41); var host = new PluginRuntimeHost([new(UsbTransportPlugin.Declaration, () => plugin)]); await host.InitializeAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.ConnectAsync(Request() with { Endpoint = TransportEndpoint.Parse("adb://anything;cmd/tcp/7") }, default)); Assert.Equal(0, runtime.Ensures);
        var pending = plugin.ConnectAsync(Request(), default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5)); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending); Assert.Equal(1, runtime.Disposals);
    }
    [Fact]
    public void Process_configuration_uses_exact_bundle_and_private_environment_with_no_visible_shell()
    {
        var root = Path.Combine(Path.GetTempPath(), "modi-usb-config-" + Guid.NewGuid().ToString("N")); var app = Path.Combine(root, "应用目录"); var state = Path.Combine(root, "owned-state");
        try
        {
            var bin = Path.Combine(app, "tools", "adb"); Directory.CreateDirectory(bin);
            foreach (var name in new[] { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" }) File.WriteAllBytes(Path.Combine(bin, name), []); // Metadata only; never executed.
            var start = BundledAdbRuntime.CreateStartInfo(app, state, 5037, ["start-server"]);
            Assert.Equal(Path.Combine(bin, "adb.exe"), start.FileName); Assert.False(start.UseShellExecute); Assert.True(start.CreateNoWindow); Assert.Equal(ProcessWindowStyle.Hidden, start.WindowStyle);
            Assert.True(start.RedirectStandardOutput); Assert.True(start.RedirectStandardError); Assert.Equal(bin, start.WorkingDirectory);
            Assert.Equal(["-L", "tcp:5037", "start-server"], start.ArgumentList); Assert.DoesNotContain("kill-server", start.ArgumentList);
            Assert.False(start.Environment.ContainsKey("ADB_SERVER_SOCKET")); Assert.False(start.Environment.ContainsKey("GH_TOKEN")); Assert.StartsWith(state, start.Environment["HOME"]!);
            Assert.StartsWith(bin, start.Environment["PATH"]!); Assert.StartsWith(state, start.Environment["ADB_VENDOR_KEYS"]!);
            File.Delete(Path.Combine(bin, "adb.exe")); Assert.Throws<FileNotFoundException>(() => BundledAdbRuntime.CreateStartInfo(app, state, 5037, ["start-server"]));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private static TransportConnectRequest Request() => new(PeerId.Parse("known"), TransportEndpoint.Parse("adb://CaseSensitivePhone/tcp/12348"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.From(1));
    private sealed class Runtime : IUsbAdbRuntime
    {
        internal int Ensures, Disposals; internal Func<CancellationToken, Task>? Prepare;
        public async Task EnsureReadyAsync(CancellationToken token) { Ensures++; if (Prepare != null) await Prepare(token); }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
