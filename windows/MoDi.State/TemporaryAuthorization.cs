using MoDi.App.Contracts.Connectivity;

namespace MoDi.State;

/// <summary>One runtime-owned temporary authorization. The clock must be monotonic and include suspend.</summary>
public sealed class TemporaryAuthorization
{
    public const long WindowUs = 24 * 60 * 60 * 1_000_000L;
    private readonly PeerId _peer;
    private readonly SessionId _session;
    private readonly Func<long> _nowUs;
    private readonly object _gate = new();
    private long _lastTime;
    private long _lastGeneration;
    private long? _deadline;
    private bool _revoked;

    public TemporaryAuthorization(PeerId peer, SessionId session, Func<long> nowUs)
    {
        if (string.IsNullOrEmpty(peer.Value) || string.IsNullOrEmpty(session.Value))
            throw new ArgumentException("Temporary authority requires a peer and session");
        ArgumentNullException.ThrowIfNull(nowUs);
        _peer = peer;
        _session = session;
        _nowUs = nowUs;
    }

    public long? DeadlineUs { get { lock (_gate) return _deadline; } }

    public bool IsActive
    {
        get { lock (_gate) return TryReadActive(out _); }
    }

    /// <summary>Called only by the host after it verifies the exact recovery result.</summary>
    public bool RecordVerifiedReconnect(PeerId peer, SessionId session, long generation, long completedAtUs)
    {
        lock (_gate)
        {
            if (peer != _peer || session != _session || generation <= 0 || generation < _lastGeneration ||
                completedAtUs < 0 || !TryReadActive(out long now) || completedAtUs > now)
                return false;
            if (_deadline is null)
            {
                if (completedAtUs > long.MaxValue - WindowUs)
                {
                    _revoked = true;
                    return false;
                }
                long cutoff = completedAtUs + WindowUs;
                _deadline = cutoff;
                if (now >= cutoff)
                {
                    _revoked = true;
                    return false;
                }
            }
            _lastGeneration = generation;
            return true;
        }
    }

    public void Revoke()
    {
        lock (_gate) _revoked = true;
    }

    private bool TryReadActive(out long now)
    {
        now = _lastTime;
        if (_revoked) return false;
        now = _nowUs();
        if (now < _lastTime || _deadline is long deadline && now >= deadline)
        {
            _revoked = true;
            return false;
        }
        _lastTime = now;
        return true;
    }
}
