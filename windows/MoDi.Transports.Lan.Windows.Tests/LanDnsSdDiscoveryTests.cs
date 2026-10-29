using System.Net;
using MoDi.Transports.Lan.Windows;
using MoDi.Runtime;
using System.Net.Sockets;
using Xunit;

namespace MoDi.Transports.Lan.Windows.Tests;

public sealed class LanDnsSdDiscoveryTests
{
    [Fact]
    public async Task Actual_host_owns_native_discovery_and_listener_without_connecting_or_hot_unloading()
    {
        var plugin = new WindowsLanTransportPlugin("127.0.0.1", 0); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(LanTransportPlugin.Declaration, () => plugin));
        try
        {
            await host.InitializeAsync(); Assert.Equal(LanDnsSdState.Active, plugin.DiscoveryState); var port = plugin.ListeningPort!.Value;
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.DeactivateExternalAsync(LanTransportPlugin.Declaration.Id, default));
            await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(10)); Assert.Equal(LanDnsSdState.Closed, plugin.DiscoveryState);
            using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }
        finally { await host.ShutdownAsync(default); }
    }
    [Fact]
    public async Task Waiting_for_DNS_cancel_does_not_prevent_owned_listener_teardown_from_starting()
    {
        var api = new FakeApi(); var raw = new LanTransportPlugin("127.0.0.1", 0);
        var plugin = new WindowsLanTransportPlugin(raw, new LanDnsSdDiscovery(api)); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(LanTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync(); var port = plugin.ListeningPort!.Value;
        var closing = plugin.ReleaseAsync(default);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                try { using var reuse = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); reuse.Bind(new IPEndPoint(IPAddress.Loopback, port)); break; }
                catch (SocketException) { await Task.Delay(1, deadline.Token); }
            }
            Assert.False(closing.IsCompleted);
        }
        finally { api.BrowseClosed.TrySetResult(); await closing; await host.ShutdownAsync(default); }
    }
    [Fact]
    public async Task Stop_during_native_start_never_returns_successful_start_or_leaves_a_browse_running()
    {
        var api = new FakeApi { BlockBrowse = true }; var discovery = new LanDnsSdDiscovery(api);
        var start = discovery.StartAsync(); await api.BrowseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = discovery.DisposeAsync().AsTask(); Assert.False(stop.IsCompleted);
        api.AllowBrowse.Set(); api.BrowseClosed.SetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => start); await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LanDnsSdState.Closed, discovery.State);
    }
    [Fact]
    public async Task Shutdown_waits_for_native_cancel_and_inflight_resolution_without_publishing_late_metadata()
    {
        var api = new FakeApi(); var discovery = new LanDnsSdDiscovery(api); await discovery.StartAsync();
        api.Found(new("one._modi._udp.local", TimeSpan.FromMinutes(1)));
        await api.Resolving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var close = discovery.DisposeAsync().AsTask(); Assert.False(close.IsCompleted);
        api.BrowseClosed.SetResult(); Assert.False(close.IsCompleted);
        api.Resolution.SetResult(new(IPAddress.Loopback, 1234)); await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LanDnsSdState.Closed, discovery.State); Assert.Empty(await discovery.DiscoverAsync(default));
        api.Found(new("late._modi._udp.local", TimeSpan.FromMinutes(1))); Assert.Equal(1, api.ResolveCount);
    }
    [Fact]
    public async Task Lost_service_cannot_be_revived_by_resolution_and_failed_close_is_not_Closed()
    {
        var api = new FakeApi(); var discovery = new LanDnsSdDiscovery(api); await discovery.StartAsync();
        api.Found(new("one._modi._udp.local", TimeSpan.FromMinutes(1))); await api.Resolving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        api.Found(new("one._modi._udp.local", TimeSpan.Zero));
        api.Resolution.SetResult(new(IPAddress.Loopback, 1234));
        Assert.Empty(await discovery.DiscoverAsync(default));
        api.BrowseClosed.SetException(new IOException("native cancel failed"));
        await Assert.ThrowsAnyAsync<Exception>(() => discovery.DisposeAsync().AsTask());
        Assert.Equal(LanDnsSdState.ReleaseFailed, discovery.State); await Assert.ThrowsAnyAsync<Exception>(() => discovery.StartAsync());
    }
    [Fact]
    public async Task Cancelling_wait_does_not_abandon_native_cleanup()
    {
        var api = new FakeApi(); var discovery = new LanDnsSdDiscovery(api); await discovery.StartAsync();
        var close = discovery.DisposeAsync().AsTask(); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => close.WaitAsync(cancelled.Token));
        Assert.Equal(LanDnsSdState.Closing, discovery.State); api.BrowseClosed.SetResult(); await close;
        Assert.Equal(LanDnsSdState.Closed, discovery.State);
    }
    [Fact]
    public async Task Actual_Windows_DNS_SD_browse_cancel_drains_on_repeated_owned_lifecycles()
    {
        Assert.True(OperatingSystem.IsWindowsVersionAtLeast(10));
        for (var i = 0; i < 5; i++)
        {
            var discovery = new LanDnsSdDiscovery(new WindowsDnsSdOperations());
            await discovery.StartAsync(); Assert.Equal(LanDnsSdState.Active, discovery.State);
            await discovery.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(LanDnsSdState.Closed, discovery.State);
        }
        Assert.Equal(0, WindowsDnsSdOperations.ActiveNativeOperations);
    }
    private sealed class FakeApi : ILanDnsSdOperations
    {
        public Action<LanDnsSdService> Found = null!;
        public TaskCompletionSource Resolving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BrowseClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<LanDnsSdEndpoint?> Resolution = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ResolveCount;
        public bool BlockBrowse;
        public readonly ManualResetEventSlim AllowBrowse = new();
        public readonly TaskCompletionSource BrowseEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAsyncDisposable Browse(Action<LanDnsSdService> found, Action<Exception> failed) { Found = found; BrowseEntered.TrySetResult(); if (BlockBrowse) Assert.True(AllowBrowse.Wait(TimeSpan.FromSeconds(5))); return new Lease(BrowseClosed.Task); }
        public Task<LanDnsSdEndpoint?> ResolveAsync(string name) { Interlocked.Increment(ref ResolveCount); Resolving.TrySetResult(); return Resolution.Task; }
        private sealed class Lease(Task closed) : IAsyncDisposable { public ValueTask DisposeAsync() => new(closed); }
    }
}
