using System.IO;
using InstantFind.Models;
using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class SettingsServiceTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static AppSettings Sample(int maxResults) => new()
    {
        MaxResults = maxResults,
        EnabledDrives = new List<string> { "C:", "Z:" },
        IndexedRoots = new List<string> { @"C:\", @"Z:\" },
        CommonExcludesInitialized = true,
        ExcludedDirectoryNames = new List<string> { "node_modules", ".git", ".svn" }
    };

    [Fact]
    public void Save_is_atomic_and_round_trips()
    {
        var dir = NewDir();
        try
        {
            var svc = new SettingsService(dir);
            svc.Save(Sample(4242));

            var loaded = svc.Load();
            Assert.Equal(4242, loaded.MaxResults);
            Assert.NotNull(loaded.EnabledDrives);
            Assert.Contains("Z:", loaded.EnabledDrives);
            Assert.Contains(@"Z:\", loaded.IndexedRoots);

            var again = Sample(4343);
            svc.Save(again);

            var primary = File.ReadAllText(svc.SettingsPath);
            var backupPath = svc.SettingsPath + ".bak";
            Assert.True(File.Exists(backupPath));
            var backup = File.ReadAllText(backupPath);
            Assert.Contains("4343", primary);
            Assert.Contains("4242", backup);
            Assert.False(File.Exists(svc.SettingsPath + ".tmp"));

            var roundTrip = svc.Load();
            Assert.Equal(4343, roundTrip.MaxResults);
            Assert.NotNull(roundTrip.EnabledDrives);
            Assert.Contains("Z:", roundTrip.EnabledDrives);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Load_keeps_a_drive_that_is_not_present()
    {
        var dir = NewDir();
        try
        {
            var svc = new SettingsService(dir);
            svc.Save(Sample(4242));

            var loaded = svc.Load();
            Assert.NotNull(loaded.EnabledDrives);
            Assert.Contains(loaded.EnabledDrives, d => d.Equals("Z:", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(loaded.IndexedRoots, r => r.StartsWith("Z:", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(loaded.EnabledDrives, d => d.Equals("C:", StringComparison.OrdinalIgnoreCase));

            var onDisk = File.ReadAllText(svc.SettingsPath);
            Assert.Contains("Z:", onDisk);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Corrupt_settings_are_not_reset_or_overwritten()
    {
        var dir = NewDir();
        try
        {
            var svc = new SettingsService(dir);
            svc.Save(Sample(4242));
            svc.Save(Sample(4343));

            var corrupt = "{ this is not json";
            File.WriteAllText(svc.SettingsPath, corrupt);
            var bytes = File.ReadAllBytes(svc.SettingsPath);

            var fromBackup = svc.Load();
            Assert.Equal(4242, fromBackup.MaxResults);
            Assert.Equal(bytes, File.ReadAllBytes(svc.SettingsPath));
            Assert.Contains("not resetting", File.ReadAllText(ErrorLog.LogPath), StringComparison.OrdinalIgnoreCase);

            File.Delete(svc.SettingsPath + ".bak");
            var stillBad = "{ still not json";
            File.WriteAllText(svc.SettingsPath, stillBad);
            var badBytes = File.ReadAllBytes(svc.SettingsPath);

            var inMemory = svc.Load();
            Assert.Equal(10000, inMemory.MaxResults);
            Assert.Equal(badBytes, File.ReadAllBytes(svc.SettingsPath));
            Assert.DoesNotContain("10000", File.ReadAllText(svc.SettingsPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
