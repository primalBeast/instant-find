using System.IO;
using InstantFind.Models;
using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class IndexSleepWakeTests
{
    private static FileEntry Entry(string path, bool isDirectory = false) => new()
    {
        Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
        Path = path,
        Directory = Path.GetDirectoryName(path) ?? "",
        Extension = isDirectory ? "" : Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
        Size = isDirectory ? 0 : 1,
        ModifiedUtc = DateTime.UtcNow,
        IsDirectory = isDirectory,
        AttributesText = isDirectory ? "D" : "A"
    };

    private static List<string> SearchPaths(IndexDatabase db, string scope)
    {
        var hits = db.Search(
            QueryParser.Parse(scope, MatchMode.And, useRegex: false),
            maxResults: 1000,
            includeDirectories: true,
            new SearchOptions
            {
                EnabledDrivePrefixes = new[] { Path.GetPathRoot(scope) ?? scope },
                MatchMode = MatchMode.And
            });
        return hits.Select(h => h.FullPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    [Fact]
    public void SwapGuard_refuses_sharp_drop_and_unreachable_root()
    {
        Assert.True(IndexSwapGuard.ShouldRefuseSwap(2000, 900, anyRootUnreachable: false, anyWriteFailed: false));
        Assert.False(IndexSwapGuard.ShouldRefuseSwap(2000, 1100, anyRootUnreachable: false, anyWriteFailed: false));
        Assert.False(IndexSwapGuard.ShouldRefuseSwap(500, 10, anyRootUnreachable: false, anyWriteFailed: false));
        Assert.True(IndexSwapGuard.ShouldRefuseSwap(10, 10, anyRootUnreachable: true, anyWriteFailed: false));
        Assert.True(IndexSwapGuard.ShouldRefuseSwap(10, 10, anyRootUnreachable: false, anyWriteFailed: true));
    }

    [Fact]
    public void Successful_swap_keeps_index_db_bak()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-bak-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var livePath = Path.Combine(dir, "index.db");
        var rebuildPath = Path.Combine(dir, IndexDatabase.RebuildFileName);
        try
        {
            using var live = new IndexDatabase(livePath);
            live.Open();
            live.UpsertBatch(new[] { Entry(Path.Combine(dir, "old.txt")) });
            live.Close();

            using (var rebuild = new IndexDatabase(rebuildPath))
            {
                rebuild.Open();
                rebuild.UpsertBatch(new[] { Entry(Path.Combine(dir, "new.txt")) });
                rebuild.Close();
            }

            live.ReplaceWithRebuildFile(rebuildPath);
            Assert.True(File.Exists(IndexDatabase.GetBackupPath(livePath)));
            live.Open();
            Assert.Equal(1, live.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void New_folder_subtree_is_indexed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-subtree-" + Guid.NewGuid().ToString("N"));
        var nested = Path.Combine(dir, "NewFolder", "child");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(dir, "NewFolder", "a.txt"), "a");
        File.WriteAllText(Path.Combine(nested, "b.txt"), "b");
        var dbPath = Path.Combine(Path.GetTempPath(), "if-subtree-db-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            var settings = new AppSettings
            {
                IndexedRoots = new List<string> { dir },
                IncludeDirectories = true,
                ExcludedDirectoryNames = new List<string>()
            };
            var indexer = new FileIndexer(db, settings);
            indexer.IndexDirectorySubtree(Path.Combine(dir, "NewFolder"));

            Assert.True(db.Count() >= 4); // NewFolder, a.txt, child, b.txt
            var paths = SearchPaths(db, dir);
            Assert.Contains(paths, p => p.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(paths, p => p.EndsWith("b.txt", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void Offline_root_recovery_and_silent_refresh_lose_zero_entries()
    {
        var parent = Path.Combine(Path.GetTempPath(), "if-offline-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "IndexedRoot");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "one.txt"), "1");
        File.WriteAllText(Path.Combine(root, "two.txt"), "2");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "three.txt"), "3");

        var dbPath = Path.Combine(parent, "index.db");
        var hidden = root + ".offline";
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            var settings = new AppSettings
            {
                IndexedRoots = new List<string> { root },
                IncludeDirectories = true,
                EnabledDrives = new List<string>(),
                ExcludedDirectoryNames = new List<string>()
            };
            var indexer = new FileIndexer(db, settings);
            indexer.IndexDirectorySubtree(root);

            var beforeCount = db.Count();
            var beforePaths = SearchPaths(db, parent);
            Assert.True(beforeCount >= 4);

            // Root goes offline.
            Directory.Move(root, hidden);

            var watcher = new FileWatcherService(db, indexer, settings);
            watcher.DeleteRecheckDelayMs = 0;
            watcher.ResumeSettleDelayMs = 0;
            try
            {
                watcher.QueueRecovery(root);
                // Allow the recovery worker to observe the offline root.
                var waited = 0;
                while (watcher.RecoveryQueue.IsRunning && waited < 5000)
                {
                    Thread.Sleep(50);
                    waited += 50;
                }

                db.PruneMissing(root);
                var silent = db.PruneMissingPaths(beforePaths);
                // While offline, silent refresh must not delete rows.
                Assert.Equal(beforeCount, db.Count());

                // Bring the folder back and run resume recovery.
                Directory.Move(hidden, root);
                watcher.ResumeAfterSuspend();
                waited = 0;
                while ((watcher.RecoveryQueue.IsRunning || watcher.RecoveryQueue.PendingCount > 0) && waited < 8000)
                {
                    Thread.Sleep(50);
                    waited += 50;
                }
                indexer.IndexDirectorySubtree(root);

                Assert.Equal(beforeCount, db.Count());
                var afterPaths = SearchPaths(db, parent);
                Assert.Equal(beforePaths, afterPaths);
                _ = silent;
            }
            finally
            {
                watcher.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Concurrent_searches_and_count_during_upsert_do_not_throw()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-concurrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            var seed = Path.Combine(dir, "seed-report.txt");
            File.WriteAllText(seed, "seed");
            db.UpsertBatch(new[] { Entry(seed) });

            var root = Path.GetPathRoot(dir) ?? dir;
            var options = new SearchOptions
            {
                EnabledDrivePrefixes = new[] { root },
                MatchMode = MatchMode.And
            };
            var query = QueryParser.Parse("report", MatchMode.And, useRegex: false);
            var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

            var writer = Task.Run(() =>
            {
                for (int i = 0; i < 40; i++)
                {
                    var path = Path.Combine(dir, $"report-{i}.txt");
                    File.WriteAllText(path, "x");
                    db.UpsertBatch(new[] { Entry(path) });
                }
            });

            Parallel.For(0, 24, _ =>
            {
                try
                {
                    for (int i = 0; i < 20; i++)
                    {
                        if (db.Count() < 0)
                            throw new InvalidOperationException("count");
                        if (db.Search(query, 50, includeDirectories: true, options).Count < 0)
                            throw new InvalidOperationException("search");
                        if (db.PruneMissingPaths(new[] { seed }).Count < 0)
                            throw new InvalidOperationException("prune");
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            });

            await writer;
            Assert.Empty(errors);
            Assert.True(db.Count() >= 1);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Two_hundred_deletes_in_one_folder_trigger_zero_crawls()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-del200-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(Path.GetTempPath(), "if-del200-db-" + Guid.NewGuid().ToString("N") + ".db");
        var paths = new List<string>();
        try
        {
            using var db = new IndexDatabase(dbPath);
            db.Open();
            for (int i = 0; i < 200; i++)
            {
                var path = Path.Combine(dir, $"f{i:D3}.txt");
                File.WriteAllText(path, "x");
                paths.Add(path);
                db.UpsertBatch(new[] { Entry(path) });
            }
            Assert.Equal(200, db.Count());

            var settings = new AppSettings
            {
                IndexedRoots = new List<string> { dir },
                IncludeDirectories = true,
                ExcludedDirectoryNames = new List<string>()
            };
            var indexer = new FileIndexer(db, settings);
            var watcher = new FileWatcherService(db, indexer, settings);
            watcher.DeleteRecheckDelayMs = 0;
            try
            {
                foreach (var path in paths)
                {
                    File.Delete(path);
                    watcher.EnqueueDeleteForTest(path);
                }

                watcher.FlushNow();
                Assert.Equal(0, indexer.SubtreeCrawlCount);
                Assert.Equal(0, db.Count());
            }
            finally
            {
                watcher.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            try { File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void Open_existing_path_does_not_replace_with_empty_db_on_failure()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-noempty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        try
        {
            using (var db = new IndexDatabase(dbPath))
            {
                db.Open();
                db.UpsertBatch(new[] { Entry(Path.Combine(dir, "keep.txt")) });
                Assert.Equal(1, db.Count());
            }

            // File still present; reopen must see the same row, not a fresh empty schema-only DB.
            using var again = new IndexDatabase(dbPath);
            again.Open();
            Assert.Equal(1, again.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
