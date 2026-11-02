using System.Net;
using MoDi.Transports.Lan.Windows;
using MoDi.Runtime;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using Xunit;
using Xunit.Abstractions;

namespace MoDi.Transports.Lan.Windows.Tests;

public sealed class LanDnsSdDiscoveryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Registration_failure_stays_visible_but_successful_owned_release_is_not_reported_as_failed_cleanup()
    {
        var advertisement = new WindowsLanAdvertisement("modi-rejected-registration", IPAddress.Loopback, 18123, 1,
            static (ref WindowsDnsNative.RegisterRequest request) => 87);
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => advertisement.StartAsync(default));
        Assert.Equal(0, WindowsLanAdvertisement.ActiveNativeRegistrations);
        await advertisement.DisposeAsync(); await advertisement.DisposeAsync();
        Assert.Equal(LanAdvertisementState.Closed, advertisement.State); Assert.Equal(0, WindowsLanAdvertisement.ActiveNativeRegistrations);
    }
    [Fact]
    public async Task Pending_discovery_does_not_block_root_initialization_or_explicit_UDP_transfer()
    {
        var api = new FakeApi { BlockBrowse = true };
        var plugin = new WindowsLanTransportPlugin(new LanTransportPlugin("127.0.0.1", 0), new LanDnsSdDiscovery(api));
        var host = new PluginRuntimeHost([new(LanTransportPlugin.Declaration, () => plugin)]);
        var initialization = host.InitializeAsync(); await api.BrowseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await initialization.WaitAsync(TimeSpan.FromSeconds(1));
            using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)receiver.LocalEndPoint!).Port;
            var wire = await plugin.ConnectAsync(new(MoDi.App.Contracts.Connectivity.PeerId.Parse("expected"),
                MoDi.App.Contracts.Connectivity.TransportEndpoint.Parse($"udp://127.0.0.1:{port}"), MoDi.App.Contracts.Transports.ConnectionIntent.ExplicitTarget,
                MoDi.App.Contracts.Plugins.ExecutionGeneration.From(1)), default);
            await wire.SendAsync(new byte[] { 1, 2, 3 }, default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); var buffer = new byte[8];
            Assert.Equal(3, await receiver.ReceiveAsync(buffer, SocketFlags.None, timeout.Token)); await wire.CloseAsync(default);
        }
        finally { api.AllowBrowse.Set(); api.BrowseClosed.TrySetResult(); await initialization; await host.ShutdownAsync(default); }
    }
    [Fact]
    public async Task Lost_service_cancels_owned_lookup_and_rediscovery_waits_for_its_terminal_before_resolving_again()
    {
        var first = new TaskCompletionSource<LanDnsSdEndpoint?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<LanDnsSdEndpoint?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstToken = default; var calls = 0;
        var api = new FakeApi { ResolveOperation = (_, token) => { if (Interlocked.Increment(ref calls) == 1) { firstToken = token; entered.SetResult(); return first.Task; } enteredAgain.SetResult(); return second.Task; } };
        var discovery = new LanDnsSdDiscovery(api); await discovery.StartAsync();
        try
        {
            api.Found(new("one._modi._udp.local", TimeSpan.FromMinutes(1))); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            api.Found(new("one._modi._udp.local", TimeSpan.Zero)); Assert.True(firstToken.IsCancellationRequested);
            api.Found(new("one._modi._udp.local", TimeSpan.FromMinutes(1))); Assert.Equal(1, discovery.OwnedResolutionCount);
            first.SetResult(new(IPAddress.Loopback, 1111)); await enteredAgain.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(await discovery.DiscoverAsync(default)); second.SetResult(new(IPAddress.Loopback, 2222));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while ((await discovery.DiscoverAsync(deadline.Token)).Count == 0) await Task.Delay(1, deadline.Token);
            Assert.Equal("udp://127.0.0.1:2222", Assert.Single(await discovery.DiscoverAsync(default)).Endpoint.Value);
        }
        finally { first.TrySetResult(null); second.TrySetResult(null); api.BrowseClosed.TrySetResult(); await discovery.DisposeAsync(); }
    }
    [Fact]
    public async Task Duplicate_service_announcements_do_not_consume_multiple_native_resolution_slots()
    {
        var api = new FakeApi(); var discovery = new LanDnsSdDiscovery(api); await discovery.StartAsync();
        for (var i = 0; i < 32; i++) api.Found(new(i % 2 == 0 ? "one._modi._udp.local" : "ONE._MODI._UDP.LOCAL", TimeSpan.FromMinutes(1)));
        try { Assert.Equal(1, discovery.OwnedResolutionCount); }
        finally { api.Resolution.TrySetResult(null); api.BrowseClosed.TrySetResult(); await discovery.DisposeAsync(); }
    }
    [Fact]
    public async Task Configured_host_advertises_only_its_actual_bound_listener_and_releases_registration()
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().First(n => n.OperationalStatus == OperationalStatus.Up &&
            n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)));
        var address = nic.GetIPProperties().UnicastAddresses.First(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Address;
        var index = (uint)nic.GetIPProperties().GetIPv4Properties().Index; var name = "modi-nc2-" + Guid.NewGuid().ToString("N")[..12];
        var plugin = new WindowsLanTransportPlugin(address.ToString(), 0, name, address, index); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(LanTransportPlugin.Declaration, () => plugin)); using var stop = new CancellationTokenSource();
        try
        {
            await host.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var endpoint = await new WindowsDnsSdOperations(index).ResolveAsync(name + "._modi._udp.local", stop.Token).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(endpoint); Assert.Equal(plugin.ListeningPort, endpoint.Port); Assert.Equal(address, endpoint.Address);
        }
        finally { stop.Cancel(); await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.Equal(0, WindowsLanAdvertisement.ActiveNativeRegistrations);
    }
    [Fact]
    public async Task Cancelled_actual_resolution_waits_for_native_terminal_and_releases_its_buffers()
    {
        using var cancellation = new CancellationTokenSource(); var api = new WindowsDnsSdOperations();
        var query = api.ResolveAsync("missing-" + Guid.NewGuid().ToString("N") + "._modi._udp.local", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => query.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, WindowsDnsSdOperations.ActiveNativeOperations);
    }
    [Fact]
    public async Task Actual_registration_is_resolved_as_metadata_and_deregisters_its_own_name_only()
    {
        var name = "modi-nc2-" + Guid.NewGuid().ToString("N")[..12];
        var nic = NetworkInterface.GetAllNetworkInterfaces().First(n => n.OperationalStatus == OperationalStatus.Up &&
            n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)));
        var address = nic.GetIPProperties().UnicastAddresses.First(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Address;
        var index = (uint)nic.GetIPProperties().GetIPv4Properties().Index;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); listener.Bind(new IPEndPoint(address, 0));
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        var advertisement = new WindowsLanAdvertisement(name, address, port, index);
        var api = new WindowsDnsSdOperations(index); var discovery = new LanDnsSdDiscovery(api);
        using var resolveStop = new CancellationTokenSource(); Task<LanDnsSdEndpoint?>? resolve = null;
        try
        {
            await discovery.StartAsync(); await advertisement.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
            resolve = api.ResolveAsync(name + "._modi._udp.local", resolveStop.Token);
            var endpoint = await resolve.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(endpoint); Assert.Equal(address, endpoint.Address); Assert.Equal(port, endpoint.Port);
        }
        finally
        {
            output.WriteLine($"Before cleanup: advertisement={advertisement.State}, discovery={discovery.State}, DNS operations={WindowsDnsSdOperations.ActiveNativeOperations}");
            resolveStop.Cancel(); if (resolve != null) try { await resolve; } catch (OperationCanceledException) { }
            await advertisement.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await discovery.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Equal(LanAdvertisementState.Closed, advertisement.State); Assert.Equal(0, WindowsLanAdvertisement.ActiveNativeRegistrations);
    }
    [Fact]
    public async Task Actual_host_owns_native_discovery_and_listener_without_connecting_or_hot_unloading()
    {
        var plugin = new WindowsLanTransportPlugin("127.0.0.1", 0); var host = new PluginRuntimeHost([]);
        host.RegisterExternal(new(LanTransportPlugin.Declaration, () => plugin));
        try
        {
            await host.InitializeAsync(); await plugin.DiscoverAsync(default); Assert.Equal(LanDnsSdState.Active, plugin.DiscoveryState); var port = plugin.ListeningPort!.Value;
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
        host.RegisterExternal(new(LanTransportPlugin.Declaration, () => plugin)); await host.InitializeAsync(); await api.BrowseEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var port = plugin.ListeningPort!.Value;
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
        public Func<string, CancellationToken, Task<LanDnsSdEndpoint?>>? ResolveOperation;
        public bool BlockBrowse;
        public readonly ManualResetEventSlim AllowBrowse = new();
        public readonly TaskCompletionSource BrowseEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAsyncDisposable Browse(Action<LanDnsSdService> found, Action<Exception> failed) { Found = found; BrowseEntered.TrySetResult(); if (BlockBrowse) Assert.True(AllowBrowse.Wait(TimeSpan.FromSeconds(5))); return new Lease(BrowseClosed.Task); }
        public Task<LanDnsSdEndpoint?> ResolveAsync(string name, CancellationToken cancellationToken = default) { Interlocked.Increment(ref ResolveCount); Resolving.TrySetResult(); return ResolveOperation?.Invoke(name, cancellationToken) ?? Resolution.Task; }
        private sealed class Lease(Task closed) : IAsyncDisposable { public ValueTask DisposeAsync() => new(closed); }
    }
}
