using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Concentus.Enums;
using Concentus.Structs;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugins.Audio.Business;
using MoDi.Plugins.Audio.Output;
using MoDi.Runtime;
using Xunit;

namespace MoDi.Plugins.Audio.Windows.Tests;
public sealed class AudioServicesCompositionTests
{
    [Fact]
    public async Task Actual_audio_and_platform_plugins_decode_controlled_Opus_through_scoped_sdk_services()
    {
        var source = new Source(); var speakers = new List<Output>();
        var platform = new WindowsAudioServicesPlugin(() => { var output = new Output(); speakers.Add(output); return output; }, () => new Output());
        var host = new PluginRuntimeHost([new(Source.Declaration, () => source), new(WindowsAudioServicesPlugin.Declaration, () => platform), new(AudioReceiverPlugin.Declaration, () => new AudioReceiverPlugin())]);
        await host.InitializeAsync(); Assert.Empty(speakers); Assert.Equal(0, platform.CreatedUsages);
        Assert.Contains(host.GetPublishedCapabilities(), item => item.CapabilityId == AudioReceiverPlugin.ReceiveCapability && item.ContractVersion == "0.1.0");
        var a = host.CreateBusiness(AudioReceiverPlugin.Declaration.Id, BusinessScope.ForPeer(PeerId.Parse("a")));
        var b = host.CreateBusiness(AudioReceiverPlugin.Declaration.Id, BusinessScope.ForPeer(PeerId.Parse("b")));
        try {
            await a.StartAsync(); await b.StartAsync();
            await Feed(source.Lanes[a.Snapshot.Id]); await Feed(source.Lanes[b.Snapshot.Id]);
            await Task.WhenAll(speakers.Select(output => output.Received.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(speakers, output => Assert.True(output.Samples > 0));
            await a.StopAsync(default); Assert.True(speakers[0].Released); Assert.False(speakers[1].Released);
            Assert.Equal(BusinessInstanceState.Running, b.Snapshot.State); await b.StopAsync(default);
        } finally { await host.ShutdownAsync(default); }
    }
    private static async Task Feed(Lane lane) {
#pragma warning disable CS0618
        var encoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO); var bytes = new byte[4096];
        var count = encoder.Encode(new short[960], 0, 960, bytes, 0, bytes.Length);
#pragma warning restore CS0618
        for (uint i = 0; i < 6; i++) await lane.Input.Writer.WriteAsync(new(bytes.AsMemory(0, count), ChannelSequence.From(i, 32)));
    }
    // Controlled approved Channel substitute, test assembly only. No claim of real wire authentication.
    private sealed class Source : IPlugin, IServicePlugin {
        internal readonly Dictionary<BusinessInstanceId, Lane> Lanes = [];
        internal static PluginManifest Declaration => new() { Id = PluginId.Parse("test.approved-channel"), Publisher = "test", Version = "0.1.0", ApiRange = "*", Roles = [PluginRole.CoreService], ProvidedServices = [new(AudioReceiverPlugin.ChannelFactory, "0.1.0")] };
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IChannelFactory>(AudioReceiverPlugin.ChannelFactory, context => new Factory(this, context.Business!));
    }
    private sealed class Factory(Source source, BusinessInstanceRequest request) : IChannelFactory {
        public async Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) => await OpenMessagesAsync(channel, purpose, direction, token);
        public Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) {
            var lane = new Lane(request); source.Lanes.Add(request.Id, lane); return Task.FromResult<IChannelMessageLease>(lane);
        }
    }
    private sealed class Lane(BusinessInstanceRequest request) : IChannelMessageLease {
        public BusinessInstanceId OwnerId => request.Id; public ExecutionGeneration Generation => request.Generation;
        public SessionId SessionId => SessionId.Parse(request.Id.Value.ToString()); public ChannelId ChannelId => ChannelId.Parse("audio/primary");
        internal readonly Channel<ChannelMessage> Input = System.Threading.Channels.Channel.CreateBounded<ChannelMessage>(16);
        public Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token) => throw new NotSupportedException();
        public IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync(CancellationToken token) => Input.Reader.ReadAllAsync(token);
        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) => Task.CompletedTask;
        public async IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync([EnumeratorCancellation] CancellationToken token) { yield return new([new("audio.route", "1")]); await Task.Delay(Timeout.Infinite, token); }
        public Task ReleaseAsync(CancellationToken token) { Input.Writer.TryComplete(); return Task.CompletedTask; }
    }
    private sealed class Output : IAudioOutputLease {
        internal bool Released; internal int Samples; internal TaskCompletionSource Received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsReady { get; private set; }
        public bool Prepare() => IsReady = true;
        public void Play() { } public void Stop() { }
        public void FeedPcm(ReadOnlySpan<float> pcm) { Samples += pcm.Length; Received.TrySetResult(); }
        public void Release() { Released = true; IsReady = false; }
    }
}
