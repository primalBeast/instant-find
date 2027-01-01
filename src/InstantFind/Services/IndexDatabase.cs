using System.Data;
using System.IO;
using InstantFind.Models;
using Microsoft.Data.Sqlite;

namespace InstantFind.Services;

/// <summary>
/// SQLite + FTS5 index. User-mode only; database lives in %AppData%\InstantFind.
/// Writer connection holds <see cref="_writeLock"/>; each read opens its own ReadOnly WAL connection.
/// </summary>
public sealed class IndexDatabase : IDisposable
{

    /// <summary>Route of the most recent Search: fts | like | exact.</summary>
    public string LastSearchRoute { get; private set; } = "fts";

    public const string RebuildFileName = "index-rebuild.db";
    public const string BackupFileName = "index.db.bak";

    private readonly string _writeConnectionString;
    private readonly string _readConnectionString;
    private readonly object _writeLock = new();
    private readonly object _readerGate = new();
    private readonly ManualResetEventSlim _readsAllowed = new(true);
    private readonly PathExistenceProbe _probe;
    private readonly List<SqliteConnection> _openReaders = new();
    private SqliteConnection? _connection;
    private int _activeReaders;
    private int _readsBlocked;

    public string DatabasePath { get; }

    public IndexDatabase(string databasePath, PathExistenceProbe? probe = null)
    {
        DatabasePath = databasePath;
        _probe = probe ?? PathExistenceProbe.Default;
        _writeConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Private + no pooling: Dispose must release the OS handle before File.Replace
            // of index.db (Shared/pool left WAL/SHM held → ERROR_SHARING_VIOLATION 0x80070020).
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5 // seconds; pairs with PRAGMA busy_timeout
        }.ToString();
        _readConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
    }

    /// <summary>Path of the side-by-side rebuild temp DB (e.g. index-rebuild.db).</summary>
    public static string GetRebuildPath(string liveDatabasePath)
    {
        var dir = Path.GetDirectoryName(liveDatabasePath)
                  ?? throw new ArgumentException("Invalid database path.", nameof(liveDatabasePath));
        return Path.Combine(dir, RebuildFileName);
    }

    public static string GetBackupPath(string liveDatabasePath)
    {
        var dir = Path.GetDirectoryName(liveDatabasePath)
                  ?? throw new ArgumentException("Invalid database path.", nameof(liveDatabasePath));
        return Path.Combine(dir, BackupFileName);
    }

    /// <summary>
    /// On startup: discard leftover rebuild artifacts from a crash mid-rebuild.
    /// Keeps the previous live index intact.
    /// </summary>
    public static void DiscardStaleRebuildArtifacts(string liveDatabasePath)
    {
        var rebuild = GetRebuildPath(liveDatabasePath);
        TryDeleteSqliteFiles(rebuild);
    }

    public void Open()
    {
        if (_connection is not null && ProbeWriterHealthy())
            return;

        if (_connection is not null || Volatile.Read(ref _activeReaders) > 0)
            Close();

        var existed = File.Exists(DatabasePath);
        Exception? last = null;
        for (int attempt = 1; attempt <= 8; attempt++)
        {
            try
            {
                var conn = new SqliteConnection(existed
                    ? WriteExistingConnectionString()
                    : _writeConnectionString);
                conn.Open();
                _connection = conn;
                last = null;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or Microsoft.Data.Sqlite.SqliteException)
            {
                last = ex;
                try { Thread.Sleep(50 * attempt); } catch { }
            }
        }

        if (_connection is null)
        {
            // Never create a replacement empty DB when an existing path failed to open.
            throw last ?? new IOException("Failed to open index database after retries: " + DatabasePath);
        }

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout=5000;
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA temp_store=MEMORY;
            PRAGMA foreign_keys=ON;

            CREATE TABLE IF NOT EXISTS files (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                path TEXT NOT NULL UNIQUE,
                directory TEXT NOT NULL,
                extension TEXT NOT NULL,
                size INTEGER NOT NULL DEFAULT 0,
                modified_utc TEXT NOT NULL,
                is_directory INTEGER NOT NULL DEFAULT 0,
                attributes TEXT NOT NULL DEFAULT ''
            );

            CREATE INDEX IF NOT EXISTS idx_files_extension ON files(extension);
            CREATE INDEX IF NOT EXISTS idx_files_directory ON files(directory);
            CREATE INDEX IF NOT EXISTS idx_files_path ON files(path);
            CREATE INDEX IF NOT EXISTS idx_files_size ON files(size);
            CREATE INDEX IF NOT EXISTS idx_files_modified ON files(modified_utc);

            CREATE VIRTUAL TABLE IF NOT EXISTS files_fts USING fts5(
                name,
                path,
                content='files',
                content_rowid='id',
                tokenize='unicode61 remove_diacritics 2'
            );

            CREATE TRIGGER IF NOT EXISTS files_ai AFTER INSERT ON files BEGIN
                INSERT INTO files_fts(rowid, name, path) VALUES (new.id, new.name, new.path);
            END;

            CREATE TRIGGER IF NOT EXISTS files_ad AFTER DELETE ON files BEGIN
                INSERT INTO files_fts(files_fts, rowid, name, path) VALUES('delete', old.id, old.name, old.path);
            END;

            CREATE TRIGGER IF NOT EXISTS files_au AFTER UPDATE ON files BEGIN
                INSERT INTO files_fts(files_fts, rowid, name, path) VALUES('delete', old.id, old.name, old.path);
                INSERT INTO files_fts(rowid, name, path) VALUES (new.id, new.name, new.path);
            END;
            """;
        cmd.ExecuteNonQuery();

        EnsureSchemaMigrations();
        UnblockReads();
    }

    /// <summary>True while a live SqliteConnection is open.</summary>
    public bool IsOpen => _connection is not null;

    /// <summary>Close and reopen after a faulted handle, I/O error, or sleep/wake.</summary>
    public void Reopen()
    {
        Close();
        Open();
    }

    /// <summary>Probe the live DB; reopen if the handle is faulted.</summary>
    public bool ProbeAndReopenIfNeeded()
    {
        try
        {
            if (_connection is not null && ProbeWriterHealthy())
                return true;
        }
        catch
        {
            // fall through to reopen
        }

        try
        {
            Reopen();
            return IsOpen;
        }
        catch (Exception ex)
        {
            ErrorLog.AppendFailure("IndexDbProbeReopen", ex, failedPath: DatabasePath, liveDbPath: DatabasePath);
            return false;
        }
    }

    /// <summary>
    /// Fully close and release writer + reader connections (checkpoint WAL, close, dispose, null out,
    /// clear pools). Must run before any File.Replace / Move / Delete of index.db or -wal/-shm.
    /// New reads block until the next successful Open().
    /// </summary>
    public void Close()
    {
        BlockReadsAndDrain();
        DisposeOpenReaders();

        lock (_writeLock)
        {
            if (_connection is not null)
            {
                try
                {
                    using var cmd = _connection.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
                catch { /* best-effort */ }

                try { _connection.Close(); } catch { }
                try { _connection.Dispose(); } catch { }
                _connection = null;
            }
        }

        try { SqliteConnection.ClearAllPools(); } catch { }
    }

    /// <summary>Path that last failed during Replace/Move/Delete (for error log).</summary>
    public string? LastFailedFilePath { get; private set; }

    /// <summary>
    /// Atomically replace the live DB file with a successful rebuild DB.
    /// Ensures this instance is fully Closed first (WAL checkpoint + dispose + clear pools),
    /// deletes live/rebuild -wal/-shm, then File.Replace with longer retries for AV scanners.
    /// Keeps one backup of the previous index (index.db.bak).
    /// Caller should Open() after success (or after failure to keep previous index).
    /// </summary>
    public void ReplaceWithRebuildFile(string rebuildDatabasePath)
    {
        if (string.Equals(rebuildDatabasePath, DatabasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Rebuild path must differ from live database path.");

        Close();

        LastFailedFilePath = null;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        try { SqliteConnection.ClearAllPools(); } catch { }

        const int maxAttempts = 20;
        const int delayMs = 100;
        Exception? last = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                TryDeleteSidecars(DatabasePath);
                TryDeleteSidecars(rebuildDatabasePath);

                var backup = GetBackupPath(DatabasePath);
                TryDeleteSqliteFiles(backup);

                if (File.Exists(DatabasePath))
                {
                    LastFailedFilePath = DatabasePath;
                    File.Replace(rebuildDatabasePath, DatabasePath, backup, ignoreMetadataErrors: true);
                    // Keep index.db.bak — one previous-index backup after a successful swap.
                    TryDeleteSidecars(backup);
                }
                else
                {
                    LastFailedFilePath = rebuildDatabasePath;
                    File.Move(rebuildDatabasePath, DatabasePath);
                }

                TryDeleteSidecars(DatabasePath);
                TryDeleteSqliteFiles(rebuildDatabasePath);
                LastFailedFilePath = null;
                return;
            }
            catch (IOException ex)
            {
                last = ex;
                Thread.Sleep(delayMs);
                try { SqliteConnection.ClearAllPools(); } catch { }
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            catch (UnauthorizedAccessException ex)
            {
                last = ex;
                Thread.Sleep(delayMs);
                try { SqliteConnection.ClearAllPools(); } catch { }
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        var msg = $"Failed to swap rebuild database after {maxAttempts} retries"
                  + (LastFailedFilePath is not null ? $": {LastFailedFilePath}" : ".");
        throw last ?? new IOException(msg);
    }

    public static bool IsSharingViolation(Exception ex)
    {
        if (ex is IOException io)
        {
            var hr = io.HResult & 0xFFFF;
            if (hr is 32 or 33) return true;
            var msg = io.Message ?? "";
            if (msg.Contains("being used by another process", StringComparison.OrdinalIgnoreCase))
                return true;
            if (msg.Contains("sharing violation", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void ClearAll()
    {
        lock (_writeLock)
        {
            using var cmd = Conn().CreateCommand();
            cmd.CommandText = "DELETE FROM files; INSERT INTO files_fts(files_fts) VALUES('rebuild');";
            cmd.ExecuteNonQuery();
        }
    }

    public long Count()
    {
        return WithReadRetry(() =>
        {
            using var lease = AcquireRead();
            using var cmd = lease.Connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM files;";
            return (long)(cmd.ExecuteScalar() ?? 0L);
        });
    }

    public void UpsertBatch(IReadOnlyList<FileEntry> entries, CancellationToken ct = default)
    {
        if (entries.Count == 0) return;
        lock (_writeLock)
        {
            ct.ThrowIfCancellationRequested();
            using var tx = Conn().BeginTransaction();
            using var cmd = Conn().CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO files (name, path, directory, extension, size, modified_utc, is_directory, attributes)
                VALUES ($name, $path, $directory, $extension, $size, $modified, $isDir, $attrs)
                ON CONFLICT(path) DO UPDATE SET
                    name = excluded.name,
                    directory = excluded.directory,
                    extension = excluded.extension,
                    size = excluded.size,
                    modified_utc = excluded.modified_utc,
                    is_directory = excluded.is_directory,
                    attributes = excluded.attributes;
                """;
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
            var pDir = cmd.Parameters.Add("$directory", SqliteType.Text);
            var pExt = cmd.Parameters.Add("$extension", SqliteType.Text);
            var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
            var pMod = cmd.Parameters.Add("$modified", SqliteType.Text);
            var pIsDir = cmd.Parameters.Add("$isDir", SqliteType.Integer);
            var pAttrs = cmd.Parameters.Add("$attrs", SqliteType.Text);

            for (int i = 0; i < entries.Count; i++)
            {
                if ((i & 31) == 0)
                    ct.ThrowIfCancellationRequested();

                var e = entries[i];
                pName.Value = e.Name;
                pPath.Value = e.Path;
                pDir.Value = e.Directory;
                pExt.Value = e.Extension;
                pSize.Value = e.Size;
                pMod.Value = e.ModifiedUtc.ToString("o");
                pIsDir.Value = e.IsDirectory ? 1 : 0;
                pAttrs.Value = e.AttributesText ?? string.Empty;
                cmd.ExecuteNonQuery();
            }

            ct.ThrowIfCancellationRequested();
            tx.Commit();
        }
    }

    public void DeleteByPath(string path)
    {
        lock (_writeLock)
        {
            using var cmd = Conn().CreateCommand();
            cmd.CommandText = "DELETE FROM files WHERE path = $path;";
            cmd.Parameters.AddWithValue("$path", path);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Delete the folder itself, all descendant paths, and any rows whose
    /// <c>directory</c> equals the folder or is under it.
    /// </summary>
    public void DeleteUnderDirectory(string directoryPrefix)
    {
        lock (_writeLock)
        {
            var patterns = IndexPathHelpers.BuildDeletePatterns(directoryPrefix);
            using var cmd = Conn().CreateCommand();
            cmd.CommandText = """
                DELETE FROM files WHERE
                    path = $exact
                    OR path LIKE $pathLike ESCAPE '\'
                    OR directory = $exact
                    OR directory LIKE $dirLike ESCAPE '\';
                """;
            cmd.Parameters.AddWithValue("$exact", patterns.Exact);
            cmd.Parameters.AddWithValue("$pathLike", patterns.PathLike);
            cmd.Parameters.AddWithValue("$dirLike", patterns.DirectoryLike);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Remove this path and all descendants from the live index (no ClearAll / rebuild swap).
    /// Alias for DeleteUnderDirectory used by exclude-sync Yes=purge.
    /// </summary>
    public void PurgePrefix(string directoryPrefix) => DeleteUnderDirectory(directoryPrefix);


    /// <summary>
    /// Batched prune: remove indexed paths under <paramref name="prefix"/> that probe as Missing.
    /// Unknown / not-ready rows are kept. A null/empty prefix never walks the whole index.
    /// Probes every row under the root first, then applies the mass-delete guard
    /// before any delete. The 25% guard runs only when at least 20 rows were checked.
    /// </summary>
    public int PruneMissing(string? prefix = null, int batchSize = 500, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            ErrorLog.AppendNote("PruneMissing", "Skipped prune: root prefix was null or empty (whole-index prune is disabled). deleted=0 skipped=0 aborted=0.");
            return 0;
        }

        if (!_probe.IsRootReady(prefix) && _probe.Probe(prefix) != PathProbeResult.Exists)
        {
            ErrorLog.AppendNote("PruneMissing", "Skipped prune: root is not ready. deleted=0 skipped=0 aborted=0.", prefix);
            return 0;
        }

        var probed = 0;
        var unknown = 0;
        var missingIds = new List<long>();
        var normalized = IndexPathHelpers.NormalizePrefix(prefix);

        long lastId = 0;
        while (!ct.IsCancellationRequested)
        {
            var batch = new List<(long Id, string Path)>(batchSize);
            lock (_writeLock)
            {
                using var cmd = Conn().CreateCommand();
                var patterns = IndexPathHelpers.BuildDeletePatterns(normalized);
                cmd.CommandText = """
                    SELECT id, path FROM files
                    WHERE id > $last
                      AND (path = $exact OR path LIKE $pathLike ESCAPE '\'
                           OR directory = $exact OR directory LIKE $dirLike ESCAPE '\')
                    ORDER BY id
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$exact", patterns.Exact);
                cmd.Parameters.AddWithValue("$pathLike", patterns.PathLike);
                cmd.Parameters.AddWithValue("$dirLike", patterns.DirectoryLike);
                cmd.Parameters.AddWithValue("$last", lastId);
                cmd.Parameters.AddWithValue("$limit", batchSize);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    batch.Add((reader.GetInt64(0), reader.GetString(1)));
            }

            if (batch.Count == 0)
                break;

            foreach (var (id, path) in batch)
            {
                lastId = id;
                probed++;
                var result = _probe.Probe(path);
                if (result == PathProbeResult.Missing && _probe.IsParentReachable(path))
                    missingIds.Add(id);
                else if (result == PathProbeResult.Unknown)
                    unknown++;
            }
        }

        if (ct.IsCancellationRequested)
        {
            ErrorLog.AppendNote(
                "PruneMissing",
                $"Prune cancelled before delete. deleted=0 probed={probed} skippedUnknown={unknown} missing={missingIds.Count} aborted=1.",
                prefix);
            return 0;
        }

        if (IndexSwapGuard.IsMassDelete(probed, missingIds.Count))
        {
            ErrorLog.AppendNote(
                "PruneMissing",
                $"Aborted prune: {missingIds.Count} of {probed} probed rows looked Missing (>25%, min 20 rows). deleted=0 skippedUnknown={unknown} aborted=1.",
                prefix);
            return 0;
        }

        var deleted = 0;
        for (int offset = 0; offset < missingIds.Count; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var slice = missingIds.Skip(offset).Take(batchSize).ToList();
            lock (_writeLock)
            {
                using var tx = Conn().BeginTransaction();
                using var cmd = Conn().CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM files WHERE id = $id;";
                var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
                foreach (var id in slice)
                {
                    pId.Value = id;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            deleted += slice.Count;
        }

        ErrorLog.AppendNote(
            "PruneMissing",
            $"Prune finished. deleted={deleted} probed={probed} skippedUnknown={unknown} missing={missingIds.Count} aborted=0.",
            prefix);
        return deleted;
    }

    /// <summary>
    /// Read-only probe of the given paths. Returns those that are Missing.
    /// Does not delete index rows (silent refresh must stay read-only).
    /// Unknown / not-ready paths are omitted so callers keep the row.
    /// </summary>
    public IReadOnlyList<string> PruneMissingPaths(IEnumerable<string> paths)
    {
        using var lease = AcquireRead();
        var missing = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (_probe.Probe(path) == PathProbeResult.Missing && _probe.IsParentReachable(path))
                    missing.Add(path);
            }
            catch
            {
                // Unknown — keep the row / hit
            }
        }
        return missing;
    }

    /// <summary>True when the indexed row for <paramref name="path"/> is a directory.</summary>
    public bool IsIndexedDirectory(string path)
    {
        using var lease = AcquireRead();
        using var cmd = lease.Connection.CreateCommand();
        cmd.CommandText = "SELECT is_directory FROM files WHERE path = $path LIMIT 1;";
        cmd.Parameters.AddWithValue("$path", path);
        var value = cmd.ExecuteScalar();
        return value is not null && value is not DBNull && Convert.ToInt64(value) != 0;
    }

    public IReadOnlyList<FileEntry> Search(ParsedQuery query, int maxResults, bool includeDirectories, SearchOptions? options = null)
    {
        return WithReadRetry(() => SearchCore(query, maxResults, includeDirectories, options));
    }

    private IReadOnlyList<FileEntry> SearchCore(ParsedQuery query, int maxResults, bool includeDirectories, SearchOptions? options)
    {
        options ??= new SearchOptions { MatchMode = query.Mode };

        if (options.EnabledDrivePrefixes.Count == 0)
            return Array.Empty<FileEntry>();

        bool leaveFts = options.MatchCase || options.WholeWord || query.HasWildcards
                        || query.UseRegex || query.HasNotTerms || query.ExactNameTerms.Count > 0;
        if (leaveFts)
        {
            LastSearchRoute = query.ExactNameTerms.Count > 0 ? "exact" : "like";
            return SearchWithLike(query, maxResults, includeDirectories, options);
        }

        var results = new List<FileEntry>();
        var fts = QueryParser.BuildFtsMatch(query);
        if (fts is null && query.Terms.Count > 0)
        {
            LastSearchRoute = "like";
            return SearchWithLike(query, maxResults, includeDirectories, options);
        }

        LastSearchRoute = "fts";

        using var lease = AcquireRead();
        using var cmd = lease.Connection.CreateCommand();
        cmd.CommandTimeout = 60;
        var sql = new System.Text.StringBuilder();
        sql.Append("""
            SELECT f.id, f.name, f.path, f.directory, f.extension, f.size, f.modified_utc, f.is_directory, f.attributes
            FROM files f
            """);

        var where = new List<string>();
        if (!string.IsNullOrEmpty(fts))
        {
            sql.Append(" JOIN files_fts ON files_fts.rowid = f.id ");
            where.Add("files_fts MATCH $fts");
            cmd.Parameters.AddWithValue("$fts", fts);
        }

        if (query.Extensions.Count > 0)
        {
            var extParams = new List<string>();
            for (int i = 0; i < query.Extensions.Count; i++)
            {
                var pname = $"$ext{i}";
                extParams.Add(pname);
                cmd.Parameters.AddWithValue(pname, query.Extensions[i].ToLowerInvariant());
            }
            where.Add($"LOWER(f.extension) IN ({string.Join(",", extParams)})");
        }

        if (!includeDirectories)
            where.Add("f.is_directory = 0");

        AppendDriveFilter(where, cmd, options.EnabledDrivePrefixes, alias: "f.");
        AppendPathScopeFilter(where, cmd, query.PathScope, options.MatchCase, alias: "f.");
        AppendExcludeFilter(where, cmd, options.ExcludePathPrefixes, alias: "f.");
        AppendSizeDateFilters(where, cmd, query, alias: "f.");

        if (where.Count == 0 && string.IsNullOrWhiteSpace(query.Raw))
            return results;

        if (where.Count > 0)
            sql.Append(" WHERE ").Append(string.Join(" AND ", where));

        sql.Append(" LIMIT $limit;");
        cmd.Parameters.AddWithValue("$limit", maxResults);
        cmd.CommandText = sql.ToString();

        try
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var entry = ReadEntry(reader);
                results.Add(entry);
                if (results.Count >= maxResults)
                    break;
            }
        }
        catch (SqliteException ex) when (IsFtsSyntaxError(ex))
        {
            LastSearchRoute = "like";
            return SearchWithLike(query, maxResults, includeDirectories, options);
        }

        if (results.Count == 0 && !string.IsNullOrEmpty(fts))
        {
            long filesCount = 0;
            try { filesCount = CountUnlocked(); } catch { }
            if (filesCount > 0)
            {
                ErrorLog.AppendNote(
                    "FtsDesync",
                    $"FTS returned 0 hits while files has {filesCount} rows; falling back to LIKE.",
                    DatabasePath);
                LastSearchRoute = "like";
                return SearchWithLike(query, maxResults, includeDirectories, options);
            }
        }

        return results;
    }

    /// <summary>
    /// Primary path for wildcard / Match Case / Whole Word queries: SQL LIKE or = on name/path.
    /// Also used as FTS failure fallback for plain terms.
    /// </summary>
    private IReadOnlyList<FileEntry> SearchWithLike(
        ParsedQuery query,
        int maxResults,
        bool includeDirectories,
        SearchOptions options)
    {
        var results = new List<FileEntry>();
        using var lease = AcquireRead();
        using var cmd = lease.Connection.CreateCommand();
        cmd.CommandTimeout = 60;
        var sql = new System.Text.StringBuilder();
        sql.Append("""
            SELECT id, name, path, directory, extension, size, modified_utc, is_directory, attributes
            FROM files
            """);

        var where = new List<string>();
        var termClauses = new List<string>();

        bool regexMode = query.UseRegex;
        bool regexPathOnly = regexMode && string.IsNullOrEmpty(query.RegexPattern)
                             && !string.IsNullOrEmpty(query.PathScope);
        string? regexLiteral = regexMode && !regexPathOnly
            ? QueryParser.TryExtractLongestLiteral(query.RegexPattern)
            : null;

        if (regexMode && regexLiteral is not null)
        {
            string nameExpr = options.MatchCase ? "name" : "LOWER(name)";
            string likeExpr = options.MatchCase ? "$regexLit" : "LOWER($regexLit)";
            termClauses.Add($"{nameExpr} LIKE {likeExpr} ESCAPE '\\'");
            cmd.Parameters.AddWithValue("$regexLit", QueryParser.PlainTermToLike(regexLiteral));
        }

        if (!regexMode)
        {
        for (int i = 0; i < query.Terms.Count; i++)
        {
            var term = query.Terms[i];
            var pname = $"$like{i}";
            bool isWildcard = term.Contains('*') || term.Contains('?');
            bool isPathTerm = QueryParser.IsPathTerm(term);

            if (isPathTerm)
            {
                string pathExpr = options.MatchCase ? "path" : "LOWER(path)";
                string likeExpr = options.MatchCase ? pname : $"LOWER({pname})";
                string pattern = isWildcard
                    ? QueryParser.ShellWildcardToLike(term)
                    : QueryParser.PathTermToLike(term);
                termClauses.Add($"{pathExpr} LIKE {likeExpr} ESCAPE '\\'");
                cmd.Parameters.AddWithValue(pname, pattern);
                continue;
            }

            if (query.ExactNameTerms.Contains(term))
            {
                if (options.MatchCase)
                    termClauses.Add($"name = {pname}");
                else
                    termClauses.Add($"LOWER(name) = LOWER({pname})");
                cmd.Parameters.AddWithValue(pname, term);
                continue;
            }

            if (options.WholeWord && !isWildcard)
            {
                if (options.MatchCase)
                {
                    termClauses.Add($"(name = {pname} OR path = {pname} OR path LIKE {pname}_seg ESCAPE '\\')");
                    cmd.Parameters.AddWithValue(pname, term);
                    cmd.Parameters.AddWithValue(pname + "_seg", "%\\" + QueryParser.EscapeLikeLiteral(term));
                }
                else
                {
                    termClauses.Add($"(LOWER(name) = LOWER({pname}) OR LOWER(path) = LOWER({pname}) OR LOWER(path) LIKE LOWER({pname}_seg) ESCAPE '\\')");
                    cmd.Parameters.AddWithValue(pname, term);
                    cmd.Parameters.AddWithValue(pname + "_seg", "%\\" + QueryParser.EscapeLikeLiteral(term) + "%");
                }
            }
            else
            {
                string pattern = isWildcard
                    ? QueryParser.ShellWildcardToLike(term)
                    : QueryParser.PlainTermToLike(term);

                bool pathWildcard = isWildcard && (term.Contains('\\') || term.Contains('/'));
                string nameExpr = options.MatchCase ? "name" : "LOWER(name)";
                string pathExpr = options.MatchCase ? "path" : "LOWER(path)";
                string likeExpr = options.MatchCase ? pname : $"LOWER({pname})";

                if (isWildcard && !pathWildcard)
                    termClauses.Add($"{nameExpr} LIKE {likeExpr} ESCAPE '\\'");
                else
                    termClauses.Add($"({nameExpr} LIKE {likeExpr} ESCAPE '\\' OR {pathExpr} LIKE {likeExpr} ESCAPE '\\')");
                cmd.Parameters.AddWithValue(pname, pattern);
            }
        }
        }

        if (termClauses.Count > 0)
        {
            var joiner = query.Mode == MatchMode.Or ? " OR " : " AND ";
            where.Add("(" + string.Join(joiner, termClauses) + ")");
        }

        if (query.Extensions.Count > 0)
        {
            var extParams = new List<string>();
            for (int i = 0; i < query.Extensions.Count; i++)
            {
                var pname = $"$ext{i}";
                extParams.Add(pname);
                cmd.Parameters.AddWithValue(pname, query.Extensions[i].ToLowerInvariant());
            }
            where.Add($"LOWER(extension) IN ({string.Join(",", extParams)})");
        }

        if (!includeDirectories)
            where.Add("is_directory = 0");

        AppendDriveFilter(where, cmd, options.EnabledDrivePrefixes, alias: "");
        AppendPathScopeFilter(where, cmd, query.PathScope, options.MatchCase, alias: "");
        AppendExcludeFilter(where, cmd, options.ExcludePathPrefixes, alias: "");
        AppendSizeDateFilters(where, cmd, query, alias: "");

        if (where.Count == 0 && string.IsNullOrWhiteSpace(query.Raw))
            return results;

        if (where.Count == 0)
            return results;

        sql.Append(" WHERE ").Append(string.Join(" AND ", where));

        if (!(regexMode && !regexPathOnly && regexLiteral is null))
        {
            int sqlLimit = regexMode && !regexPathOnly ? maxResults * 4 : maxResults;
            if (sqlLimit < maxResults) sqlLimit = maxResults;
            sql.Append(" LIMIT $limit;");
            cmd.Parameters.AddWithValue("$limit", sqlLimit);
        }
        else
        {
            sql.Append(';');
        }

        cmd.CommandText = sql.ToString();

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var entry = ReadEntry(reader);
            if (query.Terms.Count > 0 || query.NotTerms.Count > 0 || query.Extensions.Count > 0
                || query.UseRegex || !string.IsNullOrEmpty(query.PathScope)
                || query.HasSizeFilter || query.HasDateFilter)
            {
                if (!QueryParser.Matches(query, entry.Name, entry.Path, entry.Extension,
                        options.MatchCase, options.WholeWord, entry.Size, entry.ModifiedUtc, entry.IsDirectory))
                    continue;
            }

            results.Add(entry);
            if (results.Count >= maxResults)
                break;
        }

        return results;
    }

    internal static bool IsFtsSyntaxError(SqliteException ex)
    {
        // SQLITE_ERROR = 1. BUSY/IOERR/CORRUPT/NOTADB must reopen, not fall through as "bad FTS".
        if (ex.SqliteErrorCode != 1)
            return false;
        var msg = ex.Message ?? "";
        return msg.Contains("fts5", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("MATCH", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("syntax", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("unterminated", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsRecoverableConnectionError(Exception ex)
    {
        if (ex is ObjectDisposedException or InvalidOperationException)
            return true;
        if (ex is SqliteException sql)
        {
            // 5 BUSY, 6 LOCKED, 10 IOERR, 11 CORRUPT, 26 NOTADB
            return sql.SqliteErrorCode is 5 or 6 or 10 or 11 or 26
                   || sql.SqliteErrorCode == 1 && (sql.Message?.Contains("no such table", StringComparison.OrdinalIgnoreCase) ?? false);
        }
        return ex is IOException;
    }

    /// <summary>Hide paths under any configured exclude prefix (search-time).</summary>
    private static void AppendExcludeFilter(
        List<string> where,
        SqliteCommand cmd,
        IReadOnlyList<string> prefixes,
        string alias)
    {
        if (prefixes is null || prefixes.Count == 0)
            return;

        for (int i = 0; i < prefixes.Count; i++)
        {
            var pname = $"$ex{i}";
            var exact = $"$exExact{i}";
            var prefix = prefixes[i];
            if (!prefix.EndsWith('\\') && !prefix.EndsWith('/'))
                prefix += "\\";
            var trimmed = prefix.TrimEnd('\\', '/');
            where.Add($"NOT (LOWER({alias}path) = LOWER({exact}) OR LOWER({alias}path) LIKE LOWER({pname}) ESCAPE '\\')");
            cmd.Parameters.AddWithValue(exact, trimmed);
            cmd.Parameters.AddWithValue(pname, QueryParser.EscapeLikeLiteral(prefix) + "%");
        }
    }

    private static void AppendDriveFilter(
        List<string> where,
        SqliteCommand cmd,
        IReadOnlyList<string> prefixes,
        string alias)
    {
        if (prefixes.Count == 0)
        {
            where.Add("1 = 0");
            return;
        }

        var parts = new List<string>();
        for (int i = 0; i < prefixes.Count; i++)
        {
            var pname = $"$drv{i}";
            parts.Add($"{alias}path LIKE {pname} ESCAPE '\\'");
            var prefix = prefixes[i];
            if (!prefix.EndsWith('\\') && !prefix.EndsWith('/'))
                prefix += "\\";
            cmd.Parameters.AddWithValue(pname, QueryParser.EscapeLikeLiteral(prefix) + "%");
        }
        where.Add("(" + string.Join(" OR ", parts) + ")");
    }

    private static void AppendPathScopeFilter(
        List<string> where,
        SqliteCommand cmd,
        string? pathScope,
        bool matchCase,
        string alias)
    {
        if (string.IsNullOrEmpty(pathScope))
            return;

        var trimmed = pathScope.TrimEnd('\\', '/');
        var childPrefix = trimmed + "\\";

        if (matchCase)
        {
            where.Add($"({alias}path = $scopeExact OR {alias}path LIKE $scopeLike ESCAPE '\\')");
            cmd.Parameters.AddWithValue("$scopeExact", trimmed);
            cmd.Parameters.AddWithValue("$scopeLike", QueryParser.EscapeLikeLiteral(childPrefix) + "%");
        }
        else
        {
            where.Add($"(LOWER({alias}path) = LOWER($scopeExact) OR LOWER({alias}path) LIKE LOWER($scopeLike) ESCAPE '\\')");
            cmd.Parameters.AddWithValue("$scopeExact", trimmed);
            cmd.Parameters.AddWithValue("$scopeLike", QueryParser.EscapeLikeLiteral(childPrefix) + "%");
        }
    }

    private static FileEntry ReadEntry(SqliteDataReader reader)
    {
        var entry = new FileEntry
        {
            Id = reader.GetInt64(0),
            Name = reader.GetString(1),
            Path = reader.GetString(2),
            Directory = reader.GetString(3),
            Extension = reader.GetString(4),
            Size = reader.GetInt64(5),
            ModifiedUtc = DateTime.Parse(reader.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind),
            IsDirectory = reader.GetInt64(7) != 0
        };
        if (reader.FieldCount > 8 && !reader.IsDBNull(8))
            entry.AttributesText = reader.GetString(8);
        return entry;
    }

    /// <summary>Add attributes column + size/modified indexes for DBs created before v1.0.13.</summary>
    private void EnsureSchemaMigrations()
    {
        try
        {
            using var cmd = Conn().CreateCommand();
            cmd.CommandText = "PRAGMA table_info(files);";
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    cols.Add(reader.GetString(1));
            }
            if (!cols.Contains("attributes"))
            {
                using var alter = Conn().CreateCommand();
                alter.CommandText = "ALTER TABLE files ADD COLUMN attributes TEXT NOT NULL DEFAULT '';";
                alter.ExecuteNonQuery();
            }
            using var idx = Conn().CreateCommand();
            idx.CommandText = """
                CREATE INDEX IF NOT EXISTS idx_files_size ON files(size);
                CREATE INDEX IF NOT EXISTS idx_files_modified ON files(modified_utc);
                """;
            idx.ExecuteNonQuery();
        }
        catch
        {
            // Best-effort migration
        }
    }

    private static void AppendSizeDateFilters(
        List<string> where,
        SqliteCommand cmd,
        ParsedQuery query,
        string alias)
    {
        if (query.SizeMin.HasValue || query.SizeMax.HasValue)
            where.Add($"{alias}is_directory = 0");
        if (query.SizeMin.HasValue)
        {
            where.Add($"{alias}size >= $sizeMin");
            cmd.Parameters.AddWithValue("$sizeMin", query.SizeMin.Value);
        }
        if (query.SizeMax.HasValue)
        {
            where.Add($"{alias}size <= $sizeMax");
            cmd.Parameters.AddWithValue("$sizeMax", query.SizeMax.Value);
        }
        if (query.ModifiedAfterUtc.HasValue)
        {
            where.Add($"{alias}modified_utc >= $dmAfter");
            cmd.Parameters.AddWithValue("$dmAfter", query.ModifiedAfterUtc.Value.ToString("o"));
        }
        if (query.ModifiedBeforeUtc.HasValue)
        {
            where.Add($"{alias}modified_utc < $dmBefore");
            cmd.Parameters.AddWithValue("$dmBefore", query.ModifiedBeforeUtc.Value.ToString("o"));
        }
    }

    private static void TryDeleteSqliteFiles(string dbPath)
    {
        TryDelete(dbPath);
        TryDeleteSidecars(dbPath);
    }

    private static void TryDeleteSidecars(string dbPath)
    {
        TryDelete(dbPath + "-wal");
        TryDelete(dbPath + "-shm");
        TryDelete(dbPath + "-journal");
    }

    private static void TryDelete(string path)
    {
        for (int attempt = 1; attempt <= 8; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return;
                File.Delete(path);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(Math.Min(200, 25 * attempt));
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(Math.Min(200, 25 * attempt));
            }
            catch
            {
                return;
            }
        }
    }

    private string WriteExistingConnectionString() =>
        new SqliteConnectionStringBuilder(_writeConnectionString)
        {
            Mode = SqliteOpenMode.ReadWrite
        }.ToString();

    private SqliteConnection Conn() =>
        _connection ?? throw new InvalidOperationException("Database not open.");

    private long CountUnlocked()
    {
        using var lease = AcquireRead();
        using var cmd = lease.Connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM files;";
        return (long)(cmd.ExecuteScalar() ?? 0L);
    }

    private bool ProbeWriterHealthy()
    {
        try
        {
            lock (_writeLock)
            {
                if (_connection is null)
                    return false;
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT 1;";
                _ = cmd.ExecuteScalar();
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    private void DisposeOpenReaders()
    {
        List<SqliteConnection> snapshot;
        lock (_readerGate)
        {
            snapshot = _openReaders.ToList();
            _openReaders.Clear();
        }

        foreach (var conn in snapshot)
        {
            try { conn.Close(); } catch { }
            try { conn.Dispose(); } catch { }
        }
    }

    private void BlockReadsAndDrain()
    {
        Interlocked.Exchange(ref _readsBlocked, 1);
        _readsAllowed.Reset();
        const int timeoutMs = 30_000;
        var waited = 0;
        while (Volatile.Read(ref _activeReaders) > 0 && waited < timeoutMs)
        {
            Thread.Sleep(20);
            waited += 20;
        }
        if (Volatile.Read(ref _activeReaders) > 0)
        {
            ErrorLog.AppendNote(
                "IndexDbClose",
                $"Timed out after {timeoutMs}ms waiting for {_activeReaders} active reader(s) before close.",
                DatabasePath);
        }
    }

    private void UnblockReads()
    {
        Interlocked.Exchange(ref _readsBlocked, 0);
        _readsAllowed.Set();
    }

    private ReadLease AcquireRead()
    {
        if (!_readsAllowed.Wait(TimeSpan.FromSeconds(60)))
            throw new InvalidOperationException("Timed out waiting for index database reopen.");

        Interlocked.Increment(ref _activeReaders);
        try
        {
            if (Volatile.Read(ref _readsBlocked) != 0)
                throw new InvalidOperationException("Database not open.");

            if (_connection is null || !File.Exists(DatabasePath))
                throw new InvalidOperationException("Database not open.");

            var conn = new SqliteConnection(_readConnectionString);
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA query_only=ON;";
                cmd.ExecuteNonQuery();
            }

            lock (_readerGate)
                _openReaders.Add(conn);

            return new ReadLease(this, conn);
        }
        catch
        {
            Interlocked.Decrement(ref _activeReaders);
            throw;
        }
    }

    private void ReleaseRead(SqliteConnection connection)
    {
        lock (_readerGate)
            _openReaders.Remove(connection);
        try { connection.Close(); } catch { }
        try { connection.Dispose(); } catch { }
        Interlocked.Decrement(ref _activeReaders);
    }

    private T WithReadRetry<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (IsRecoverableConnectionError(ex))
        {
            ErrorLog.AppendFailure("IndexDbReadRetry", ex, failedPath: DatabasePath, liveDbPath: DatabasePath);
            try { Reopen(); } catch { }
            return action();
        }
    }

    public void Dispose()
    {
        Close();
        _readsAllowed.Dispose();
    }

    private readonly struct ReadLease : IDisposable
    {
        private readonly IndexDatabase _db;
        public SqliteConnection Connection { get; }

        public ReadLease(IndexDatabase db, SqliteConnection connection)
        {
            _db = db;
            Connection = connection;
        }

        public void Dispose() => _db.ReleaseRead(Connection);
    }
}
