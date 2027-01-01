using System.IO;
using Xunit;
using InstantFind.Models;
using InstantFind.Services;

namespace InstantFind.Tests;

public class ExcludePathsTests
{
    [Fact]
    public void NormalizePrefix_adds_trailing_separator()
    {
        var p = ExcludePaths.NormalizePrefix(@"C:\Windows");
        Assert.EndsWith("\\", p);
        Assert.StartsWith(@"C:\Windows", p, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsUnderAny_matches_child_not_sibling()
    {
        var prefixes = new[] { ExcludePaths.NormalizePrefix(@"C:\Windows") };
        Assert.True(ExcludePaths.IsUnderAny(@"C:\Windows\System32\cmd.exe", prefixes));
        Assert.True(ExcludePaths.IsUnderAny(@"C:\Windows", prefixes));
        Assert.False(ExcludePaths.IsUnderAny(@"C:\WindowsOld\x", prefixes));
        Assert.False(ExcludePaths.IsUnderAny(@"C:\Users\bradley", prefixes));
    }

    [Fact]
    public void ResolveActivePrefixes_includes_checked_common_and_custom()
    {
        var settings = new AppSettings
        {
            CheckedCommonExcludeIds = new List<string> { "windows" },
            CustomExcludePaths = new List<string> { @"D:\Scratch\Cache" },
            CommonExcludesInitialized = true
        };
        var prefixes = ExcludePaths.ResolveActivePrefixes(settings);
        Assert.Contains(prefixes, p => p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(prefixes, p => p.StartsWith(@"D:\Scratch\Cache", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DefaultCheckedIds_includes_windows()
    {
        Assert.Contains("windows", ExcludePaths.DefaultCheckedIds());
    }


    [Fact]
    public void StripPathPrefixControlledNames_removes_Windows_and_recycle()
    {
        var names = new List<string> { "Windows", "node_modules", "$Recycle.Bin", ".git", "System Volume Information" };
        ExcludePaths.StripPathPrefixControlledNames(names);
        Assert.DoesNotContain("Windows", names, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("$Recycle.Bin", names, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("System Volume Information", names, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("node_modules", names);
        Assert.Contains(".git", names);
    }

    [Fact]
    public void ResolveActivePrefixes_windows_unchecked_does_not_exclude_hosts_path()
    {
        var settings = new AppSettings
        {
            CheckedCommonExcludeIds = new List<string>(), // windows unchecked
            CommonExcludesInitialized = true,
            ExcludedDirectoryNames = new List<string> { "Windows", "node_modules" } // legacy bare name
        };
        ExcludePaths.StripPathPrefixControlledNames(settings.ExcludedDirectoryNames);
        var prefixes = ExcludePaths.ResolveActivePrefixes(settings);
        Assert.DoesNotContain(prefixes, p => p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
        Assert.False(ExcludePaths.IsUnderAny(@"C:\Windows\System32\drivers\etc\hosts", prefixes));
        Assert.DoesNotContain("Windows", settings.ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveActivePrefixes_windows_checked_excludes_hosts_path()
    {
        var settings = new AppSettings
        {
            CheckedCommonExcludeIds = new List<string> { "windows" },
            CommonExcludesInitialized = true
        };
        var prefixes = ExcludePaths.ResolveActivePrefixes(settings);
        Assert.True(ExcludePaths.IsUnderAny(@"C:\Windows\System32\drivers\etc\hosts", prefixes));
    }

    [Fact]
    public void Default_ExcludedDirectoryNames_must_not_include_Windows()
    {
        var settings = new AppSettings();
        Assert.DoesNotContain("Windows", settings.ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("$Recycle.Bin", settings.ExcludedDirectoryNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("node_modules", settings.ExcludedDirectoryNames);
    }

    [Theory]
    [InlineData(@"C:\repo\src\Program.cs", false)]
    [InlineData(@"C:\repo\node_modules", true)]
    [InlineData(@"C:\repo\node_modules\pkg\index.js", true)]
    [InlineData(@"C:\repo\.git\HEAD", true)]
    [InlineData(@"C:\repo\.svn\pristine", true)]
    [InlineData(@"C:\repo\Node_Modules\a.js", true)]
    [InlineData(@"D:\Windows\notepad.exe", false)]
    public void IsExcludedByCrawlRules_matches_full_crawl_directory_skips(string path, bool excluded)
    {
        var names = new[] { "node_modules", ".git", ".svn", "Windows" };
        IReadOnlyList<string> prefixes = Array.Empty<string>();
        Assert.Equal(excluded, ExcludePaths.IsExcludedByCrawlRules(path, names, prefixes));
    }

    [Fact]
    public void Live_child_of_a_crawl_skipped_directory_is_excluded()
    {
        var names = new[] { "node_modules", ".git", ".svn" };
        IReadOnlyList<string> prefixes = Array.Empty<string>();
        const string skippedDir = @"C:\repo\node_modules";
        Assert.True(ExcludePaths.IsExcludedByCrawlRules(skippedDir, names, prefixes));
        Assert.True(ExcludePaths.IsExcludedByCrawlRules(skippedDir + @"\pkg\index.js", names, prefixes));
        Assert.False(ExcludePaths.IsExcludedByCrawlRules(@"C:\repo\src\Program.cs", names, prefixes));
    }

    [Fact]
    public void Exclude_prefix_parity_uses_the_same_predicate()
    {
        var root = Path.Combine(Path.GetTempPath(), "if-ex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        try
        {
            var prefixes = new[] { ExcludePaths.NormalizePrefix(root) };
            var inside = Path.Combine(root, "a", "b.txt");
            var outside = Path.Combine(Path.GetTempPath(), "if-ex-out-" + Guid.NewGuid().ToString("N"), "b.txt");
            Assert.Equal(
                ExcludePaths.IsUnderAny(inside, prefixes),
                ExcludePaths.IsExcludedByCrawlRules(inside, null, prefixes));
            Assert.True(ExcludePaths.IsExcludedByCrawlRules(inside, null, prefixes));
            Assert.False(ExcludePaths.IsExcludedByCrawlRules(outside, null, prefixes));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
