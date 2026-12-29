using System.IO;
using InstantFind.Models;
using Microsoft.Win32;

namespace InstantFind.Services;

/// <summary>
/// Incremental updates via FileSystemWatcher (user-mode). No USN journal.
/// Callbacks only enqueue; a timed flush applies verified deletes + upserts / subtree crawls.
/// </summary>
public sealed class FileWatcherService : IDisposable
{
    private readonly IndexDatabase _db;
    private readonly FileIndexer _indexer;
    private readonly AppSettings _settings;
    private readonly PathExistenceProbe _probe;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _gate = new();
    private readonly object _flushGate = new();
    private readonly WatcherCoalesceBuffer _buffer = new();
    private readonly OverflowRecoveryQueue _recovery = new();
    private readonly List<string> _roots = new();
    private Timer? _flushTimer;
    private int _pruneScheduled;
    private int _paused;
    private int _suspendPaused;
    private int _uiPaused;
    private int _flushBusy;
    private int _powerHooked;
    private int _resumeRunning;

    // Active window: ~1.5s; minimized / not foreground: ~6s (avoid restore catch-up storm).
    private const int ActiveFlushMs = 1500;
    private const int PausedFlushMs = 6000;
    private const int WatcherBufferSize = 64 * 1024;
    internal const int DeleteRecheckMs = 2000;
    internal const int ResumeSettleMs = 3000;
    internal const int RootReadyPollMs = 500;
    internal const int RootReadyTimeoutMs = 30_000;
    internal const int RebuildIdleTimeoutMs = 15_000;

    /// <summary>Test hook: skip the 2s delete recheck delay.</summary>
    internal int DeleteRecheckDelayMs { get; set; } = DeleteRecheckMs;

    /// <summary>Test hook: skip resume settle delay.</summary>
    internal int ResumeSettleDelayMs { get; set; } = ResumeSettleMs;

    /// <summary>
    /// Raised once after a successful flush that applied at least one path op (or prune).
    /// Subscribers should re-run the active search on the UI thread.
    /// </summary>
    public event Action? IndexMutated;

    public FileWatcherService(IndexDatabase db, FileIndexer indexer, AppSettings settings, PathExistenceProbe? probe = null)
    {
        _db = db;
        _indexer = indexer;
        _settings = settings;
        _probe = probe ?? PathExistenceProbe.Default;
        HookPowerMode();
    }

    /// <summary>
    /// When true (window minimized / not active), flush runs on a slower cadence.
    /// UI silent-refresh gating is handled by MainViewModel.
    /// </summary>
    public void SetUiRefreshPaused(bool paused)
    {
        Interlocked.Exchange(ref _uiPaused, paused ? 1 : 0);
        RestartFlushTimer();
    }

    public void Start(IEnumerable<string> roots)
    {
        StopWatchersAndTimer(keepBuffer: true);
        lock (_gate)
        {
            _roots.Clear();
            foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
                _roots.Add(root);
        }

        foreach (var root in SnapshotRoots())
            TryStartWatcher(root, logFailure: true);

        RestartFlushTimer();
    }

    public void Stop()
    {
        StopWatchersAndTimer(keepBuffer: true);
    }

    /// <summary>
    /// Stop watchers and wait for in-flight prune/flush so the live DB is not busy during swap.
    /// Pending coalesce ops are kept.
    /// </summary>
    public void PauseForRebuild()
    {
        Interlocked.Exchange(ref _paused, 1);
        StopWatchersAndTimer(keepBuffer: true);
        if (!WaitForIdle(RebuildIdleTimeoutMs))
        {
            ErrorLog.AppendNote(
                "PauseForRebuild",
                $"Timed out after {RebuildIdleTimeoutMs}ms waiting for prune/flush to finish.");
        }
    }

    public void ResumeAfterRebuild(IEnumerable<string> roots)
    {
        Interlocked.Exchange(ref _paused, 0);
        Start(roots);
        QueueRecovery("*");
    }

    /// <summary>Suspend: pause flush and prune until Resume.</summary>
    public void PauseForSuspend()
    {
        Interlocked.Exchange(ref _suspendPaused, 1);
        StopWatchersAndTimer(keepBuffer: true);
        ErrorLog.AppendNote("PowerSuspend", "Paused watcher flush and prune for suspend.");
    }

