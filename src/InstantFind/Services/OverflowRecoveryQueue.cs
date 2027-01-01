namespace InstantFind.Services;

/// <summary>
/// Queues watcher overflow / Error recovery roots. A root enqueued while recovery is
/// running is kept and processed after the current pass (never dropped).
/// </summary>
public sealed class OverflowRecoveryQueue
{
    private readonly object _gate = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _order = new();
    private int _running;

    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    public bool IsRunning => Volatile.Read(ref _running) != 0;

    /// <summary>Enqueue a root (or "*" for all roots). Returns true if the caller should start a worker.</summary>
    public bool Enqueue(string? root)
    {
        var key = string.IsNullOrWhiteSpace(root) ? "*" : root.Trim();
        lock (_gate)
        {
            if (_pending.Add(key))
                _order.Enqueue(key);
            if (_running != 0)
                return false;
            _running = 1;
            return true;
        }
    }

    /// <summary>Take the next queued root. Returns false when the queue is empty (worker should exit).</summary>
    public bool TryDequeue(out string root)
    {
        lock (_gate)
        {
            while (_order.Count > 0)
            {
                var next = _order.Dequeue();
                if (_pending.Remove(next))
                {
                    root = next;
                    return true;
                }
            }

            _running = 0;
            root = "";
            return false;
        }
    }

    /// <summary>If work arrived after the worker saw empty, restart.</summary>
    public bool TryRestart()
    {
        lock (_gate)
        {
            if (_pending.Count == 0 || _running != 0)
                return false;
            _running = 1;
            return true;
        }
    }
}
