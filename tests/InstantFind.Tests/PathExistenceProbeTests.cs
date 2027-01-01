using System.IO;
using InstantFind.Models;
using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class PathExistenceProbeTests
{
    private sealed class StubProbe : PathExistenceProbe
    {
        public PathProbeResult Next { get; set; } = PathProbeResult.Unknown;
        public bool RootReady { get; set; } = true;
        public bool ParentReachable { get; set; } = true;

        public override bool IsRootReady(string? root) => RootReady;
        public override PathProbeResult Probe(string path) => Next;
        public override bool IsParentReachable(string path) => ParentReachable;
    }

    private static FileEntry Entry(string path) => new()
    {
        Name = Path.GetFileName(path),
        Path = path,
        Directory = Path.GetDirectoryName(path) ?? "",
        Extension = "txt",
        Size = 1,
        ModifiedUtc = DateTime.UtcNow,
        IsDirectory = false,
        AttributesText = "A"
    };

    [Fact]
    public void Probe_existing_temp_file_is_Exists()
    {
        var path = Path.Combine(Path.GetTempPath(), "if-probe-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(path, "x");
            Assert.Equal(PathProbeResult.Exists, PathExistenceProbe.Default.Probe(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Probe_missing_file_under_reachable_parent_is_Missing()
    {
        var path = Path.Combine(Path.GetTempPath(), "if-probe-missing-" + Guid.NewGuid().ToString("N") + ".txt");
        Assert.Equal(PathProbeResult.Missing, PathExistenceProbe.Default.Probe(path));
    }

    [Fact]
    public void Unknown_probe_keeps_prune_rows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-unknown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        var probe = new StubProbe { Next = PathProbeResult.Unknown, RootReady = true, ParentReachable = true };
        try
        {
            using var db = new IndexDatabase(dbPath, probe);
            db.Open();
            var indexed = Path.Combine(dir, "keep.txt");
            db.UpsertBatch(new[] { Entry(indexed) });
            Assert.Equal(1, db.Count());

            var deleted = db.PruneMissing(dir);
            Assert.Equal(0, deleted);
            Assert.Equal(1, db.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Mass_delete_guard_aborts_when_more_than_quarter_look_missing()
    {
        Assert.True(IndexSwapGuard.IsMassDelete(probed: 100, missing: 26));
        Assert.False(IndexSwapGuard.IsMassDelete(probed: 100, missing: 25));
        Assert.False(IndexSwapGuard.IsMassDelete(probed: 0, missing: 0));
        Assert.False(IndexSwapGuard.IsMassDelete(probed: 19, missing: 19));
        Assert.True(IndexSwapGuard.IsMassDelete(probed: 20, missing: 6));

        var dir = Path.Combine(Path.GetTempPath(), "if-mass-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            var entries = new List<FileEntry>();
            for (int i = 0; i < 24; i++)
            {
                var p = Path.Combine(dir, $"gone-{i}.txt");
                entries.Add(Entry(p));
            }
            db.UpsertBatch(entries);
            Assert.Equal(24, db.Count());

            // None of the files exist; parent is reachable → all Missing → >25% of >=20 rows → abort, keep rows.
            var deleted = db.PruneMissing(dir);
            Assert.Equal(0, deleted);
            Assert.Equal(24, db.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PruneMissing_null_root_does_not_walk_the_index()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-nullroot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            db.UpsertBatch(new[] { Entry(Path.Combine(dir, "a.txt")) });
            Assert.Equal(0, db.PruneMissing(null));
            Assert.Equal(1, db.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PruneMissingPaths_is_read_only()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-readonly-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        var missing = Path.Combine(dir, "gone.txt");
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            db.UpsertBatch(new[] { Entry(missing) });
            Assert.Equal(1, db.Count());

            var reported = db.PruneMissingPaths(new[] { missing });
            Assert.Contains(missing, reported);
            Assert.Equal(1, db.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
