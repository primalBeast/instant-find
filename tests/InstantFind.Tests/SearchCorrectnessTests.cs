using System.IO;
using InstantFind.Models;
using InstantFind.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace InstantFind.Tests;

/// <summary>
/// Item 6 (substring / trigram) and item 7 (limit after filters, regex alternation, cancellation).
/// </summary>
public class SearchCorrectnessTests
{
    private static FileEntry Entry(string name, string path) => new()
    {
        Name = name,
        Path = path,
        Directory = @"C:\docs",
        Extension = Path.GetExtension(name).TrimStart('.'),
        Size = 12,
        ModifiedUtc = new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc),
        IsDirectory = false,
        AttributesText = "A"
    };

    private static SearchOptions Options(bool wholeWord = false, bool useRegex = false) => new()
    {
        EnabledDrivePrefixes = new[] { @"C:\" },
        MatchMode = MatchMode.And,
        WholeWord = wholeWord,
        UseRegex = useRegex
    };

    private static IndexDatabase OpenDb(out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "if-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new IndexDatabase(Path.Combine(dir, "index.db"));
        db.Open();
        return db;
    }

    [Fact]
    public void Plain_term_matches_inside_name_case_insensitive()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[]
            {
                Entry("AnnualReport.docx", @"C:\docs\AnnualReport.docx"),
                Entry("myreport.txt", @"C:\docs\myreport.txt"),
                Entry("notes.txt", @"C:\docs\notes.txt")
            });

            var report = db.Search(QueryParser.Parse("report"), 50, false, Options());
            Assert.Equal("fts", db.LastSearchRoute);
            var names = report.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("AnnualReport.docx", names);
            Assert.Contains("myreport.txt", names);
            Assert.DoesNotContain("notes.txt", names);

            var upper = db.Search(QueryParser.Parse("REPORT"), 50, false, Options());
            Assert.Equal("fts", db.LastSearchRoute);
            Assert.Contains(upper, e => e.Name == "AnnualReport.docx");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Short_plain_terms_use_like_fallback()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[]
            {
                Entry("AnnualReport.docx", @"C:\docs\AnnualReport.docx"),
                Entry("notes.txt", @"C:\docs\notes.txt")
            });

            var hits = db.Search(QueryParser.Parse("re"), 50, false, Options());
            Assert.Equal("like", db.LastSearchRoute);
            Assert.Contains(hits, e => e.Name == "AnnualReport.docx");
            Assert.DoesNotContain(hits, e => e.Name == "notes.txt");

            var one = db.Search(QueryParser.Parse("An"), 50, false, Options());
            Assert.Equal("like", db.LastSearchRoute);
            Assert.Contains(one, e => e.Name == "AnnualReport.docx");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Trigram_migration_populates_existing_rows_without_deleting_them()
    {
        var dir = Path.Combine(Path.GetTempPath(), "if-tri-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "index.db");
        try
        {
            using (var created = new IndexDatabase(dbPath))
                created.Open();

            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();
            using (var conn = new SqliteConnection(cs))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    DROP TRIGGER IF EXISTS files_tri_ai;
                    DROP TRIGGER IF EXISTS files_tri_ad;
                    DROP TRIGGER IF EXISTS files_tri_au;
                    DROP TABLE IF EXISTS files_fts_trigram;
                    INSERT INTO files (name, path, directory, extension, size, modified_utc, is_directory, attributes)
                    VALUES ('AnnualReport.docx', 'C:\docs\AnnualReport.docx', 'C:\docs', 'docx', 12, '2024-06-01T00:00:00.0000000Z', 0, 'A');
                    INSERT INTO files (name, path, directory, extension, size, modified_utc, is_directory, attributes)
                    VALUES ('keep-me.txt', 'C:\docs\keep-me.txt', 'C:\docs', 'txt', 1, '2024-06-01T00:00:00.0000000Z', 0, 'A');
                    """;
                cmd.ExecuteNonQuery();
            }

            using var db = new IndexDatabase(dbPath);
            db.Open();
            Assert.Equal(2, db.Count());

            var hits = db.Search(QueryParser.Parse("report"), 20, false, Options());
            Assert.Equal("fts", db.LastSearchRoute);
            Assert.Contains(hits, e => e.Name == "AnnualReport.docx");
            Assert.DoesNotContain(hits, e => e.Name == "keep-me.txt");
            Assert.Equal(2, db.Count());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Limit_is_applied_after_not_filter()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[]
            {
                Entry("draft-report-a.txt", @"C:\docs\draft-report-a.txt"),
                Entry("draft-report-b.txt", @"C:\docs\draft-report-b.txt"),
                Entry("draft-report-c.txt", @"C:\docs\draft-report-c.txt"),
                Entry("final-report.txt", @"C:\docs\final-report.txt")
            });

            var hits = db.Search(QueryParser.Parse("report !draft"), 1, false, Options());
            Assert.Single(hits);
            Assert.Equal("final-report.txt", hits[0].Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Limit_is_applied_after_whole_word_filter()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[]
            {
                Entry("report_extra.txt", @"C:\docs\report_extra.txt"),
                Entry("report_more.txt", @"C:\docs\report_more.txt"),
                Entry("report.txt", @"C:\docs\report.txt")
            });

            var hits = db.Search(QueryParser.Parse("report"), 1, false, Options(wholeWord: true));
            Assert.Single(hits);
            Assert.Equal("report.txt", hits[0].Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Regex_alternation_is_not_prefiltered_to_one_side()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[]
            {
                Entry("foo.txt", @"C:\docs\foo.txt"),
                Entry("bar.txt", @"C:\docs\bar.txt"),
                Entry("other.txt", @"C:\docs\other.txt"),
                Entry("xx-only.txt", @"C:\docs\xx-only.txt"),
                Entry("AnnualReport.docx", @"C:\docs\AnnualReport.docx")
            });

            var either = db.Search(
                QueryParser.Parse("foo|bar", MatchMode.And, useRegex: true),
                20,
                false,
                Options(useRegex: true));
            var eitherNames = either.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("foo.txt", eitherNames);
            Assert.Contains("bar.txt", eitherNames);
            Assert.DoesNotContain("other.txt", eitherNames);

            var uneven = db.Search(
                QueryParser.Parse("xx|report", MatchMode.And, useRegex: true),
                20,
                false,
                Options(useRegex: true));
            var unevenNames = uneven.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("xx-only.txt", unevenNames);
            Assert.Contains("AnnualReport.docx", unevenNames);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Search_honours_a_cancelled_token()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[] { Entry("AnnualReport.docx", @"C:\docs\AnnualReport.docx") });
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                db.Search(QueryParser.Parse("report"), 10, false, Options(), cts.Token));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Search_checks_cancellation_between_candidate_batches()
    {
        using var db = OpenDb(out var dir);
        try
        {
            db.UpsertBatch(new[]
            {
                Entry("report-a.txt", @"C:\docs\report-a.txt"),
                Entry("report-b.txt", @"C:\docs\report-b.txt"),
                Entry("report-c.txt", @"C:\docs\report-c.txt")
            });

            db.SearchCandidateBatchSize = 1;
            var calls = 0;
            using var cts = new CancellationTokenSource();
            db.BeforeSearchCandidateBatch = () =>
            {
                calls++;
                if (calls >= 2)
                    cts.Cancel();
            };

            // NOT forces the paged path (limit after the in-memory filter).
            Assert.Throws<OperationCanceledException>(() =>
                db.Search(QueryParser.Parse("report !zzz"), 10, false, Options(), cts.Token));
            Assert.True(calls >= 2);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
