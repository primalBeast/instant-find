using System.Collections.Concurrent;
using System.IO;
using System.Security;
using InstantFind.Models;

namespace InstantFind.Services;

/// <summary>
/// User-mode parallel indexer. Listings use <see cref="System.IO.Enumeration.FileSystemEnumerator{TResult}"/>
/// and take name / attributes / length / mtime from the find buffer only — never open file contents
/// and never hydrate OneDrive placeholders. Skips inaccessible directories and keeps going after
/// a single bad entry. Directory reparse points that are junctions/mount points are skipped to avoid
/// cycles; OneDrive / Cloud Files reparse dirs are entered (metadata only). Network / cloud
/// drive-letter pruning is unchanged (see DriveHelpers).
/// Full rebuilds write to a temporary DB and atomically swap on success so
/// cancel/crash never leaves a tiny partial live index.
/// </summary>
public sealed class FileIndexer
{
    private readonly IndexDatabase _db;
    private readonly AppSettings _settings;
    private readonly PathExistenceProbe _probe;
    private CancellationTokenSource? _cts;
    private CrawlSkipLog _skips = new();
    private int _rebuildWriteFailed;
    private int _rebuildRootUnreachable;
    private int _subtreeCrawlCount;

    /// <summary>How many times <see cref="IndexDirectorySubtree"/> started a crawl.</summary>
    internal int SubtreeCrawlCount => Volatile.Read(ref _subtreeCrawlCount);

    public FileIndexer(IndexDatabase db, AppSettings settings, PathExistenceProbe? probe = null)
    {
        _db = db;
        _settings = settings;
        _probe = probe ?? PathExistenceProbe.Default;
    }

    public bool IsRunning { get; private set; }

