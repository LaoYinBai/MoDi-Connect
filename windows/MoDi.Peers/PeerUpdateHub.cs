using System.Threading.Channels;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Peers;

// Shares only the directory's metadata lock; callbacks always execute on their binding-owned worker.
internal sealed class PeerUpdateHub(object gate, Func<PeerDirectorySnapshot> current)
{
    private readonly object _gate = gate;
    private readonly Func<PeerDirectorySnapshot> _current = current;
    private readonly HashSet<View> _listeners = [];
    private bool _closed;
    internal bool HasSubscribers { get { lock (_gate) return _listeners.Count > 0; } }
    internal IPeerUpdates CreateView(PluginInstanceId caller, IResourceScope resources) => new View(this, caller, resources);
    internal void Publish(PeerDirectorySnapshot snapshot)
    { lock (_gate) foreach (var listener in _listeners) listener.Queue.Writer.TryWrite(snapshot); }
    internal void Close()
    {
        lock (_gate) { _closed = true; foreach (var listener in _listeners) listener.Queue.Writer.TryComplete(); }
    }
    private sealed class View(PeerUpdateHub hub, PluginInstanceId caller, IResourceScope resources) : IPeerUpdates
    {
        internal readonly Channel<PeerDirectorySnapshot> Queue = Channel.CreateBounded<PeerDirectorySnapshot>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private int _state;
        private PluginFailure? _failure;
        public PeerSubscriptionSnapshot GetStatus() => new((PeerSubscriptionState)Volatile.Read(ref _state), _failure);
        public void Subscribe(IPeerSnapshotObserver observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            if (Interlocked.CompareExchange(ref _state, (int)PeerSubscriptionState.Active, 0) != 0)
                throw new InvalidOperationException("Acquire a new lease after the previous subscription has stopped");
            try
            {
                lock (hub._gate)
                {
                    ObjectDisposedException.ThrowIf(hub._closed, hub);
                    if (hub._listeners.Count >= 128) throw new InvalidOperationException("Observer budget exceeded");
                    hub._listeners.Add(this);
                    resources.Defer(() => { Remove(); return ValueTask.CompletedTask; });
                    Queue.Writer.TryWrite(hub._current());
                    resources.Run(async token =>
                    {
                        try
                        {
                            await foreach (var snapshot in Queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
                            {
                                token.ThrowIfCancellationRequested();
                                observer.OnSnapshot(snapshot with { Targets = Array.AsReadOnly(snapshot.Targets.Where(target => target.OwnerId == caller).ToArray()) });
                            }
                        }
                        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                        {
                            Fail(); throw;
                        }
                        finally { Interlocked.CompareExchange(ref _state, (int)PeerSubscriptionState.Stopped, (int)PeerSubscriptionState.Active); }
                    });
                }
            }
            catch { Fail(); Remove(); throw; }
        }
        private void Fail()
        {
            _failure = new(PluginFailureCode.InternalFailure, "Peer observer callback or registration failed");
            Volatile.Write(ref _state, (int)PeerSubscriptionState.Failed);
        }
        private void Remove()
        {
            lock (hub._gate) { hub._listeners.Remove(this); Queue.Writer.TryComplete(); }
            Interlocked.CompareExchange(ref _state, (int)PeerSubscriptionState.Stopped, (int)PeerSubscriptionState.Active);
        }
    }
}
