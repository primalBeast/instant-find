namespace InstantFind.Models;

/// <summary>
/// Allows only one silent refresh in flight. Extra requests set a single pending flag.
/// Pending is cleared only when a refresh actually starts.
/// </summary>
public sealed class SilentRefreshGate
{
    public bool InFlight { get; private set; }
    public bool Pending { get; private set; }

    /// <summary>
    /// Record that a refresh is needed. If one is already running, only the pending flag is set.
    /// </summary>
    public void MarkNeeded()
    {
        if (InFlight)
            Pending = true;
    }

    /// <summary>
    /// Start a refresh if none is in flight. Clears <see cref="Pending"/> only on start.
    /// Returns false when the caller should wait (already in flight; pending is set).
    /// </summary>
    public bool TryBegin()
    {
        if (InFlight)
        {
            Pending = true;
            return false;
        }

        InFlight = true;
        Pending = false;
        return true;
    }

    /// <summary>
    /// Mark the in-flight refresh finished. Returns true when a pending refresh should start next.
    /// Does not clear <see cref="Pending"/> — the next <see cref="TryBegin"/> does that.
    /// </summary>
    public bool EndAndHasPending()
    {
        InFlight = false;
        return Pending;
    }

    /// <summary>Defer without starting (context menu / paused UI). Does not clear pending.</summary>
    public void Defer()
    {
        Pending = true;
    }
}
