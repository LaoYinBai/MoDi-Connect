using System.Threading.Channels;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Trust;

namespace MoDi.State;

/// <summary>Cancellable, coalescing trust snapshot subscription hub.
/// Supports both generation-scoped IServiceLease views (ITrustUpdates) and IDisposable direct UI handles.</summary>
internal sealed class TrustUpdateHub(Func<TrustDomainViewSnapshot> current)
{
    private readonly object _gate = new();
    private readonly Func<TrustDomainViewSnapshot> _current = current;
    private readonly HashSet<ScopedView> _scopedListeners = [];
    private readonly HashSet<DirectHandle> _directListeners = [];
    private bool _closed;

    internal int SubscriberCount
    {
        get
        {
            lock (_gate) return _scopedListeners.Count + _directListeners.Count;
        }
    }

    internal ITrustUpdates CreateScopedView(IResourceScope resources) => new ScopedView(this, resources);

    internal IDisposable SubscribeDirect(ITrustSnapshotObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var handle = new DirectHandle(this, observer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_scopedListeners.Count + _directListeners.Count >= 128)
                throw new InvalidOperationException("Trust observer budget exceeded");
            _directListeners.Add(handle);
        }
        handle.Start(_current());
        return handle;
    }

    internal void Publish()
    {
        TrustDomainViewSnapshot snapshot;
        ScopedView[] scoped;
        DirectHandle[] direct;
        lock (_gate)
        {
            if (_closed || (_scopedListeners.Count == 0 && _directListeners.Count == 0)) return;
            scoped = _scopedListeners.ToArray();
            direct = _directListeners.ToArray();
        }
        snapshot = _current();
        foreach (var listener in scoped) listener.Queue.Writer.TryWrite(snapshot);
        foreach (var listener in direct) listener.Queue.Writer.TryWrite(snapshot);
    }

    internal void Close()
    {
        DirectHandle[] direct;
        lock (_gate)
        {
            _closed = true;
            foreach (var listener in _scopedListeners) listener.Queue.Writer.TryComplete();
            direct = _directListeners.ToArray();
            _directListeners.Clear();
        }
        foreach (var listener in direct) listener.Dispose();
    }

    private sealed class ScopedView(TrustUpdateHub hub, IResourceScope resources) : ITrustUpdates
    {
        internal readonly Channel<TrustDomainViewSnapshot> Queue = Channel.CreateBounded<TrustDomainViewSnapshot>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private int _state;
        private PluginFailure? _failure;

        public TrustSubscriptionSnapshot GetStatus() => new((TrustSubscriptionState)Volatile.Read(ref _state), _failure);

        public void Subscribe(ITrustSnapshotObserver observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            if (Interlocked.CompareExchange(ref _state, (int)TrustSubscriptionState.Active, 0) != 0)
                throw new InvalidOperationException("Acquire a new lease after the previous trust subscription has stopped");
            try
            {
                lock (hub._gate)
                {
                    ObjectDisposedException.ThrowIf(hub._closed, hub);
                    if (hub._scopedListeners.Count + hub._directListeners.Count >= 128)
                        throw new InvalidOperationException("Trust observer budget exceeded");
                    hub._scopedListeners.Add(this);
                    resources.Defer(() => { Remove(); return ValueTask.CompletedTask; });
                    Queue.Writer.TryWrite(hub._current());
                    resources.Run(async token =>
                    {
                        try
                        {
                            await foreach (var snapshot in Queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
                            {
                                token.ThrowIfCancellationRequested();
                                observer.OnSnapshot(snapshot);
                            }
                        }
                        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
                        {
                            Fail();
                            throw;
                        }
                        finally
                        {
                            Interlocked.CompareExchange(ref _state, (int)TrustSubscriptionState.Stopped, (int)TrustSubscriptionState.Active);
                        }
                    });
                }
            }
            catch
            {
                Fail();
                Remove();
                throw;
            }
        }

        private void Fail()
        {
            _failure = new(PluginFailureCode.InternalFailure, "Trust observer callback or registration failed");
            Volatile.Write(ref _state, (int)TrustSubscriptionState.Failed);
        }

        private void Remove()
        {
            lock (hub._gate)
            {
                hub._scopedListeners.Remove(this);
                Queue.Writer.TryComplete();
            }
            Interlocked.CompareExchange(ref _state, (int)TrustSubscriptionState.Stopped, (int)TrustSubscriptionState.Active);
        }
    }

    private sealed class DirectHandle(TrustUpdateHub hub, ITrustSnapshotObserver observer) : IDisposable
    {
        internal readonly Channel<TrustDomainViewSnapshot> Queue = Channel.CreateBounded<TrustDomainViewSnapshot>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        private readonly CancellationTokenSource _cts = new();
        private Task? _worker;
        private int _disposed;

        internal void Start(TrustDomainViewSnapshot initial)
        {
            Queue.Writer.TryWrite(initial);
            _worker = Task.Run(async () =>
            {
                try
                {
                    await foreach (var snapshot in Queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                    {
                        _cts.Token.ThrowIfCancellationRequested();
                        observer.OnSnapshot(snapshot);
                    }
                }
                catch
                {
                    Dispose();
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (hub._gate) hub._directListeners.Remove(this);
            Queue.Writer.TryComplete();
            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
