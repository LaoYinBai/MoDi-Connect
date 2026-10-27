using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Peers;

internal sealed class PeerTargetCommandsView : IPeerTargetCommands
{
    private readonly PeerDirectory _directory;
    private readonly PluginInstanceId _caller;
    private readonly object _gate = new();
    private readonly HashSet<Guid> _owned = [];
    private bool _closed;
    internal PeerTargetCommandsView(PeerDirectory directory, PluginInstanceId caller, IResourceScope resources)
    {
        _directory = directory; _caller = caller;
        resources.Defer(() => { Close(); return ValueTask.CompletedTask; });
    }
    public Guid ConfirmTarget(Guid observationId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var id = _directory.ConfirmTarget(_caller, observationId); _owned.Add(id); return id;
        }
    }
    public void ClearTarget(Guid confirmationId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_owned.Contains(confirmationId)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            _directory.ClearTarget(_caller, confirmationId); _owned.Remove(confirmationId);
        }
    }
    private void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            foreach (var id in _owned) _directory.ClearTarget(_caller, id);
            _owned.Clear();
        }
    }
}