    public async Task RunFullIndexAsync(IProgress<IndexProgress>? progress, CancellationToken externalToken = default)
    {
        // Prevent concurrent rebuilds — ignore a second Rebuild while one is running
        if (IsRunning)
        {
            ErrorLog.AppendNote("RebuildIgnored", "Rebuild requested while indexing already running.");
            return;
        }

        _cts?.Cancel();
        try { _cts?.Dispose(); } catch { /* prior CTS may already be disposed */ }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        var ct = _cts.Token;
        IsRunning = true;

        try
        {
            await Task.Run(() => IndexCore(progress, ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            progress?.Report(new IndexProgress
            {
                IsComplete = true,
                Error = "Indexing cancelled — previous index kept."
            });
        }
        catch (Exception ex)
        {
            var logHint = $" See {ErrorLog.FileName} next to InstantFind.exe.";
            progress?.Report(new IndexProgress
            {
                IsComplete = true,
                Error = "Index failed: " + ex.Message + logHint
            });
            ErrorLog.AppendFailure(
                "RunFullIndexAsync",
                ex,
                failedPath: _db.LastFailedFilePath ?? _db.DatabasePath,
                liveDbPath: _db.DatabasePath,
                rebuildDbPath: IndexDatabase.GetRebuildPath(_db.DatabasePath));
        }
        finally
        {
            IsRunning = false;
        }
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* ignore */ }
    }

    private void IndexCore(IProgress<IndexProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new IndexProgress { Message = "Preparing rebuild…" });

        var livePath = _db.DatabasePath;
        var rebuildPath = IndexDatabase.GetRebuildPath(livePath);
        _skips = new CrawlSkipLog();

        // Fresh temp DB for this rebuild (discard any leftover)
        IndexDatabase.DiscardStaleRebuildArtifacts(livePath);
        IndexDatabase? rebuildDb = null;
        var swapSucceeded = false;
        Interlocked.Exchange(ref _rebuildWriteFailed, 0);
        Interlocked.Exchange(ref _rebuildRootUnreachable, 0);

        try
        {
            ct.ThrowIfCancellationRequested();

            rebuildDb = new IndexDatabase(rebuildPath);
            rebuildDb.Open();

            progress?.Report(new IndexProgress
            {
                Message = "Scanning… 0 items",
                CurrentPath = string.Empty,
                FilesIndexed = 0
            });

            var totals = new IndexTotals();
            long dirsScanned = 0;
            var exclude = new HashSet<string>(
                _settings.ExcludedDirectoryNames ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);
            // Path-prefix common excludes (Filter checkboxes) own these names — never basename-skip them.
            foreach (var n in ExcludePaths.PathPrefixControlledNames)
                exclude.Remove(n);
            var excludePrefixes = ExcludePaths.ResolveActivePrefixes(_settings);
            var configuredRoots = _settings.IndexedRoots
                .Where(r => !DriveHelpers.IsRemoteRoot(r))
                .Where(r => DriveHelpers.IsRootEnabled(r, _settings.EnabledDrives ?? new List<string>()))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var configured in configuredRoots)
            {
                if (!_probe.IsRootReady(configured) && _probe.Probe(configured) != PathProbeResult.Exists)
                {
                    Interlocked.Exchange(ref _rebuildRootUnreachable, 1);
                    ErrorLog.AppendNote("RebuildRootUnreachable", "Indexed root was not ready at crawl start.", configured);
                }
            }

            var roots = configuredRoots
                .Where(r => _probe.Probe(r) == PathProbeResult.Exists || Directory.Exists(r))
                .ToList();

            var pending = new ConcurrentQueue<string>();
            foreach (var root in roots)
                pending.Enqueue(root);

            var workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
            using var done = new CountdownEvent(1);
            var activeWorkers = 0;
            Exception? workerFault = null;

            void Worker()
            {
                var localBatch = new List<FileEntry>(256);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        if (!pending.TryDequeue(out var dir))
                        {
                            if (Volatile.Read(ref activeWorkers) == 0 && pending.IsEmpty)
                                break;
                            Thread.Sleep(5);
                            continue;
                        }

                        Interlocked.Increment(ref activeWorkers);
                        try
                        {
                            Interlocked.Increment(ref dirsScanned);
                            EnumerateDirectory(dir, exclude, excludePrefixes, pending, localBatch,
                                totals, progress, ct, rebuildDb);

                            if (localBatch.Count >= 200)
                            {
                                SoftUpsertBatch(rebuildDb, localBatch, totals, ct, _skips);
                                localBatch.Clear();
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            localBatch.Clear();
                            break;
                        }
                        catch (Exception ex) when (IsSkippableContentException(ex))
                        {
                            // Locked / inaccessible content must not fail the whole rebuild
                            var n = Interlocked.Increment(ref totals.SkippedLocked);
                            localBatch.Clear();
                            // Log first few sharing violations with path so Bradley can paste the log
                            if (n <= 25 && IndexDatabase.IsSharingViolation(ex))
                            {
                                ErrorLog.AppendNote(
                                    "ContentSharingViolation",
                                    ex.Message,
                                    path: dir,
                                    skippedLocked: n);
                            }
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref workerFault, ex, null);
                            break;
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeWorkers);
                        }
                    }

