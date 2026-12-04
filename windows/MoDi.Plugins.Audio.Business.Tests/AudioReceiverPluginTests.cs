using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Concentus.Enums;
using Concentus.Structs;
using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugins.Audio.Output;
using MoDi.Runtime;
using Xunit;

namespace MoDi.Plugins.Audio.Business.Tests;

public sealed class AudioReceiverPluginTests
{
    [Fact]
    public async Task Native_metrics_and_volume_are_exact_generation_and_do_not_claim_data_before_receiving()
    {
        await using var fixture = new Fixture(); await fixture.Load(); var a = fixture.Owner(); var b = fixture.Owner();
        await a.StartAsync(); await b.StartAsync();
        static BusinessInstanceRequest Request(BusinessInstanceController owner) => new(owner.Snapshot.Id, owner.Snapshot.Scope, owner.Snapshot.Generation);
        var requestA = Request(a); var requestB = Request(b);
        Assert.Equal(0, fixture.Plugin.GetMetrics(requestA)!.DecodedFrames);
        fixture.Plugin.SetVolume(requestA, .25f); Assert.Equal(.25f, fixture.Plugin.GetMetrics(requestA)!.Volume); Assert.Equal(1f, fixture.Plugin.GetMetrics(requestB)!.Volume);
        await Feed(fixture.Lanes[a.Snapshot.Id]); await fixture.Speakers[a.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var metrics = fixture.Plugin.GetMetrics(requestA)!; Assert.True(metrics.ReceivedPackets > 0); Assert.True(metrics.DecodedFrames > 0); Assert.True(double.IsFinite(metrics.Rms));
        await a.StopAsync(default); Assert.Null(fixture.Plugin.GetMetrics(requestA));
        await a.StartAsync(); Assert.Throws<ServiceAccessException>(() => fixture.Plugin.SetVolume(requestA, 1f));
        Assert.Equal(1f, fixture.Plugin.GetMetrics(Request(a))!.Volume);
        await a.StopAsync(default); await b.StopAsync(default);
    }
    [Theory]
    [InlineData(1, true, false)]
    [InlineData(2, false, true)]
    [InlineData(3, true, true)]
    [InlineData(4, false, true)]
    public async Task Existing_route_selects_only_its_required_outputs_including_cable_without_speaker(int route, bool speaker, bool cable)
    {
        await using var fixture = new Fixture { Route = route, SpeakerAvailable = speaker, CableAvailable = cable };
        await fixture.Load(); var owner = fixture.Owner(); await owner.StartAsync();
        await Feed(fixture.Lanes[owner.Snapshot.Id]);
        if (speaker) await fixture.Speakers[owner.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (cable) await fixture.Cables[owner.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(speaker, fixture.Speakers[owner.Snapshot.Id].First.Task.IsCompleted);
        Assert.Equal(cable, fixture.Cables[owner.Snapshot.Id].First.Task.IsCompleted);
        Assert.Equal(route.ToString(), fixture.Lanes[owner.Snapshot.Id].Published!.Values.Single(item => item.Name == "audio.route-ack").Value);
        await owner.StopAsync(default);
    }
    [Fact]
    public async Task Missing_required_virtual_cable_is_rejected_without_falling_back_to_another_route()
    {
        await using var fixture = new Fixture { Route = 2, CableAvailable = false }; await fixture.Load(); var owner = fixture.Owner();
        await Assert.ThrowsAnyAsync<Exception>(() => owner.StartAsync()); await owner.StopAsync(default);
        Assert.Equal("output-unavailable", fixture.Lanes[owner.Snapshot.Id].Published!.Values.Single(item => item.Name == "audio.route-error").Value);
        Assert.False(fixture.Speakers[owner.Snapshot.Id].First.Task.IsCompleted);
    }
    [Fact]
    public async Task Loaded_root_has_no_side_effects_and_two_businesses_release_only_their_own_usage()
    {
        await using var fixture = new Fixture(); await fixture.Load(); Assert.Empty(fixture.Lanes);
        var a = fixture.Owner(); var b = fixture.Owner(); await a.StartAsync(); await b.StartAsync();
        await Feed(fixture.Lanes[a.Snapshot.Id]); await Feed(fixture.Lanes[b.Snapshot.Id]);
        await fixture.Speakers[a.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.Speakers[b.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await a.StopAsync(CancellationToken.None); Assert.True(fixture.Speakers[a.Snapshot.Id].Released);
        Assert.False(fixture.Speakers[b.Snapshot.Id].Released); Assert.Equal(0, fixture.Lanes[b.Snapshot.Id].Releases);
        await b.StopAsync(CancellationToken.None); Assert.Equal(1, fixture.Lanes[a.Snapshot.Id].Releases); Assert.Equal(1, fixture.Lanes[b.Snapshot.Id].Releases);
    }
    [Fact]
    public async Task Foreign_channel_is_refused_before_output_acquisition_and_never_closed()
    {
        await using var fixture = new Fixture { Foreign = true }; await fixture.Load(); var owner = fixture.Owner();
        await Assert.ThrowsAnyAsync<Exception>(owner.StartAsync); await owner.StopAsync(CancellationToken.None);
        Assert.Empty(fixture.Speakers); Assert.Equal(0, fixture.Lanes[owner.Snapshot.Id].Releases); Assert.Equal(1, fixture.ServiceReleases);
    }
    [Fact]
    public async Task Missing_channel_never_opens_native_outputs_or_uses_a_transport_fallback()
    {
        await using var fixture = new Fixture { MissingChannel = true }; await fixture.Load(); var owner = fixture.Owner();
        await Assert.ThrowsAnyAsync<Exception>(owner.StartAsync); await owner.StopAsync(CancellationToken.None);
        Assert.Empty(fixture.Speakers); Assert.Empty(fixture.Lanes);
    }
    [Fact]
    public async Task Restart_uses_a_fresh_channel_generation_and_does_not_reuse_old_outputs()
    {
        await using var fixture = new Fixture(); await fixture.Load(); var owner = fixture.Owner(); await owner.StartAsync();
        var oldLane = fixture.Lanes[owner.Snapshot.Id]; var oldOutput = fixture.Speakers[owner.Snapshot.Id]; var generation = owner.Snapshot.Generation;
        await owner.StopAsync(CancellationToken.None); await owner.StartAsync();
        Assert.NotEqual(generation, owner.Snapshot.Generation); Assert.NotSame(oldLane, fixture.Lanes[owner.Snapshot.Id]);
        Assert.True(oldOutput.Released); Assert.False(fixture.Speakers[owner.Snapshot.Id].Released);
        await Feed(fixture.Lanes[owner.Snapshot.Id]); await fixture.Speakers[owner.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, oldLane.Releases); await owner.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Failed_output_release_is_retained_and_forbids_starting_a_replacement()
    {
        var fixture = new Fixture(); await fixture.Load(); var owner = fixture.Owner(); await owner.StartAsync();
        fixture.Speakers[owner.Snapshot.Id].FailRelease = true;
        await Assert.ThrowsAnyAsync<Exception>(() => owner.StopAsync(CancellationToken.None));
        Assert.Equal(BusinessInstanceState.StopFailed, owner.Snapshot.State);
        await Assert.ThrowsAnyAsync<Exception>(owner.StartAsync);
        await Assert.ThrowsAnyAsync<Exception>(() => owner.StopAsync(CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.DisposeAsync().AsTask());
    }
    [Theory]
    [InlineData(0)] [InlineData(16)]
    public async Task Missing_or_unsupported_sequence_metadata_fails_only_that_business(int bits)
    {
        await using var fixture = new Fixture(); await fixture.Load(); var owner = fixture.Owner(); await owner.StartAsync();
        await fixture.Lanes[owner.Snapshot.Id].Input.Writer.WriteAsync(new(Packet(), bits == 0 ? null : ChannelSequence.From(0, bits)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (owner.Snapshot.State == BusinessInstanceState.Running) await Task.Delay(1, deadline.Token);
        await owner.StopAsync(CancellationToken.None); Assert.NotNull(owner.Snapshot.Failure);
        Assert.True(fixture.Speakers[owner.Snapshot.Id].Released); Assert.Equal(1, fixture.Lanes[owner.Snapshot.Id].Releases);
    }
    [Fact]
    public async Task Sixty_four_bit_sequence_metadata_decodes_cleanly()
    {
        await using var fixture = new Fixture(); await fixture.Load(); var owner = fixture.Owner(); await owner.StartAsync();
        var lane = fixture.Lanes[owner.Snapshot.Id];
        for (ulong seq = 0; seq < 6; seq++) await lane.Input.Writer.WriteAsync(new(Packet(), ChannelSequence.From(seq, 64)));
        await fixture.Speakers[owner.Snapshot.Id].First.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var metrics = fixture.Plugin.GetMetrics(new(owner.Snapshot.Id, owner.Snapshot.Scope, owner.Snapshot.Generation))!;
        Assert.Equal(6, metrics.ReceivedPackets);
        Assert.True(metrics.DecodedFrames > 0);
        Assert.Equal(BusinessInstanceState.Running, owner.Snapshot.State);
        await owner.StopAsync(CancellationToken.None);
    }
    private static async Task Feed(Lane lane) { for (uint seq = 0; seq < 6; seq++) await lane.Input.Writer.WriteAsync(new(Packet(), ChannelSequence.From(seq, 32))); }
    private static byte[] Packet()
    {
#pragma warning disable CS0618
        var encoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO); var bytes = new byte[4096];
        var count = encoder.Encode(new short[960], 0, 960, bytes, 0, bytes.Length); return bytes[..count];
#pragma warning restore CS0618
    }
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly AudioReceiverPlugin Plugin = new();
        private readonly OwnedResourceScope _root = new();
        public bool Foreign, MissingChannel;
        public int Route = 1; public bool SpeakerAvailable = true, CableAvailable = true;
        public int ServiceReleases;
        public readonly ConcurrentDictionary<BusinessInstanceId, Lane> Lanes = new();
        public readonly ConcurrentDictionary<BusinessInstanceId, Output> Speakers = new();
        public readonly ConcurrentDictionary<BusinessInstanceId, Output> Cables = new();
        public Task Load() => Plugin.InitializeAsync(new RootContext(_root), CancellationToken.None);
        public BusinessInstanceController Owner() => new(Plugin, BusinessInstanceId.New(), BusinessScope.ForPeer(PeerId.Parse("test-peer")),
            (request, _) => new Resolver(this, request));
        public async ValueTask DisposeAsync() { await Plugin.ReleaseAsync(CancellationToken.None); await _root.StopAsync(CancellationToken.None); }
        private sealed record RootContext(IResourceScope Resources) : IPluginContext
        {
            public PluginId PluginId => AudioReceiverPlugin.Declaration.Id;
            public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
            public IServiceResolver Services => throw new InvalidOperationException("Loading must not acquire business resources");
        }
        private sealed class Resolver(Fixture fixture, BusinessInstanceRequest request) : IServiceResolver
        {
            public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class
            {
                object service;
                if (capability == AudioReceiverPlugin.ChannelFactory) service = new LaneFactory(fixture, request);
                else if (capability == AudioReceiverPlugin.SpeakerOutput) { var output = new Output { Available = fixture.SpeakerAvailable }; fixture.Speakers[request.Id] = output; service = new OutputFactory(output); }
                else if (capability == AudioReceiverPlugin.CableOutput) { var output = new Output { Available = fixture.CableAvailable }; fixture.Cables[request.Id] = output; service = new OutputFactory(output); }
                else throw new InvalidOperationException("Unexpected capability");
                return Task.FromResult<IServiceLease<T>>(new Lease<T>((T)service, () => Interlocked.Increment(ref fixture.ServiceReleases)));
            }
        }
    }
    private sealed class LaneFactory(Fixture fixture, BusinessInstanceRequest request) : IChannelFactory {
        public async Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) => await OpenMessagesAsync(channel, purpose, direction, token);
        public Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken token) {
            Assert.Equal("audio/primary", channel.Value); Assert.Equal(AudioReceiverPlugin.ReceiveCapability, purpose); Assert.Equal(ChannelFlowDirection.ReceiveOnly, direction);
            if (fixture.MissingChannel) throw new InvalidOperationException("No approved channel provider");
            var lane = new Lane(request, fixture.Foreign, fixture.Route); fixture.Lanes[request.Id] = lane; return Task.FromResult<IChannelMessageLease>(lane);
        }
    }
    private sealed class OutputFactory(IAudioOutputLease output) : IAudioOutputFactory { public Task<IAudioOutputLease> OpenAsync(CancellationToken token) => Task.FromResult(output); }
    private sealed class Lease<T>(T service, Action release) : IServiceLease<T> where T : class
    {
        public T Service => service;
        public ValueTask DisposeAsync() { release(); return ValueTask.CompletedTask; }
    }
    private sealed class Lane(BusinessInstanceRequest request, bool foreign, int route = 1) : IChannelMessageLease
    {
        public BusinessInstanceId OwnerId { get; } = foreign ? BusinessInstanceId.New() : request.Id;
        public ExecutionGeneration Generation => request.Generation;
        public SessionId SessionId => SessionId.Parse(request.Id.Value.ToString());
        public ChannelId ChannelId => ChannelId.Parse("audio/primary");
        public readonly System.Threading.Channels.Channel<ChannelMessage> Input = System.Threading.Channels.Channel.CreateBounded<ChannelMessage>(16);
        public ChannelProperties? Published;
        public Task UpdateLocalPropertiesAsync(ChannelProperties properties, CancellationToken token) { Published = properties; return Task.CompletedTask; }
        public async IAsyncEnumerable<ChannelProperties> WatchPeerPropertiesAsync([EnumeratorCancellation] CancellationToken token) { yield return new([new("audio.route", route.ToString())]); await Task.Delay(Timeout.Infinite, token); }
        public int Releases;
        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Choose one structured receive view");
        public async IAsyncEnumerable<ChannelMessage> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        { await foreach (var item in Input.Reader.ReadAllAsync(cancellationToken)) yield return item; }
        public Task ReleaseAsync(CancellationToken cancellationToken) { if (Interlocked.Increment(ref Releases) == 1) Input.Writer.TryComplete(); return Task.CompletedTask; }
    }
    private sealed class Output : IAudioOutputLease
    {
        public bool Released, FailRelease, Available = true; private bool _prepared;
        public bool IsReady => _prepared && Available && !Released;
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Prepare() => _prepared = Available && !Released;
        public void Play() { }
        public void Stop() { }
        public void FeedPcm(ReadOnlySpan<float> pcm) => First.TrySetResult();
        public void Release() { if (FailRelease) throw new IOException("Controlled output cleanup failure"); Released = true; }
    }
}
