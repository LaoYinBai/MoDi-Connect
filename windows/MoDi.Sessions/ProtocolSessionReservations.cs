using MoDi.App.Contracts.Plugins;

namespace MoDi.Sessions;

public sealed partial class ProtocolSessionOwner
{
    private int _businessReservations;
    /// <summary>Native business binding, including Prepare before the first Channel opens.</summary>
    public IDisposable ReserveBusinessBinding()
    {
        lock (_gate) {
            RequireChannelAuthority();
            if (_businessReservations >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            _businessReservations++;
            return new BusinessReservation(this);
        }
    }
    /// <summary>Explicit native/UI disconnect only. Audio Stop must not close its shared Session.</summary>
    public async Task<bool> TryCloseIdleAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Task cleanup;
        lock (_gate) {
            if (!_closing && !_closed && (_businessReservations != 0 || _channels.Count != 0 || _channelOpenings.Count != 0)) return false;
            _closing = true; cleanup = _close ??= Task.Run(CloseCoreAsync);
        }
        if (token.CanBeCanceled) await cleanup.WaitAsync(token).ConfigureAwait(false); else await cleanup.ConfigureAwait(false);
        return true;
    }
    private sealed class BusinessReservation(ProtocolSessionOwner owner) : IDisposable
    {
        private ProtocolSessionOwner? _owner = owner;
        public void Dispose() {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current != null) lock (current._gate) current._businessReservations--;
        }
    }
}
