using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Transfers a verified provisional owner through the existing NextCore binding port.</summary>
internal sealed class ProtocolAdmissionHandoff : IProtocolAdmissionLease
{
    internal static ProtocolAdmissionHandoff FromNative(IProtocolAdmissionUsage provisional, PluginInstanceId owner,
        ProtocolHostSessionState state, Func<IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>> bind,
        Func<Task> close)
    {
        var peer = state.VerifiedPeer ?? throw new InvalidOperationException("Native admission has no current verified peer");
        return new(provisional, owner, peer, () => state.VerifiedPeer == peer, bind, close);
    }

    private readonly IProtocolAdmissionUsage _provisional;
    private readonly PluginInstanceId _owner;
    private readonly Func<bool> _evidenceCurrent;
    private readonly Func<IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>> _bind;
    private readonly Func<Task> _close;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private volatile bool _transferred, _closing;
    private Task? _cleanup;

    internal ProtocolAdmissionHandoff(IProtocolAdmissionUsage provisional, PluginInstanceId owner,
        PeerId verifiedPeer, Func<bool> evidenceCurrent,
        Func<IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>> bind,
        Func<Task> close)
    {
        _provisional = provisional;
        Binding = provisional.Binding;
        if (!PeerId.TryParse(verifiedPeer.Value, out _) || verifiedPeer == Binding.LocalPeer ||
            (Binding.ExpectedPeer is PeerId expected && verifiedPeer != expected) || owner.Value == Guid.Empty)
            throw new ArgumentException("Verified peer does not match the admission attempt");
        VerifiedPeer = verifiedPeer;
        _owner = owner;
        _evidenceCurrent = evidenceCurrent;
        _bind = bind;
        _close = close;
    }

    public ProtocolAdmissionBinding Binding { get; }
    public PeerId VerifiedPeer { get; }
    public bool IsCurrent => !_closing && !_transferred && _evidenceCurrent();

    public async Task<IProtocolSessionLease> BindSessionAsync(ProtocolSessionBinding binding,
        IProtocolConnectionUsage usage, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!IsCurrent || _provisional.IsActive || !usage.IsActive || usage.OwnerId != _owner ||
                binding != usage.Binding || binding.ConnectionId != Binding.ConnectionId ||
                binding.LocalPeer != Binding.LocalPeer || binding.ExpectedPeer != VerifiedPeer ||
                !SessionId.TryParse(binding.SessionId.Value, out _) ||
                binding.ConnectionGeneration.Value <= 0 || usage.Descriptor != _provisional.Descriptor)
                throw new InvalidOperationException("Session does not own the verified physical usage");
            token.ThrowIfCancellationRequested();
            var session = await _bind(usage, token).ConfigureAwait(false);
            _transferred = true;
            return session;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task CloseAsync(CancellationToken token)
    {
        Task cleanup;
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_transferred) return;
            _closing = true;
            cleanup = _cleanup ??= Task.Run(_close);
        }
        finally { _lifecycle.Release(); }
        await cleanup.WaitAsync(token).ConfigureAwait(false);
    }
}