                    if (localBatch.Count > 0 && !ct.IsCancellationRequested)
                    {
                        try { SoftUpsertBatch(rebuildDb, localBatch, totals, ct, _skips); }
                        catch (OperationCanceledException) { /* discard partial batch */ }
                    }
                }
                finally
                {
                    try { done.Signal(); }
                    catch (ObjectDisposedException) { }
                }
            }

            for (int w = 0; w < workers; w++)
            {
                done.AddCount();
                ThreadPool.QueueUserWorkItem(_ => Worker());
            }

            done.Signal(); // remove initial count

            // Cooperative wait: on cancel, wait briefly for workers without crashing
            try
            {
                done.Wait(ct);
            }
            catch (OperationCanceledException)
            {
                done.Wait(TimeSpan.FromSeconds(15));
                throw;
            }

            if (workerFault is not null)
                throw workerFault;

            ct.ThrowIfCancellationRequested();

            // Flush complete — atomically swap rebuild → live
            var finalCount = Interlocked.Read(ref totals.FilesIndexed);
            var finalSkipped = Interlocked.Read(ref totals.SkippedLocked);
            var finalFolders = _skips.Folders;
            _skips.WriteSummary(livePath);

            progress?.Report(new IndexProgress
            {
                Message = "Finalizing index…",
                FilesIndexed = finalCount,
                SkippedLocked = finalSkipped,
                SkippedFolders = finalFolders
            });
            long rebuildCount = 0;
            try { rebuildCount = rebuildDb.Count(); } catch { rebuildCount = finalCount; }

            rebuildDb.Close();
            rebuildDb.Dispose();
            rebuildDb = null;

            if (finalSkipped > 0)
            {
                ErrorLog.AppendNote(
                    "SoftSkipSummary",
                    $"Rebuild soft-skipped {finalSkipped} locked/inaccessible content entries.",
                    path: livePath,
                    skippedLocked: finalSkipped);
            }

            long oldCount = 0;
            try { oldCount = _db.Count(); } catch { }
            var refuse = IndexSwapGuard.ShouldRefuseSwap(
                oldCount,
                rebuildCount,
                Volatile.Read(ref _rebuildRootUnreachable) != 0,
                Volatile.Read(ref _rebuildWriteFailed) != 0);
            if (refuse)
            {
                var reason = IndexSwapGuard.RefuseReason(
                    oldCount,
                    rebuildCount,
                    Volatile.Read(ref _rebuildRootUnreachable) != 0,
                    Volatile.Read(ref _rebuildWriteFailed) != 0);
                ErrorLog.AppendNote("IndexDbSwapRefused", reason, livePath);
                IndexDatabase.DiscardStaleRebuildArtifacts(livePath);
                progress?.Report(new IndexProgress
                {
                    FilesIndexed = finalCount,
                    DirectoriesScanned = Interlocked.Read(ref dirsScanned),
                    SkippedLocked = finalSkipped,
                    SkippedFolders = finalFolders,
                    IsComplete = true,
                    Error = reason + $" Details in {ErrorLog.FileName} next to InstantFind.exe."
                });
                return;
            }

            // pause watchers (MainViewModel) → close live DB → swap (+ WAL/SHM) → reopen → resume
            _db.Close();
            if (_db.IsOpen)
                throw new InvalidOperationException("Live index DB still open after Close(); refusing swap.");

            try
            {
                try
                {
                    // ReplaceWithRebuildFile also Close()s defensively, clears pools, retries 20×100ms
                    _db.ReplaceWithRebuildFile(rebuildPath);
                    swapSucceeded = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keep previous live index — do not hard-fail with a cryptic bare message
                    ErrorLog.AppendFailure(
                        "IndexDbSwap",
                        ex,
                        failedPath: _db.LastFailedFilePath ?? livePath,
                        liveDbPath: livePath,
                        rebuildDbPath: rebuildPath,
                        skippedLocked: finalSkipped,
                        extra: "Swap failed after retries; previous live index kept.");
                    // Discard rebuild artifacts; live file untouched
                    IndexDatabase.DiscardStaleRebuildArtifacts(livePath);
                    progress?.Report(new IndexProgress
                    {
                        FilesIndexed = finalCount,
                        DirectoriesScanned = Interlocked.Read(ref dirsScanned),
                        SkippedLocked = finalSkipped,
                        SkippedFolders = finalFolders,
                        IsComplete = true,
                        Error = "Index swap failed (database locked / in use). Previous index kept. "
                                + $"Details in {ErrorLog.FileName} next to InstantFind.exe."
                    });
                    return;
                }
            }
            finally
            {
                // Always reopen live DB so search/watchers keep working
                try { _db.Open(); }
                catch (Exception openEx)
                {
                    ErrorLog.AppendFailure(
                        "IndexDbReopen",
                        openEx,
                        failedPath: livePath,
                        liveDbPath: livePath,
                        rebuildDbPath: rebuildPath);
                    try { _db.Open(); } catch { }
                }
            }

            progress?.Report(new IndexProgress
            {
                FilesIndexed = finalCount,
                DirectoriesScanned = Interlocked.Read(ref dirsScanned),
                SkippedLocked = finalSkipped,
                SkippedFolders = finalFolders,
                IsComplete = true
            });
        }
        catch (OperationCanceledException)
        {
            _skips.WriteSummary(livePath);
            CleanupFailedRebuild(rebuildDb, livePath, swapSucceeded);
            throw;
        }
        catch (Exception ex)
        {
            _skips.WriteSummary(livePath);
            CleanupFailedRebuild(rebuildDb, livePath, swapSucceeded);
            ErrorLog.AppendFailure(
                "IndexCore",
                ex,
                failedPath: _db.LastFailedFilePath ?? livePath,
                liveDbPath: livePath,
                rebuildDbPath: rebuildPath,
                skippedLocked: 0);
            // Ensure live DB is open for continued use
            try
            {
                if (!swapSucceeded)
                    _db.Open();
            }
            catch { }
            throw;
        }
    }

    private static void CleanupFailedRebuild(IndexDatabase? rebuildDb, string livePath, bool swapSucceeded)
    {
        if (swapSucceeded) return;
        try { rebuildDb?.Close(); } catch { }
        try { rebuildDb?.Dispose(); } catch { }
        IndexDatabase.DiscardStaleRebuildArtifacts(livePath);
    }

    /// <summary>
    /// Sharing-violation / access-denied / missing content — skip and continue crawl.
    /// </summary>
    public static bool IsSkippableContentException(Exception ex) =>
        ex is UnauthorizedAccessException
            or SecurityException
            or IOException
            or DirectoryNotFoundException
            or FileNotFoundException
            or PathTooLongException;

    private void SoftUpsertBatch(
        IndexDatabase targetDb,
        List<FileEntry> batch,
        IndexTotals totals,
        CancellationToken ct,
        CrawlSkipLog skips)
    {
        if (batch.Count == 0) return;
        try
        {
            targetDb.UpsertBatch(batch, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsSkippableContentException(ex) || ex is Microsoft.Data.Sqlite.SqliteException)
        {
            if (ex is Microsoft.Data.Sqlite.SqliteException)
                Interlocked.Exchange(ref _rebuildWriteFailed, 1);
            // One bad row must not drop the rest of the batch. Fatal errors (anything other than
            // a content/SQLite failure) still propagate so a broken DB is not swapped in empty.
            skips.Record(
                batch[0].Path,
                "upsert-batch",
                ex,
                detail: $"count={batch.Count}");
            foreach (var entry in batch)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    targetDb.UpsertBatch(new[] { entry }, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception rowEx) when (IsSkippableContentException(rowEx) || rowEx is Microsoft.Data.Sqlite.SqliteException)
                {
                    if (rowEx is Microsoft.Data.Sqlite.SqliteException)
                        Interlocked.Exchange(ref _rebuildWriteFailed, 1);
                    Interlocked.Increment(ref totals.SkippedLocked);
                    skips.Record(entry.Path, "upsert-row", rowEx);
                }
            }
        }
    }

    private void EnumerateDirectory(
        string dir,
        HashSet<string> exclude,
        IReadOnlyList<string> excludePrefixes,
        ConcurrentQueue<string> pending,
        List<FileEntry> localBatch,
        IndexTotals totals,
        IProgress<IndexProgress>? progress,
        CancellationToken ct,
        IndexDatabase targetDb)
    {
        if (ExcludePaths.IsUnderAny(dir, excludePrefixes))
            return;

        CrawlListingEnumerator enumerator;
        try
        {
            enumerator = new CrawlListingEnumerator(dir, _skips);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref totals.SkippedLocked);
            _skips.Record(dir, "directory-open", ex, folder: true);
            if (_settings.IndexedRoots.Any(r =>
                    string.Equals(
                        r.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase)))
            {
                Interlocked.Exchange(ref _rebuildRootUnreachable, 1);
            }
            return;
        }

        using (enumerator)
        {
            CrawlListing.Consume(
                enumerator,
                dir,
                _settings.IncludeDirectories,
                exclude,
                excludePrefixes,
                pending,
                localBatch,
                _skips,
                ref totals.SkippedLocked,
                ct,
                onIndexed: () => Report(totals, dir, progress),
                flush: () =>
                {
                    SoftUpsertBatch(targetDb, localBatch, totals, ct, _skips);
                    localBatch.Clear();
                });
        }
    }

    private static void Report(IndexTotals totals, string dir, IProgress<IndexProgress>? progress)
    {
        var count = Interlocked.Increment(ref totals.FilesIndexed);
        if (count == 1 || count % 500 == 0)
        {
            progress?.Report(new IndexProgress
            {
                CurrentPath = dir,
                FilesIndexed = count,
                SkippedLocked = Interlocked.Read(ref totals.SkippedLocked),
                IsComplete = false
            });
        }
    }

    private sealed class IndexTotals
    {
        public long FilesIndexed;
        public long SkippedLocked;
    }

    public static FileEntry? TryCreateEntry(string fullPath, string name, bool isDirectory)
    {
        try
        {
            DateTime modified;
            long size = 0;
            if (isDirectory)
            {
                if (!Directory.Exists(fullPath))
                    return null;
                modified = Directory.GetLastWriteTimeUtc(fullPath);
            }
            else
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                    return null;
                size = info.Length;
                modified = info.LastWriteTimeUtc;
            }

            var ext = isDirectory ? "" : Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            var directory = Path.GetDirectoryName(fullPath) ?? fullPath;
            string attrsText = string.Empty;
            try
            {
                attrsText = QueryParser.FormatAttributes(File.GetAttributes(fullPath));
            }
            catch { }

            return new FileEntry
            {
                Name = name,
                Path = fullPath,
                Directory = directory,
                Extension = ext,
                Size = size,
                ModifiedUtc = modified,
                IsDirectory = isDirectory,
                AttributesText = attrsText
            };
        }
        catch
        {
            return null;
        }
    }


    /// <summary>
    /// Incrementally crawl <paramref name="prefix"/> into the live index DB.
    /// Soft-skips locked files; respects other active excludes; never ClearAll / swap.
    /// Progress reports count only (no path chatter), throttled to ≤ every 200 ms.
    /// Cancel via <see cref="Cancel"/>.
    /// </summary>
    public void CrawlIntoExisting(string prefix, IProgress<IndexProgress>? progress = null, CancellationToken externalToken = default)
    {
        if (string.IsNullOrWhiteSpace(prefix) || !Directory.Exists(prefix))
            return;

        if (IsRunning)
        {
            ErrorLog.AppendNote("CrawlIgnored", "CrawlIntoExisting requested while indexing already running.");
            return;
        }

        _cts?.Cancel();
        try { _cts?.Dispose(); } catch { /* prior CTS may already be disposed */ }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        var ct = _cts.Token;
        IsRunning = true;
        _skips = new CrawlSkipLog();

        try
        {
            var exclude = new HashSet<string>(
                _settings.ExcludedDirectoryNames ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);
            foreach (var n in ExcludePaths.PathPrefixControlledNames)
                exclude.Remove(n);

            // Active excludes except the prefix we are (re)adding
            var normalizedTarget = ExcludePaths.NormalizePrefix(prefix);
            var excludePrefixes = ExcludePaths.ResolveActivePrefixes(_settings)
                .Where(p => !string.Equals(p, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var pending = new ConcurrentQueue<string>();
            pending.Enqueue(prefix.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var localBatch = new List<FileEntry>(256);
            var totals = new IndexTotals();
            long lastUiTick = 0;
            const long uiMinIntervalMs = 200;

            void ReportCrawlUi(long count, bool force = false)
            {
                if (progress is null) return;
                var now = Environment.TickCount64;
                if (!force && lastUiTick != 0 && now - lastUiTick < uiMinIntervalMs)
                    return;
                lastUiTick = now;
                progress.Report(new IndexProgress
                {
                    FilesIndexed = count,
                    SkippedLocked = Interlocked.Read(ref totals.SkippedLocked),
                    IsComplete = false,
                    Message = $"{count:N0} items indexed - Indexing…"
                });
            }

            // Bridge EnumerateDirectory reports → throttled count-only UI (no path chatter)
            IProgress<IndexProgress>? uiProgress = progress is null
                ? null
                : new Progress<IndexProgress>(p => ReportCrawlUi(p.FilesIndexed));

            ReportCrawlUi(0, force: true);

            while (pending.TryDequeue(out var dir))
            {
                ct.ThrowIfCancellationRequested();
                EnumerateDirectory(
                    dir,
                    exclude,
                    excludePrefixes,
                    pending,
                    localBatch,
                    totals,
                    uiProgress,
                    ct,
                    _db);

                if (localBatch.Count >= 200)
                {
                    SoftUpsertBatch(_db, localBatch, totals, ct, _skips);
                    localBatch.Clear();
                }
            }

            if (localBatch.Count > 0)
                SoftUpsertBatch(_db, localBatch, totals, ct, _skips);

            var finalCount = Interlocked.Read(ref totals.FilesIndexed);
            _skips.WriteSummary(prefix);
            // Final tick so UI sees last count; VM clears "Indexing…" after IsIndexing=false
            progress?.Report(new IndexProgress
            {
                FilesIndexed = finalCount,
                SkippedLocked = Interlocked.Read(ref totals.SkippedLocked),
                SkippedFolders = _skips.Folders,
                IsComplete = true
            });
        }
        catch (OperationCanceledException)
        {
            _skips.WriteSummary(prefix);
            progress?.Report(new IndexProgress
            {
                IsComplete = true,
                Error = "Indexing cancelled."
            });
        }
        finally
        {
            try { _skips.WriteSummary(prefix); } catch { /* logging must not mask the crawl result */ }
            IsRunning = false;
        }
    }

    public void IndexSinglePath(string path)
    {
        try
        {
            if (DriveHelpers.IsRemoteRoot(path))
                return;

            // Watcher no-op under active excludes (post-purge / hide-only)
            var excludes = ExcludePaths.ResolveActivePrefixes(_settings);
            if (ExcludePaths.IsUnderAny(path, excludes))
                return;

            if (Directory.Exists(path))
            {
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var name = Path.GetFileName(trimmed);
                if (string.IsNullOrEmpty(name)) name = path;
                var fe = TryCreateEntry(path, name, isDirectory: true);
                if (fe is not null) _db.UpsertBatch(new[] { fe });
            }
            else if (File.Exists(path))
            {
                var name = Path.GetFileName(path);
                var fe = TryCreateEntry(path, name, isDirectory: false);
                if (fe is not null) _db.UpsertBatch(new[] { fe });
            }
        }
        catch
        {
            // ignore inaccessible / locked
        }
    }

    /// <summary>
    /// Batch upsert for coalesced watcher flush — one UpsertBatch per flush, not per Changed.
    /// </summary>
    public void IndexPathsBatch(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0)
            return;

        try
        {
            var excludes = ExcludePaths.ResolveActivePrefixes(_settings);
            var batch = new List<FileEntry>(paths.Count);
            foreach (var path in paths)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(path))
                        continue;
                    if (DriveHelpers.IsRemoteRoot(path))
                        continue;
                    if (ExcludePaths.IsUnderAny(path, excludes))
                        continue;
                    if (NoisyPathHeuristics.IsNoisy(path))
                        continue;

                    var probed = _probe.Probe(path);
                    if (probed != PathProbeResult.Exists)
                        continue;

                    if (Directory.Exists(path))
                    {
                        IndexDirectorySubtree(path);
                    }
                    else
                    {
                        var name = Path.GetFileName(path);
                        var fe = TryCreateEntry(path, name, isDirectory: false);
                        if (fe is not null) batch.Add(fe);
                    }
                }
                catch
                {
                    // ignore inaccessible / locked per path
                }
            }

            if (batch.Count > 0)
                _db.UpsertBatch(batch);
        }
        catch
        {
            // ignore batch failures
        }
    }

    /// <summary>
    /// Index a directory and its entire subtree with the CrawlListing enumerator (metadata only).
    /// Used for watcher create/rename, overflow recovery, and resume catch-up.
    /// </summary>
    public void IndexDirectorySubtree(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return;
        if (_probe.Probe(prefix) != PathProbeResult.Exists && !Directory.Exists(prefix))
            return;

        Interlocked.Increment(ref _subtreeCrawlCount);

        var exclude = new HashSet<string>(
            _settings.ExcludedDirectoryNames ?? new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        foreach (var n in ExcludePaths.PathPrefixControlledNames)
            exclude.Remove(n);
        var excludePrefixes = ExcludePaths.ResolveActivePrefixes(_settings);
        var trimmed = prefix.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pending = new ConcurrentQueue<string>();
        pending.Enqueue(trimmed);
        var localBatch = new List<FileEntry>(256);
        var totals = new IndexTotals();
        var ct = CancellationToken.None;

        try
        {
            var selfName = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(selfName)) selfName = trimmed;
            var self = TryCreateEntry(trimmed, selfName, isDirectory: true);
            if (self is not null)
                _db.UpsertBatch(new[] { self });

            while (pending.TryDequeue(out var dir))
            {
                EnumerateDirectory(
                    dir,
                    exclude,
                    excludePrefixes,
                    pending,
                    localBatch,
                    totals,
                    progress: null,
                    ct,
                    _db);

                if (localBatch.Count >= 200)
                {
                    SoftUpsertBatch(_db, localBatch, totals, ct, _skips);
                    localBatch.Clear();
                }
            }

            if (localBatch.Count > 0)
                SoftUpsertBatch(_db, localBatch, totals, ct, _skips);
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("IndexDirectorySubtree", ex, failedPath: prefix);
        }
    }
}
