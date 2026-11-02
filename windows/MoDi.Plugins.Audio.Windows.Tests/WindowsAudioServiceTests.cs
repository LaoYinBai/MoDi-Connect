using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugins.Audio.Business;
using MoDi.Plugins.Audio.Output;
using MoDi.Runtime;
using NAudio.Wave;
using Xunit;

namespace MoDi.Plugins.Audio.Windows.Tests;

public sealed class WindowsAudioServiceTests
{
    [Fact]
    public async Task Service_factory_is_lazy_and_scope_stop_releases_only_its_native_usage()
    {
        var scope = new OwnedResourceScope(); var player = new Player(); var factories = 0;
        var services = new WindowsAudioServiceResolver(new MissingChannel(), scope,
            () => { factories++; return new(new(), _ => player); }, () => new(new(), _ => null));
        Assert.Equal(0, factories);
        await Assert.ThrowsAnyAsync<Exception>(() => services.AcquireAsync<object>(AudioReceiverPlugin.SpeakerOutput, CancellationToken.None));
        Assert.Equal(0, factories);
        var usage = await services.AcquireAsync<IAudioOutputLease>(AudioReceiverPlugin.SpeakerOutput, CancellationToken.None);
        Assert.Equal(1, factories); Assert.Null(player.Provider); Assert.True(usage.Service.Prepare());
        await scope.StopAsync(CancellationToken.None); Assert.Equal(1, player.Disposes);
        await usage.DisposeAsync(); Assert.Equal(1, player.Disposes);
        await Assert.ThrowsAnyAsync<Exception>(() => services.AcquireAsync<IAudioOutputLease>(AudioReceiverPlugin.SpeakerOutput, CancellationToken.None));
        Assert.Equal(1, factories);
    }
    [Fact]
    public async Task Real_business_root_uses_platform_services_without_opening_another_owners_output()
    {
        var root = new AudioReceiverPlugin(); var rootScope = new OwnedResourceScope();
        await root.InitializeAsync(new Root(rootScope), CancellationToken.None);
        var players = new Dictionary<BusinessInstanceId, Player>();
        BusinessInstanceController Owner() => new(root, BusinessInstanceId.New(), BusinessScope.ForPeer(PeerId.Parse("approved-test-peer")), (request, scope) =>
            new WindowsAudioServiceResolver(new ChannelProvider(request), scope,
                () => { var player = new Player(); players[request.Id] = player; return new(new(), _ => player); }, () => new(new(), _ => null)));
        var a = Owner(); var b = Owner();
        try {
            await a.StartAsync(); await b.StartAsync(); Assert.NotNull(players[a.Snapshot.Id].Provider); Assert.NotNull(players[b.Snapshot.Id].Provider);
            await a.StopAsync(CancellationToken.None); Assert.Equal(1, players[a.Snapshot.Id].Disposes); Assert.Equal(0, players[b.Snapshot.Id].Disposes);
            Assert.Equal(BusinessInstanceState.Running, b.Snapshot.State); await b.StopAsync(CancellationToken.None);
        } finally { await root.ReleaseAsync(CancellationToken.None); await rootScope.StopAsync(CancellationToken.None); }
    }
    private sealed record Root(IResourceScope Resources) : IPluginContext {
        public PluginId PluginId => AudioReceiverPlugin.Declaration.Id;
        public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public IServiceResolver Services => new MissingChannel();
    }
    private sealed class MissingChannel : IServiceResolver {
        public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken token) where T : class => Task.FromException<IServiceLease<T>>(new InvalidOperationException("No approved channel"));
    }
    private sealed class ChannelProvider(BusinessInstanceRequest request) : IServiceResolver {
        public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken token) where T : class =>
            capability == AudioReceiverPlugin.ChannelFactory && typeof(T) == typeof(IChannelFactory)
                ? Task.FromResult<IServiceLease<T>>(new Reference<T>((T)(object)new LaneFactory(request))) : new MissingChannel().AcquireAsync<T>(capability, token);
    }
    private sealed record Reference<T>(T Service) : IServiceLease<T> where T : class { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    private sealed class LaneFactory(BusinessInstanceRequest request) : IChannelFactory {
        public async Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) => await OpenMessagesAsync(channel, purpose, direction, token);
        public Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) => Task.FromResult<IChannelMessageLease>(new Lane(request));
    }
    private sealed class Lane(BusinessInstanceRequest request) : IChannelMessageLease {
        public BusinessInstanceId OwnerId => request.Id; public ExecutionGeneration Generation => request.Generation;
        public SessionId SessionId => SessionId.Parse(request.Id.Value.ToString()); public ChannelId ChannelId => ChannelId.Parse("audio/primary");
        public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => throw new NotSupportedException();
        public async IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken token) { await Task.Delay(Timeout.Infinite, token); yield break; }
        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) => Task.CompletedTask;
        public async IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync([EnumeratorCancellation] CancellationToken token) { yield return new([new("audio.route", "1")]); await Task.Delay(Timeout.Infinite, token); }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }
    private sealed class Player : IWavePlayer {
        public IWaveProvider? Provider; public int Disposes;
        public float Volume { get; set; } public PlaybackState PlaybackState => PlaybackState.Stopped;
        public WaveFormat OutputWaveFormat => Provider!.WaveFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider provider) => Provider = provider;
        public void Play() { } public void Pause() { } public void Stop() { } public void Dispose() => Disposes++;
    }
}
