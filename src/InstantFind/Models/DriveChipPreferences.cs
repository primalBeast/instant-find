namespace InstantFind.Models;

/// <summary>
/// Drive-chip letters vs saved enable preference. Availability (a letter missing
/// after sleep, or temporarily unreadable) must not rewrite <c>EnabledDrives</c>.
/// </summary>
public static class DriveChipPreferences
{
    /// <summary>
    /// Letters to show as chips: union of indexed-root letters and saved enabled letters.
    /// Does not consult live drive availability.
    /// </summary>
    public static List<string> ChipLetters(
        IEnumerable<string>? indexedRootLetters,
        IEnumerable<string>? savedEnabledDrives)
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        AddLetters(set, indexedRootLetters);
        AddLetters(set, savedEnabledDrives);
        return set.ToList();
    }

    /// <summary>
    /// Saved preference, normalized. Null saved list means "enable every chip letter"
    /// (legacy / first-run). Empty saved list means the user turned every drive off.
    /// </summary>
    public static List<string> SavedEnabledOrDefault(
        IReadOnlyList<string>? savedEnabledDrives,
        IReadOnlyList<string> chipLetters)
    {
        if (savedEnabledDrives is null)
            return chipLetters.ToList();
        return Normalize(savedEnabledDrives);
    }

    public static bool IsEnabled(string letter, IReadOnlyList<string> savedEnabled)
    {
        var normalized = NormalizeLetter(letter);
        if (normalized is null) return false;
        return savedEnabled.Any(d => d.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// After chips are built, keep the saved list as-is. Never replace it with
    /// "whichever chips happened to be created from currently available drives".
    /// </summary>
    public static List<string> PreserveSavedEnabled(IReadOnlyList<string>? savedEnabledDrives)
        => savedEnabledDrives is null ? new List<string>() : Normalize(savedEnabledDrives);

    public static List<string> Normalize(IEnumerable<string>? letters)
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        AddLetters(set, letters);
        return set.ToList();
    }

    public static string? NormalizeLetter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim().TrimEnd('\\', '/');
        if (t.Length >= 2 && t[1] == ':' && char.IsLetter(t[0]))
            return char.ToUpperInvariant(t[0]) + ":";
        if (t.Length == 1 && char.IsLetter(t[0]))
            return char.ToUpperInvariant(t[0]) + ":";
        return null;
    }

    private static void AddLetters(SortedSet<string> set, IEnumerable<string>? letters)
    {
        if (letters is null) return;
        foreach (var raw in letters)
        {
            var n = NormalizeLetter(raw);
            if (n is not null)
                set.Add(n);
        }
    }
}