    /// <summary>
    /// Resume: wait for volumes, recreate watchers, probe DB, catch-up recrawl.
    /// </summary>
    public void ResumeAfterSuspend()
    {
        if (Interlocked.CompareExchange(ref _resumeRunning, 1, 0) != 0)
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (ResumeSettleDelayMs > 0)
                    Thread.Sleep(ResumeSettleDelayMs);

                WaitForRootsReady();
                _db.ProbeAndReopenIfNeeded();

                Interlocked.Exchange(ref _suspendPaused, 0);
                if (!IsPaused)
                    Start(SnapshotRoots());

                QueueRecovery("*");
                ErrorLog.AppendNote("PowerResume", "Watchers recreated and catch-up recrawl queued.");
            }
            catch (Exception ex)
            {
                ErrorLog.AppendFailure("PowerResume", ex);
                Interlocked.Exchange(ref _suspendPaused, 0);
            }
            finally
            {
                Interlocked.Exchange(ref _resumeRunning, 0);
            }
        });
    }

    /// <summary>Queue overflow / Error recovery for a root (never dropped).</summary>
    public void QueueRecovery(string? root)
    {
        if (_recovery.Enqueue(root))
            ThreadPool.QueueUserWorkItem(_ => RunRecoveryWorker());
    }

    internal OverflowRecoveryQueue RecoveryQueue => _recovery;

    internal int PendingBufferCount => _buffer.Count;

    /// <summary>Apply a flush immediately (tests).</summary>
    internal void FlushNow() => FlushTick(null);

    /// <summary>Run prune with the safe probe (tests / recovery).</summary>
    internal int PruneRoot(string root) => _db.PruneMissing(root);

    private bool IsPaused => Volatile.Read(ref _paused) != 0 || Volatile.Read(ref _suspendPaused) != 0;
    private bool IsUiPaused => Volatile.Read(ref _uiPaused) != 0;

    private void OnCreated(object sender, FileSystemEventArgs e) =>
        Safe(() =>
        {
            if (ShouldSkipLive(e.FullPath)) return;
            _buffer.EnqueueUpsert(e.FullPath);
        });

    private void OnChanged(object sender, FileSystemEventArgs e) =>
        Safe(() =>
        {
            if (ShouldSkipLive(e.FullPath)) return;
            _buffer.EnqueueUpsert(e.FullPath);
        });

    private void OnDeleted(object sender, FileSystemEventArgs e) =>
        Safe(() =>
        {
            if (ShouldSkipLive(e.FullPath)) return;
            _buffer.EnqueueDelete(e.FullPath);
        });

    private void OnRenamed(object sender, RenamedEventArgs e) =>
        Safe(() =>
        {
            var skipOld = ShouldSkipLive(e.OldFullPath);
            var skipNew = ShouldSkipLive(e.FullPath);
            if (skipOld && skipNew) return;
            if (!skipOld)
                _buffer.EnqueueDelete(e.OldFullPath);
            if (!skipNew)
                _buffer.EnqueueUpsert(e.FullPath);
        });

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var watcher = sender as FileSystemWatcher;
        var root = watcher?.Path;
        var ex = e.GetException();
        ErrorLog.AppendFailure("WatcherError", ex, failedPath: root);
        if (string.IsNullOrEmpty(root))
            root = null;

        RecreateWatcherWithBackoff(root);
        QueueRecovery(root);
    }

    private bool ShouldSkipLive(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;
        if (DriveHelpers.IsRemoteRoot(path))
            return true;
        return NoisyPathHeuristics.ShouldIgnoreLive(path, GetExcludePrefixes());
    }

    private IReadOnlyList<string> _excludeCache = Array.Empty<string>();
    private long _excludeCacheTicks;
    private const long ExcludeCacheTtlMs = 2000;

    private IReadOnlyList<string> GetExcludePrefixes()
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _excludeCacheTicks);
        if (last == 0 || now - last > ExcludeCacheTtlMs)
        {
            try
            {
                Volatile.Write(ref _excludeCache, ExcludePaths.ResolveActivePrefixes(_settings));
                Interlocked.Exchange(ref _excludeCacheTicks, now);
            }
            catch
            {
                // keep previous cache
            }
        }
        return Volatile.Read(ref _excludeCache);
    }

    private void RestartFlushTimer()
    {
        lock (_flushGate)
        {
            _flushTimer?.Dispose();
            if (IsPaused)
            {
                _flushTimer = null;
                return;
            }

            var ms = IsUiPaused ? PausedFlushMs : ActiveFlushMs;
            _flushTimer = new Timer(FlushTick, null, ms, ms);
        }
    }

    private void FlushTick(object? _)
    {
        if (IsPaused) return;
        if (Interlocked.CompareExchange(ref _flushBusy, 1, 0) != 0)
            return;

        List<string>? deletes = null;
        List<string>? upserts = null;
        try
        {
            (deletes, upserts) = _buffer.Drain();
            if (deletes.Count == 0 && upserts.Count == 0)
                return;

            if (IsPaused)
            {
                _buffer.Requeue(deletes, upserts);
                return;
            }

            var any = false;

            if (deletes.Count > 0)
            {
                if (DeleteRecheckDelayMs > 0)
                    Thread.Sleep(DeleteRecheckDelayMs);

                foreach (var path in deletes)
                {
                    if (IsPaused)
                    {
                        _buffer.Requeue(deletes, upserts);
                        return;
                    }

                    try
                    {
                        if (!TryApplyVerifiedDelete(path))
                        {
                            ErrorLog.AppendNote("WatcherDeleteSkipped", "Delete not confirmed Missing; row kept.", path);
                            continue;
                        }
                        any = true;
                    }
                    catch (Exception ex)
                    {
                        ErrorLog.AppendFailure("WatcherDelete", ex, failedPath: path);
                    }
                }
            }

            if (upserts.Count > 0 && !IsPaused)
            {
                try
                {
                    _indexer.IndexPathsBatch(upserts);
                    any = true;
                }
                catch (Exception ex)
                {
                    ErrorLog.AppendFailure("WatcherUpsert", ex);
                    _buffer.Requeue(Array.Empty<string>(), upserts);
                }
            }

            if (any && !IsPaused)
                FireIndexMutated();
        }
        finally
        {
            Interlocked.Exchange(ref _flushBusy, 0);
        }
    }

    /// <summary>
    /// Delete only after the path probes Missing and the parent folder is reachable.
    /// Directory deletes also drop descendants; the parent is recrawled to restore anything still present.
    /// </summary>
    private bool TryApplyVerifiedDelete(string path)
    {
        var probe = _probe.Probe(path);
        if (probe != PathProbeResult.Missing)
            return false;
        if (!_probe.IsParentReachable(path))
            return false;

        _db.DeleteByPath(path);
        _db.DeleteUnderDirectory(path);

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent) && _probe.Probe(parent) == PathProbeResult.Exists)
            _indexer.IndexDirectorySubtree(parent);

        return true;
    }

    private void FireIndexMutated()
    {
        try { IndexMutated?.Invoke(); }
        catch { /* never crash from mutation notify */ }
    }

    /// <summary>
    /// Background prune for a root. Null prefix is refused (never walks the whole index).
    /// Debounced / single-flight.
    /// </summary>
    public void SchedulePrune(string? prefix)
    {
        if (IsPaused) return;
        if (string.IsNullOrWhiteSpace(prefix))
        {
            ErrorLog.AppendNote("SchedulePrune", "Ignored prune with null root.");
            return;
        }
        if (Interlocked.CompareExchange(ref _pruneScheduled, 1, 0) != 0)
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                Thread.Sleep(400);
                if (IsPaused) return;
                _db.PruneMissing(prefix);
                if (IsPaused) return;
                FireIndexMutated();
            }
            catch (Exception ex)
            {
                ErrorLog.AppendFailure("SchedulePrune", ex, failedPath: prefix);
            }
            finally
            {
                Interlocked.Exchange(ref _pruneScheduled, 0);
            }
        });
    }

    private void RunRecoveryWorker()
    {
        try
        {
            while (_recovery.TryDequeue(out var root))
            {
                if (IsPaused)
                {
                    QueueRecovery(root);
                    break;
                }

                try
                {
                    RecoverRoot(root);
                }
                catch (Exception ex)
                {
                    ErrorLog.AppendFailure("WatcherRecovery", ex, failedPath: root);
                }
            }
        }
        finally
        {
            if (_recovery.TryRestart())
                ThreadPool.QueueUserWorkItem(_ => RunRecoveryWorker());
        }
    }

    private void RecoverRoot(string root)
    {
        var targets = root == "*"
            ? SnapshotRoots()
            : new List<string> { root };

        foreach (var target in targets)
        {
            if (!_probe.IsRootReady(target) && _probe.Probe(target) != PathProbeResult.Exists)
            {
                ErrorLog.AppendNote("WatcherRecovery", "Root not ready; recovery skipped until resume.", target);
                continue;
            }

            RecreateWatcherWithBackoff(target);
            // Recrawl re-adds missing entries. Do not clear the folder on overflow.
            _indexer.IndexDirectorySubtree(target);
            _db.PruneMissing(target);
        }

        FireIndexMutated();
    }

    private void RecreateWatcherWithBackoff(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || root == "*")
        {
            foreach (var r in SnapshotRoots())
                RecreateWatcherWithBackoff(r);
            return;
        }

        lock (_gate)
        {
            for (int i = _watchers.Count - 1; i >= 0; i--)
            {
                var w = _watchers[i];
                if (!string.Equals(w.Path, root, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Dispose();
                }
                catch { }
                _watchers.RemoveAt(i);
            }
        }

        const int maxAttempts = 8;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_probe.Probe(root) == PathProbeResult.Exists || Directory.Exists(root))
            {
                if (TryStartWatcher(root, logFailure: true))
                    return;
            }

            ErrorLog.AppendNote("WatcherRecreate", $"Root not ready; retry {attempt}/{maxAttempts}.", root);
            Thread.Sleep(Math.Min(2000, 150 * attempt));
        }

        ErrorLog.AppendNote("WatcherRecreate", "Gave up recreating watcher until next resume/recovery.", root);
    }

    private bool TryStartWatcher(string root, bool logFailure)
    {
        if (_probe.Probe(root) != PathProbeResult.Exists && !Directory.Exists(root))
        {
            if (logFailure)
                ErrorLog.AppendNote("WatcherStart", "Skipped root that is not reachable.", root);
            return false;
        }

        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                // Name events only. Metadata (size/mtime) is refreshed by catch-up recrawl.
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                InternalBufferSize = WatcherBufferSize
            };
            watcher.Created += OnCreated;
            watcher.Changed += OnChanged;
            watcher.Deleted += OnDeleted;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            lock (_gate) { _watchers.Add(watcher); }
            return true;
        }
        catch (Exception ex)
        {
            if (logFailure)
                ErrorLog.AppendFailure("WatcherStart", ex, failedPath: root);
            return false;
        }
    }

    private void StopWatchersAndTimer(bool keepBuffer)
    {
        lock (_flushGate)
        {
            _flushTimer?.Dispose();
            _flushTimer = null;
        }

        lock (_gate)
        {
            foreach (var w in _watchers)
            {
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Dispose();
                }
                catch { }
            }
            _watchers.Clear();
        }

        if (!keepBuffer)
            _ = _buffer.Drain();
    }

    private bool WaitForIdle(int timeoutMs)
    {
        var waited = 0;
        while (waited < timeoutMs)
        {
            if (Volatile.Read(ref _pruneScheduled) == 0 && Volatile.Read(ref _flushBusy) == 0
                && !_recovery.IsRunning)
                return true;
            Thread.Sleep(50);
            waited += 50;
        }
        return Volatile.Read(ref _pruneScheduled) == 0 && Volatile.Read(ref _flushBusy) == 0;
    }

    private void WaitForRootsReady()
    {
        var waited = 0;
        while (waited < RootReadyTimeoutMs)
        {
            var roots = SnapshotRoots();
            if (roots.Count == 0 || roots.All(r => _probe.IsRootReady(r) || _probe.Probe(r) == PathProbeResult.Exists))
                return;
            Thread.Sleep(RootReadyPollMs);
            waited += RootReadyPollMs;
        }

        ErrorLog.AppendNote("PowerResume", "Timed out waiting for indexed roots to become ready.");
    }

    private List<string> SnapshotRoots()
    {
        lock (_gate) return _roots.ToList();
    }

    private void HookPowerMode()
    {
        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            Interlocked.Exchange(ref _powerHooked, 1);
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("PowerModeHook", ex);
        }
    }

    private void UnhookPowerMode()
    {
        if (Interlocked.Exchange(ref _powerHooked, 0) == 0)
            return;
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; }
        catch { }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        try
        {
            if (e.Mode == PowerModes.Suspend)
                PauseForSuspend();
            else if (e.Mode == PowerModes.Resume)
                ResumeAfterSuspend();
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("PowerModeChanged", ex);
        }
    }

    private void Safe(Action action)
    {
        if (IsPaused) return;
        try { action(); }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("WatcherCallback", ex);
        }
    }

    public void Dispose()
    {
        UnhookPowerMode();
        StopWatchersAndTimer(keepBuffer: false);
    }
}
