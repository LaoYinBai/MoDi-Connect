using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Runtime;
using MoDi.Sessions;

namespace MoDi.Desktop.Composition;

/// <summary>Official single-active receiving policy and borrowed presentation projections.
/// Its process-owned plugin scope survives UI unmount. No old receiver/link/runtime is consulted.</summary>
internal sealed partial class NextCoreWindowsClient(Func<NextCoreProductComposition> product, SynchronizationContext? presentationContext)
    : IPlugin, IReceiverStatusSource, IPairingService, IAudioSettingsCommands
{
    internal static PluginManifest Declaration => new() {
        Id = PluginId.Parse("builtin.client.windows"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.21", Roles = [PluginRole.CoreService],
        PackageDependencies = [new(PluginId.Parse("core.connections"), "*"), new(PluginId.Parse("builtin.audio.client"), "*")]
    };
    private readonly object _gate = new();
    private readonly SemaphoreSlim _commands = new(1);
    private readonly CancellationTokenSource _commandsLifetime = new();
    private IResourceScope? _resources;
    private PluginInstanceId _owner;
    private IOwnedWork? _watcher, _listener;
    private CancellationTokenSource? _listenerCancellation;
    private ConfirmedConnectionDispatcher.OwnedInvitation? _invitation;
    private ProtocolSessionOwner? _session;
    private string? _error;
    private bool _closing, _connecting;
    private double _volume = 1;
    private readonly ClientState<ReceiverSnapshot> _receiver = new(new(ReceiverState.Idle, "正在启动墨堤", LinkKind.None, 1, "系统音频", "系统默认扬声器", 0, [], false, false, 0, null, null));
    private readonly ClientState<PairingSnapshot> _pairing = new(new(ReadOnlyMemory<byte>.Empty, "墨堤", null, [], false, null, null));
    private readonly ClientState<AudioSettingsSnapshot> _audio = new(new(1, "系统默认扬声器"));
    internal ClientState<NetworkStatusSnapshot> Network { get; } = new(new("未连接", "", 0, 0, []));
    ReceiverSnapshot IStateSource<ReceiverSnapshot>.Snapshot => _receiver.Snapshot;
    PairingSnapshot IStateSource<PairingSnapshot>.Snapshot => _pairing.Snapshot;
    AudioSettingsSnapshot IStateSource<AudioSettingsSnapshot>.Snapshot => _audio.Snapshot;
    event Action<ReceiverSnapshot>? IStateSource<ReceiverSnapshot>.SnapshotChanged { add => _receiver.SnapshotChanged += value; remove => _receiver.SnapshotChanged -= value; }
    event Action<PairingSnapshot>? IStateSource<PairingSnapshot>.SnapshotChanged { add => _pairing.SnapshotChanged += value; remove => _pairing.SnapshotChanged -= value; }
    event Action<AudioSettingsSnapshot>? IStateSource<AudioSettingsSnapshot>.SnapshotChanged { add => _audio.SnapshotChanged += value; remove => _audio.SnapshotChanged -= value; }
    public Task InitializeAsync(IPluginContext context, CancellationToken token) {
        token.ThrowIfCancellationRequested(); _owner = context.InstanceId; _resources = context.Resources;
        context.Resources.Defer(() => new ValueTask(ReleaseAsync(default)));
        StartRecoveryOwner(context.Resources);
        Publish();
        _watcher = context.Resources.Run(async owned => {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(owned).ConfigureAwait(false)) { Publish(); RequestRecoveryIfNeeded(); }
        });
        return Task.CompletedTask;
    }
    public async Task<OperationResult> InitializeAsync(CancellationToken token) { await product().InitializeAsync(token).ConfigureAwait(false); Publish(); return OperationResult.Success(); }
    public async Task<OperationResult> SetVolumeAsync(double volume, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(volume) || volume < 0 || volume > 1) return OperationResult.Failure("AUDIO_VOLUME_INVALID", "音量应在0到1之间");
        lock (_gate) {
            if (_closing) return OperationResult.Failure("CLIENT_STOPPED", "应用正在退出");
            product().AudioRoot.SetDefaultVolume((float)volume);
            if (product().AudioClient.Prepared is { } request && product().AudioRoot.GetMetrics(request) != null) product().AudioRoot.SetVolume(request, (float)volume);
            _volume = volume;
        }
        Publish(); return OperationResult.Success();
    }
    public async Task<OperationResult> ConnectAsync(string deviceId, CancellationToken token) {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _commandsLifetime.Token); token = lifetime.Token;
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try {
            lock (_gate) { if (_closing || _session?.GetSnapshot().Phase == ProtocolSessionPhase.Authenticated && product().AudioClient.Prepared != null) return OperationResult.Failure("CLIENT_BUSY", "请先停止当前连接"); _connecting = true; _error = null; }
            Publish();
            if (!Guid.TryParse(deviceId, out var observation)) return OperationResult.Failure("TARGET_INVALID", "目标设备已不可用");
            var core = product(); var confirmation = core.Peers.ConfirmTarget(_owner, observation);
            ProtocolSessionOwner session;
            try {
                await StopRecoveryOwnerAsync().ConfigureAwait(false);
                await core.AudioClient.StopAsync(default).ConfigureAwait(false);
                if (_session is { } previous) await previous.TryCloseIdleAsync(default).ConfigureAwait(false);
                _session = null;
                session = await core.ConnectionControl.ConnectAsync(_owner, confirmation, token).ConfigureAwait(false);
            }
            finally { core.Peers.ClearTarget(_owner, confirmation); }
            BusinessInstanceRequest? accepted = null;
            try {
                accepted = await AcceptSession(session, token).ConfigureAwait(false);
                if (session.GetLongTermPeer() != null) ArmRecovery(confirmation, session, accepted);
            }
            catch { if (accepted != null) await core.AudioClient.StopPreparedAsync(accepted, default).ConfigureAwait(false); throw; }
            return OperationResult.Success();
        } catch (OperationCanceledException) { throw; }
        catch (Exception error) { _error = FailureCode(error); return OperationResult.Failure(_error, "连接尚未就绪，请检查设备和协议能力"); }
        finally { _connecting = false; Publish(); _commands.Release(); }
    }
    private async Task<BusinessInstanceRequest> AcceptSession(ProtocolSessionOwner session, CancellationToken token, Action<BusinessInstanceRequest>? admitted = null) {
        var core = product();
        var request = await core.AudioClient.PrepareAsync(session).ConfigureAwait(false); admitted?.Invoke(request);
        try {
            await core.AudioClient.StartPreparedAsync(request, token).ConfigureAwait(false);
            lock (_gate) { if (_closing) throw new OperationCanceledException(); _session = session; }
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return request;
        } catch { await core.AudioClient.StopPreparedAsync(request, default).ConfigureAwait(false); throw; }
    }
    public async Task<OperationResult> RefreshQrAsync(CancellationToken token) {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _commandsLifetime.Token); token = lifetime.Token;
        await _commands.WaitAsync(token).ConfigureAwait(false);
        try {
            if (_closing) return OperationResult.Failure("CLIENT_STOPPED", "应用正在退出");
            var core = product();
            // An explicit QR command authorizes a local invitation/listener, never nearby-device trial connections.
            var mode = core.PairingAdmission.GetSnapshot().SelectedMode;
            var next = await core.ConnectionControl.PrepareInvitationAsync(_owner, core.LocalPeer, [TransportProviderId.Parse("transport.lan")], mode, token).ConfigureAwait(false);
            try {
                if (_invitation != null) await _invitation.DisposeAsync().ConfigureAwait(false);
                _invitation = next;
                if (_listener == null) {
                    _listenerCancellation = new();
                    _listener = _resources!.Run(async owned => {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, _listenerCancellation.Token);
                        await core.ConnectionControl.ListenAsync(_owner, TransportProviderId.Parse("transport.lan"), (session, callbackToken) => AcceptSession(session, callbackToken), linked.Token).ConfigureAwait(false);
                    });
                }
                _pairing.Set(_pairing.Snapshot with { QrPng = QrCodeHelper.GeneratePng(next.Document.Presentation), ExpiresAt = next.Document.ExpiresAt, ErrorCode = null, ErrorMessage = null }, presentationContext);
                _error = null; return OperationResult.Success();
            } catch { if (!ReferenceEquals(_invitation, next)) await next.DisposeAsync().ConfigureAwait(false); throw; }
        } catch (OperationCanceledException) { throw; }
        catch (Exception error) { _error = FailureCode(error); return OperationResult.Failure(_error, "当前协议尚不支持连接邀请"); }
        finally { Publish(); _commands.Release(); }
    }
    private const string ProtocolArtifactLoadFailure = "APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED";
    private static string FailureCode(Exception error) => error switch
    {
        ProtocolCapabilityUnavailableException unavailable => unavailable.Code,
        _ => "CLIENT_" + error.GetType().Name.ToUpperInvariant(),
    };
    private void Publish() {
        var core = product();
        var protocol = core.Protocol.GetSnapshot();
        var missing = !protocol.SupportedFeatures.Any(item => item.CapabilityId.Value == "protocol.sessions");
        var loadFailure = protocol.Failure?.Diagnostic == ProtocolArtifactLoadFailure;
        var metrics = core.AudioClient.Prepared is { } request ? core.AudioRoot.GetMetrics(request) : null;
        var session = _session?.GetSnapshot(); var authenticated = session?.Phase == ProtocolSessionPhase.Authenticated;
        var state = _recovery?.IsRunning == true ? ReceiverState.Reconnecting : _connecting ? ReceiverState.Connecting : authenticated ? metrics?.IsReceiving == true ? ReceiverState.Streaming : ReceiverState.Connected : ReceiverState.Idle;
        var provider = session?.ActivePaths.FirstOrDefault()?.ProviderId
            ?? core.Sessions.GetSnapshot().Sessions.FirstOrDefault(item => item.Id == session?.Binding.SessionId)?.Connections.FirstOrDefault(item => item.Id == session?.Binding.ConnectionId)?.Provider;
        var code = _error ?? (loadFailure ? ProtocolArtifactLoadFailure :
            missing ? "PROTOCOL_CAPABILITY_UNAVAILABLE" : core.AudioClient.Failure?.Code.ToString());
        var links = core.Transports.GetProviders().Select(provider => new LinkStatusSnapshot(MapLink(provider.Id), LinkAvailability.Inactive, provider.Id.Value,
            missing ? "等待协议支持" : "可用")).ToArray();
        var message = loadFailure ? "协议制品加载失败，本地功能可用" :
            missing ? "当前协议尚不支持NextCore连接；本地功能可用" : state.ToString();
        _receiver.Set(new(state, message, authenticated && provider is { } activeProvider ? MapLink(activeProvider) : LinkKind.None,
            metrics?.Route ?? 1, "系统音频", metrics?.Route >= 2 ? "CABLE Input（虚拟麦克风）" : "系统默认扬声器", metrics?.Rms ?? 0, links, false, false, 0, code, code == null ? null : "连接能力尚未就绪"), presentationContext);
        var observations = core.Peers.GetSnapshot().Observations;
        _pairing.Set(_pairing.Snapshot with { Devices = observations.Select(item => new PairedDeviceSnapshot(item.Id.ToString(), item.AdvertisedName ?? "附近设备", "尚未连接")).ToArray(), ErrorCode = code, ErrorMessage = code == null ? null : "当前协议尚不支持连接邀请" }, presentationContext);
        _audio.Set(new(_volume, _receiver.Snapshot.OutputDeviceLabel), presentationContext);
        Network.Set(new(_receiver.Snapshot.ActiveLink.ToString(), "", core.NativeLan?.ListeningPort ?? 0, 0, links), presentationContext);
    }
    private static LinkKind MapLink(TransportProviderId id) => id.Value switch { "transport.lan" => LinkKind.Lan, "transport.p2p" => LinkKind.WifiDirect, "transport.bluetooth" => LinkKind.Bluetooth, "transport.usb" => LinkKind.Usb, _ => LinkKind.None };
    public async Task ReleaseAsync(CancellationToken token) {
        lock (_gate) _closing = true;
        _commandsLifetime.Cancel(); _watcher?.RequestCancel(); _listenerCancellation?.Cancel(); _recoveryWorker?.RequestCancel();
        await StopRecoveryOwnerAsync().ConfigureAwait(false);
        await _commands.WaitAsync().ConfigureAwait(false);
        try {
            if (_listener != null) try { await _listener.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (_invitation != null) await _invitation.DisposeAsync().ConfigureAwait(false);
            await product().AudioClient.StopAsync(default).ConfigureAwait(false);
            // Core Session owner closes shared connections at product shutdown, not this audio client.
            if (_recoveryWorker != null) try { await _recoveryWorker.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (_watcher != null) try { await _watcher.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { }
        } finally { _commands.Release(); }
    }
    public void Dispose() { /* Borrowed projections own no backend lifetime. Host performs awaited cleanup. */ }
}
internal sealed class ClientState<T>(T initial) : IStateSource<T> where T : notnull
{
    private T _snapshot = initial;
    public T Snapshot => _snapshot;
    public event Action<T>? SnapshotChanged;
    internal void Set(T value, SynchronizationContext? context) {
        _snapshot = value;
        void Notify() => SnapshotChanged?.Invoke(value);
        if (context != null && context != SynchronizationContext.Current) context.Post(_ => Notify(), null); else Notify();
    }
}
