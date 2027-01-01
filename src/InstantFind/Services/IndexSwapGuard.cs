namespace InstantFind.Services;

/// <summary>
/// Rebuild swap policy: keep the live index when the crawl was incomplete or the new DB shrank sharply.
/// </summary>
public static class IndexSwapGuard
{
    public const int SharpDropMinOldCount = 1000;
    public const double SharpDropRatio = 0.50;
    public const double MassDeleteRatio = 0.25;
    public const int MassDeleteMinRows = 20;

    public static bool ShouldRefuseSwap(
        long oldCount,
        long newCount,
        bool anyRootUnreachable,
        bool anyWriteFailed)
    {
        if (anyRootUnreachable || anyWriteFailed)
            return true;
        if (oldCount > SharpDropMinOldCount && newCount < oldCount * SharpDropRatio)
            return true;
        return false;
    }

    public static string RefuseReason(
        long oldCount,
        long newCount,
        bool anyRootUnreachable,
        bool anyWriteFailed)
    {
        if (anyRootUnreachable)
            return "An indexed root was unreachable during the crawl; previous index kept.";
        if (anyWriteFailed)
            return "A rebuild database write failed; previous index kept.";
        if (oldCount > SharpDropMinOldCount && newCount < oldCount * SharpDropRatio)
            return $"New index count {newCount} is below 50% of previous {oldCount}; previous index kept.";
        return "Swap refused; previous index kept.";
    }

    /// <summary>True when too many probed rows look Missing to trust a prune.</summary>
    public static bool IsMassDelete(int probed, int missing)
    {
        if (probed < MassDeleteMinRows || missing <= 0)
            return false;
        return missing > probed * MassDeleteRatio;
    }
}
