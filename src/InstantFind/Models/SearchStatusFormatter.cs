using System.Globalization;
using System.Text.RegularExpressions;
using InstantFind.Services;

namespace InstantFind.Models;

/// <summary>
/// Locked status-bar copy for search results. No extra chrome.
/// </summary>
public static class SearchStatusFormatter
{
    public const string Searching = "Searching…";
    public const string NoMatches = "No matches";
    public const string NoDrivesSelected = "No drives selected";
    public const string InvalidRegex = "Invalid regex";

    private static readonly Regex RelativeDateToken = new(
        @"\bdm:(?<token>today|yesterday|thisweek|thismonth|thisyear)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ResultCount(int count)
    {
        if (count == 1) return "1 result";
        return $"{count:N0} results";
    }

    public static string LimitReached(int count)
        => $"Showing {count:N0} results (limit reached — refine your search)";

    public static string ReadyIndexed(long count)
        => $"Ready — {count:N0} items indexed";

    /// <summary>
    /// Status after a finished search. Zero hits with a relative <c>dm:</c> token
    /// include the range QueryParser already computed.
    /// </summary>
    public static string ForResults(
        int count,
        int maxResults,
        bool invalidRegex,
        bool noDrivesSelected,
        string? query,
        MatchMode matchMode = MatchMode.And,
        bool useRegex = false)
    {
        if (noDrivesSelected)
            return NoDrivesSelected;
        if (invalidRegex)
            return InvalidRegex;
        if (count >= maxResults && maxResults > 0)
            return LimitReached(count);
        if (count <= 0)
            return FormatNoMatches(query, matchMode, useRegex);
        return ResultCount(count);
    }

    public static string FormatNoMatches(string? query, MatchMode matchMode = MatchMode.And, bool useRegex = false)
    {
        var hint = TryRelativeDateHint(query, matchMode, useRegex);
        return hint is null ? NoMatches : $"{NoMatches} · {hint}";
    }

    /// <summary>
    /// When <paramref name="query"/> contains a relative dm: token, returns
    /// <c>dm:&lt;token&gt; = &lt;resolved date range&gt;</c> using QueryParser bounds.
    /// </summary>
    public static string? TryRelativeDateHint(string? query, MatchMode matchMode = MatchMode.And, bool useRegex = false)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        var match = RelativeDateToken.Match(query);
        if (!match.Success)
            return null;

        var token = match.Groups["token"].Value.ToLowerInvariant();
        var parsed = QueryParser.Parse(query, matchMode, useRegex);
        if (!parsed.HasDateFilter)
            return null;

        var range = FormatResolvedRange(parsed.ModifiedAfterUtc, parsed.ModifiedBeforeUtc);
        if (string.IsNullOrEmpty(range))
            return null;

        return $"dm:{token} = {range}";
    }

    /// <summary>
    /// Formats QueryParser UTC bounds as local calendar dates.
    /// <paramref name="beforeUtc"/> is exclusive.
    /// </summary>
    public static string FormatResolvedRange(DateTime? afterUtc, DateTime? beforeUtc)
    {
        DateTime? startLocal = afterUtc?.ToLocalTime();
        DateTime? endInclusiveLocal = null;
        if (beforeUtc.HasValue)
            endInclusiveLocal = beforeUtc.Value.ToLocalTime().AddTicks(-1);

        if (startLocal is null && endInclusiveLocal is null)
            return string.Empty;

        if (startLocal is not null && endInclusiveLocal is not null)
        {
            var start = startLocal.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var end = endInclusiveLocal.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return start == end ? start : $"{start}..{end}";
        }

        if (startLocal is not null)
            return startLocal.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "..";

        return ".." + endInclusiveLocal!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
