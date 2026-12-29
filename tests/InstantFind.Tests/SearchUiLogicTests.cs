using InstantFind.Models;
using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class SearchUiLogicTests
{
    [Fact]
    public void Guard_rejects_stale_generation()
    {
        var options = SampleOptions();
        Assert.False(SearchRequestGuard.ShouldApply(
            requestGeneration: 3,
            currentGeneration: 4,
            capturedQuery: "report",
            currentQuery: "report",
            capturedOptions: options,
            currentOptions: options));
        Assert.True(SearchRequestGuard.IsCurrentGeneration(4, 4));
        Assert.False(SearchRequestGuard.IsCurrentGeneration(3, 4));
    }

    [Fact]
    public void Guard_rejects_query_or_options_mismatch()
    {
        var captured = SampleOptions();
        var live = SampleOptions();
        Assert.True(SearchRequestGuard.ShouldApply(2, 2, "report", "report", captured, live));

        Assert.False(SearchRequestGuard.ShouldApply(2, 2, "report", "reports", captured, live));

        live = SampleOptions(matchCase: true);
        Assert.False(SearchRequestGuard.ShouldApply(2, 2, "report", "report", captured, live));

        live = SampleOptions(drives: new[] { @"D:\" });
        Assert.False(SearchRequestGuard.ShouldApply(2, 2, "report", "report", captured, live));
    }

    [Fact]
    public void Drive_preference_is_not_overwritten_by_available_subset()
    {
        var saved = new[] { "C:", "D:" };
        var indexed = new[] { "C:", "D:" };
        // D: missing from a hypothetical "currently available" list must not drop saved D:.
        var chips = DriveChipPreferences.ChipLetters(indexed, saved);
        Assert.Equal(new[] { "C:", "D:" }, chips);

        var preserved = DriveChipPreferences.PreserveSavedEnabled(saved);
        Assert.Equal(new[] { "C:", "D:" }, preserved);

        var enabled = DriveChipPreferences.SavedEnabledOrDefault(saved, chips);
        Assert.True(DriveChipPreferences.IsEnabled("D:", enabled));
        Assert.True(DriveChipPreferences.IsEnabled("C:", enabled));
    }

    [Fact]
    public void Drive_chips_include_saved_letter_missing_from_indexed_roots()
    {
        var chips = DriveChipPreferences.ChipLetters(new[] { "C:" }, new[] { "C:", "E:" });
        Assert.Contains("E:", chips);
        Assert.Contains("C:", chips);
        var preserved = DriveChipPreferences.PreserveSavedEnabled(new[] { "C:", "E:" });
        Assert.Contains("E:", preserved);
    }

    [Fact]
    public void Empty_saved_enabled_means_no_drives_selected()
    {
        var chips = DriveChipPreferences.ChipLetters(new[] { "C:", "D:" }, Array.Empty<string>());
        var enabled = DriveChipPreferences.SavedEnabledOrDefault(Array.Empty<string>(), chips);
        Assert.Empty(enabled);
        Assert.False(DriveChipPreferences.IsEnabled("C:", enabled));
        Assert.Equal(SearchStatusFormatter.NoDrivesSelected,
            SearchStatusFormatter.ForResults(0, 10000, invalidRegex: false, noDrivesSelected: true, query: "foo"));
    }

    [Fact]
    public void Pending_flag_clears_only_when_refresh_starts()
    {
        var gate = new SilentRefreshGate();
        Assert.True(gate.TryBegin());
        Assert.True(gate.InFlight);
        Assert.False(gate.Pending);

        Assert.False(gate.TryBegin());
        Assert.True(gate.Pending);

        gate.Defer();
        Assert.True(gate.Pending);

        Assert.True(gate.EndAndHasPending());
        Assert.False(gate.InFlight);
        // Completing does not clear pending — only the next start does.
        Assert.True(gate.Pending);

        Assert.True(gate.TryBegin());
        Assert.True(gate.InFlight);
        Assert.False(gate.Pending);
        Assert.False(gate.EndAndHasPending());
    }

    [Fact]
    public void Only_one_silent_refresh_in_flight()
    {
        var gate = new SilentRefreshGate();
        Assert.True(gate.TryBegin());
        Assert.False(gate.TryBegin());
        Assert.False(gate.TryBegin());
        Assert.True(gate.InFlight);
        Assert.True(gate.Pending);
        gate.EndAndHasPending();
        Assert.False(gate.InFlight);
    }

    [Fact]
    public void Status_copy_uses_locked_result_strings()
    {
        Assert.Equal("Searching…", SearchStatusFormatter.Searching);
        Assert.Equal("1 result", SearchStatusFormatter.ResultCount(1));
        Assert.Equal("2 results", SearchStatusFormatter.ResultCount(2));
        Assert.Equal("No matches", SearchStatusFormatter.ForResults(0, 10000, false, false, "report"));
        Assert.DoesNotContain("result(s)", SearchStatusFormatter.ResultCount(3));
    }

    [Theory]
    [InlineData("dm:today")]
    [InlineData("report dm:yesterday")]
    [InlineData("dm:thisweek")]
    [InlineData("dm:thismonth")]
    [InlineData("notes dm:thisyear")]
    public void Zero_results_with_relative_dm_includes_resolved_range(string query)
    {
        var status = SearchStatusFormatter.ForResults(0, 10000, false, false, query);
        Assert.StartsWith("No matches · dm:", status);

        var parsed = QueryParser.Parse(query);
        var range = SearchStatusFormatter.FormatResolvedRange(parsed.ModifiedAfterUtc, parsed.ModifiedBeforeUtc);
        Assert.Contains(range, status);
        Assert.True(parsed.HasDateFilter);
    }

    [Fact]
    public void Explicit_dm_date_does_not_add_relative_hint()
    {
        var status = SearchStatusFormatter.ForResults(0, 10000, false, false, "dm:2024-01-01");
        Assert.Equal("No matches", status);
        Assert.Null(SearchStatusFormatter.TryRelativeDateHint("dm:2024-01-01"));
    }

    private static SearchOptions SampleOptions(bool matchCase = false, string[]? drives = null)
        => new()
        {
            MatchMode = MatchMode.And,
            MatchCase = matchCase,
            WholeWord = false,
            UseRegex = false,
            EnabledDrivePrefixes = drives ?? new[] { @"C:\" },
            ExcludePathPrefixes = Array.Empty<string>()
        };
}
