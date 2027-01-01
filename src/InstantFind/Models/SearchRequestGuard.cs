namespace InstantFind.Models;

/// <summary>
/// Stale-result guard for overlapping user searches and silent refreshes.
/// A completed request may apply only when its generation is still current
/// and the captured query + options still match the live UI state.
/// </summary>
public static class SearchRequestGuard
{
    public static bool IsCurrentGeneration(int requestGeneration, int currentGeneration)
        => requestGeneration == currentGeneration;

    public static bool QueryMatches(string? captured, string? current)
        => string.Equals(captured ?? string.Empty, current ?? string.Empty, StringComparison.Ordinal);

    public static bool OptionsMatch(SearchOptions? captured, SearchOptions? current)
    {
        if (captured is null || current is null)
            return captured is null && current is null;

        if (captured.MatchMode != current.MatchMode) return false;
        if (captured.MatchCase != current.MatchCase) return false;
        if (captured.WholeWord != current.WholeWord) return false;
        if (captured.UseRegex != current.UseRegex) return false;
        if (!SameList(captured.EnabledDrivePrefixes, current.EnabledDrivePrefixes)) return false;
        if (!SameList(captured.ExcludePathPrefixes, current.ExcludePathPrefixes)) return false;
        return true;
    }

    public static bool ShouldApply(
        int requestGeneration,
        int currentGeneration,
        string? capturedQuery,
        string? currentQuery,
        SearchOptions? capturedOptions,
        SearchOptions? currentOptions)
    {
        return IsCurrentGeneration(requestGeneration, currentGeneration)
               && QueryMatches(capturedQuery, currentQuery)
               && OptionsMatch(capturedOptions, currentOptions);
    }

    private static bool SameList(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        a ??= Array.Empty<string>();
        b ??= Array.Empty<string>();
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
