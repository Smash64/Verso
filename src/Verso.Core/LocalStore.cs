using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using System.Xml;

namespace Verso.Core;

public sealed partial class LocalStore
{
    // The database stores UTF-8. Keep multilingual text compact while accepting older escaped JSON on read.
    private static readonly JsonSerializerOptions StoredJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private readonly string databasePath;
    private readonly string bookFolder;

    public LocalStore(string dataDirectory)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        bookFolder = Path.Combine(DataDirectory, "books");
        Directory.CreateDirectory(bookFolder);
        databasePath = Path.Combine(DataDirectory, "verso.db");
        using var db = Open();
        db.ExecuteScript(
            """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS books (
                id TEXT PRIMARY KEY,
                source_path TEXT NOT NULL,
                original_path TEXT NOT NULL,
                title TEXT NOT NULL,
                author TEXT NOT NULL,
                source_language TEXT NOT NULL,
                imported_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS book_paragraphs (
                book_id TEXT NOT NULL REFERENCES books(id),
                paragraph_id TEXT NOT NULL,
                run_count INTEGER NOT NULL,
                PRIMARY KEY (book_id, paragraph_id)
            );
            CREATE TABLE IF NOT EXISTS translations (
                book_id TEXT NOT NULL,
                language TEXT NOT NULL COLLATE NOCASE,
                paragraph_id TEXT NOT NULL,
                text_runs TEXT NOT NULL,
                reviewed INTEGER NOT NULL,
                origin TEXT NOT NULL,
                saved_at TEXT NOT NULL,
                PRIMARY KEY (book_id, language, paragraph_id),
                FOREIGN KEY (book_id, paragraph_id) REFERENCES book_paragraphs(book_id, paragraph_id)
            );
            CREATE TABLE IF NOT EXISTS revisions (
                id INTEGER PRIMARY KEY,
                book_id TEXT NOT NULL,
                language TEXT NOT NULL COLLATE NOCASE,
                paragraph_id TEXT NOT NULL,
                text_runs TEXT NOT NULL,
                reviewed INTEGER NOT NULL,
                origin TEXT NOT NULL,
                saved_at TEXT NOT NULL,
                FOREIGN KEY (book_id, paragraph_id) REFERENCES book_paragraphs(book_id, paragraph_id)
            );
            CREATE INDEX IF NOT EXISTS revisions_by_paragraph
                ON revisions (book_id, language, paragraph_id, id DESC);
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """);
        InitializeMaterialLibrary(db, MaterialDirectory);
    }

    public string DataDirectory { get; }

    public BookDocument ImportBook(string path)
    {
        var original = Path.GetFullPath(path);
        var temporary = Path.Combine(bookFolder, $".import-{Guid.NewGuid():N}.epub");
        try
        {
            using (var source = File.OpenRead(original))
            using (var snapshot = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(snapshot);
                snapshot.Flush(flushToDisk: true);
            }

            var book = EpubService.Import(temporary, Path.GetFileNameWithoutExtension(original));
            using var db = Open();
            return db.Transaction(() =>
            {
                var existing = FindBook(db, book.Id);
                var upgrade = existing is { SplitParallel: false } && book.ImportedTranslationLanguage is not null &&
                    CanUpgradeParallelBook(db, book.Id);
                if (existing is { SplitParallel: false } && book.ImportedTranslationLanguage is not null && !upgrade)
                    book = EpubService.Import(temporary, Path.GetFileNameWithoutExtension(original), detectBilingual: false);
                if (existing is { } registered && MatchesSnapshot(registered.SourcePath, book.Id))
                    return FinishRegistration(registered.SourcePath, registered.OriginalPath, registered.Title);

                // A previous import can be interrupted after the copy and before its database commit.
                // Reusing the deterministic name recovers that operation without touching the original.
                var snapshotPath = Path.Combine(bookFolder, $"{book.Id}.epub");
                File.Move(temporary, snapshotPath, overwrite: true);
                if (existing is { } missing)
                {
                    db.Execute("UPDATE books SET source_path = ? WHERE id = ?;", snapshotPath, book.Id);
                    return FinishRegistration(snapshotPath, missing.OriginalPath, missing.Title);
                }

                var now = DateTimeOffset.UtcNow;
                db.Execute("""
                    INSERT INTO books (id, source_path, original_path, title, author, source_language, imported_at)
                    VALUES (?, ?, ?, ?, ?, ?, ?);
                    """, book.Id, snapshotPath, original, book.Title, book.Author, book.SourceLanguage, Timestamp(now));
                RegisterParagraphs(db, book, now);
                return book with { SourcePath = snapshotPath, OriginalPath = original, ImportedTranslations = [] };

                BookDocument FinishRegistration(string path, string originalPath, string title)
                {
                    if (upgrade)
                    {
                        db.Execute("DELETE FROM book_paragraphs WHERE book_id = ?;", book.Id);
                        db.Execute("UPDATE books SET source_language = ?, title = ? WHERE id = ?;",
                            book.SourceLanguage, book.Title, book.Id);
                        RegisterParagraphs(db, book, DateTimeOffset.UtcNow);
                        title = book.Title;
                    }
                    else if (existing is { SplitParallel: true } previous && NeedsParallelLanguageRepair(previous.SourceLanguage, book))
                        RepairParallelLanguage(db, book);
                    return book with { SourcePath = path, OriginalPath = originalPath, Title = title, ImportedTranslations = [] };
                }
            });
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool CanUpgradeParallelBook(SqliteDatabase db, string bookId)
    {
        // Old workspaces can have saved revisions against the combined text runs. Their IDs must remain valid.
        var hasDrafts = db.Query("""
            SELECT EXISTS(SELECT 1 FROM translations WHERE book_id = ?) OR
                   EXISTS(SELECT 1 FROM revisions WHERE book_id = ?);
            """, row => row.Flag(0), bookId, bookId).Single();
        if (hasDrafts) return false;
        var jobs = db.Query("SELECT value FROM settings WHERE key = 'jobs';", row => row.Text(0)).SingleOrDefault();
        try
        {
            return jobs is null || JsonSerializer.Deserialize<BookJobReference[]>(jobs)?.All(job => job.BookId != bookId) == true;
        }
        catch (JsonException) { return false; }
    }

    private static void RegisterParagraphs(SqliteDatabase db, BookDocument book, DateTimeOffset now)
    {
        foreach (var paragraph in book.Chapters.SelectMany(chapter => chapter.Paragraphs))
            db.Execute("INSERT INTO book_paragraphs (book_id, paragraph_id, run_count) VALUES (?, ?, ?);",
                book.Id, paragraph.Id, paragraph.TextRuns.Count);
        if (book.ImportedTranslationLanguage is not { } target) return;
        foreach (var draft in book.ImportedTranslations)
            WriteRevision(db, book.Id, target,
                new SavedParagraph(draft.ParagraphId, draft.TextRuns, false, "imported-epub", now),
                protectReviewed: false, onlyIfAbsent: true);
        db.Execute("INSERT INTO settings (key, value) VALUES (?, 'true');", ParallelKey(book.Id));
    }

    public IReadOnlyList<BookSummary> ListBooks()
    {
        using var db = Open();
        return db.Query("""
            SELECT id, source_path, title, author, source_language, imported_at, original_path
            FROM books ORDER BY imported_at DESC;
            """, row => new BookSummary(row.Text(0)!, row.Text(1)!, row.Text(2)!, row.Text(3)!, row.Text(4)!, ParseTime(row.Text(5)!))
            { OriginalPath = row.Text(6) });
    }

    public (int Removed, int RetainedCopies) DeleteLibraryBooks(IReadOnlySet<string> bookIds)
    {
        if (bookIds.Count == 0) return (0, 0);
        using var db = Open();
        var library = AttachMaterialLibrary(db);
        var snapshots = db.Transaction(() =>
        {
            var registered = new List<(string Id, string SourcePath, string OriginalPath)>();
            foreach (var id in bookIds)
            {
                if (FindBook(db, id) is not { } book) continue;
                registered.Add((id, book.SourcePath, book.OriginalPath));
                db.Execute("DELETE FROM shelf.verso_materials WHERE library=? AND (key=? OR key GLOB ?);", library, "material:" + id, $"material:{id}:*");
                db.Execute("DELETE FROM settings WHERE key GLOB ?;", $"focus:{id}:*");
                db.Execute("DELETE FROM revisions WHERE book_id = ?;", id);
                db.Execute("DELETE FROM translations WHERE book_id = ?;", id);
                db.Execute("DELETE FROM book_paragraphs WHERE book_id = ?;", id);
                db.Execute("DELETE FROM books WHERE id = ?;", id);
                db.Execute("DELETE FROM settings WHERE key IN (?, ?, ?, ?);", "cursor:" + id, "material:" + id,
                    "legacy-material-language:" + id, ParallelKey(id));
                db.Execute("DELETE FROM settings WHERE key GLOB ? OR key GLOB ? OR key GLOB ?;",
                    $"material:{id}:*", $"bookmarks:{id}:*", $"candidate:{id}:*");
            }
            RemoveJobRecords(db, bookIds, new HashSet<string>());
            return registered;
        });
        if (snapshots.Count == 0) return (0, 0);

        // The database commit comes first. A lost file operation can leave an unused copy, never a broken book record.
        // A second write transaction serializes the file cleanup with a concurrent import of the same book.
        var retained = db.Transaction(() =>
        {
            var count = 0;
            foreach (var (id, path, original) in snapshots)
            {
                if (FindBook(db, id) is not null || !File.Exists(path)) continue;
                try
                {
                    var expected = Path.Combine(bookFolder, $"{id}.epub");
                    if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) ||
                        !Path.GetFullPath(path).Equals(expected, StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFullPath(original).Equals(expected, StringComparison.OrdinalIgnoreCase) ||
                        (File.GetAttributes(bookFolder) & FileAttributes.ReparsePoint) != 0 ||
                        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                        !MatchesSnapshot(path, id))
                    {
                        count++;
                        continue;
                    }
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    count++;
                }
            }
            return count;
        });
        return (snapshots.Count, retained);
    }

    public void DeleteTasks(IReadOnlySet<string> taskIds)
    {
        if (taskIds.Count == 0) return;
        using var db = Open();
        db.Transaction(() =>
        {
            RemoveJobRecords(db, new HashSet<string>(), taskIds);
            return true;
        });
    }

    private static void RemoveJobRecords(SqliteDatabase db, IReadOnlySet<string> bookIds, IReadOnlySet<string> taskIds)
    {
        var removed = new HashSet<string>(taskIds, StringComparer.Ordinal);
        var json = db.Query("SELECT value FROM settings WHERE key = 'jobs';", row => row.Text(0)).SingleOrDefault();
        if (json is not null)
        {
            var entries = JsonNode.Parse(json)?.AsArray();
            if (entries is not null)
            {
                var previousCount = entries.Count;
                for (var index = entries.Count - 1; index >= 0; index--)
                {
                    if (entries[index] is not JsonObject entry || entry["Id"]?.GetValue<string>() is not { } id) continue;
                    if (!taskIds.Contains(id) && (entry["BookId"]?.GetValue<string>() is not { } book || !bookIds.Contains(book)))
                        continue;
                    removed.Add(id);
                    entries.RemoveAt(index);
                }
                if (entries.Count != previousCount)
                    db.Execute("UPDATE settings SET value = ? WHERE key = 'jobs';", entries.ToJsonString(StoredJson));
            }
        }
        if (removed.Count == 0) return;
        foreach (var id in removed) db.Execute("DELETE FROM settings WHERE key IN (?,?);", "job-candidates:" + id, "job-materials:" + id);
        var checkpoint = db.Query("SELECT value FROM settings WHERE key = 'active-job-checkpoint';", row => row.Text(0)).SingleOrDefault();
        if (checkpoint is not null &&
            JsonSerializer.Deserialize<JobKeyReference>(checkpoint)?.Id is { } checkpointId && removed.Contains(checkpointId))
            db.Execute("DELETE FROM settings WHERE key = 'active-job-checkpoint';");
    }

    public IReadOnlyList<BookEditionProgress> ListEditionProgress()
    {
        using var db = Open();
        return db.Query("""
            WITH totals AS (SELECT book_id, COUNT(*) AS total FROM book_paragraphs GROUP BY book_id)
            SELECT t.book_id, t.language, COUNT(*), totals.total,
                SUM(CASE WHEN t.reviewed = 0 AND t.origin = 'candidate-incomplete' THEN 1 ELSE 0 END),
                MAX(t.saved_at)
            FROM translations AS t JOIN totals ON t.book_id = totals.book_id
            GROUP BY t.book_id, t.language;
            """, row => new BookEditionProgress(row.Text(0)!, row.Text(1)!, (int)row.Integer(2), (int)row.Integer(3),
                (int)row.Integer(4), ParseTime(row.Text(5)!)));
    }

    public BookDocument OpenBook(string bookId)
    {
        using var db = Open();
        var stored = FindBook(db, bookId) ?? throw new FileNotFoundException("这本书不在当前书库中。");
        var book = EpubService.Import(stored.SourcePath, stored.Title, detectBilingual: stored.SplitParallel, collectImportedDrafts: false);
        if (book.Id != bookId) throw new InvalidDataException("工作区中的原书已变化，请重新导入。");
        if (stored.SplitParallel && NeedsParallelLanguageRepair(stored.SourceLanguage, book))
            db.Transaction(() => RepairParallelLanguage(db, book));
        return book with { OriginalPath = stored.OriginalPath };
    }

    public IReadOnlyList<string> ListEditions(string bookId)
    {
        using var db = Open();
        return db.Query("SELECT DISTINCT language FROM translations WHERE book_id = ? ORDER BY language;",
            row => row.Text(0)!, bookId);
    }

    public IReadOnlySet<string> ReadSavedParagraphIds(string bookId, string language)
    {
        EpubService.ValidateLanguage(language);
        using var db = Open();
        return db.Query("SELECT paragraph_id FROM translations WHERE book_id = ? AND language = ?;",
            row => row.Text(0)!, bookId, language).ToHashSet(StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, SavedParagraph> ReadEdition(string bookId, string language)
    {
        EpubService.ValidateLanguage(language);
        using var db = Open();
        return db.Query("""
            SELECT paragraph_id, text_runs, reviewed, origin, saved_at
            FROM translations WHERE book_id = ? AND language = ?;
            """, ReadSaved, bookId, language).ToDictionary(paragraph => paragraph.ParagraphId, StringComparer.Ordinal);
    }

    // Cursor, settings and job progress writes do not change the revision sequence.
    public long LatestTranslationRevision()
    {
        using var db = Open();
        return db.Query("SELECT COALESCE(MAX(id), 0) FROM revisions;", row => row.Integer64(0)).Single();
    }

    public IReadOnlyList<SavedParagraph> ReadHistory(string bookId, string language, string paragraphId)
    {
        EpubService.ValidateLanguage(language);
        using var db = Open();
        return db.Query("""
            SELECT paragraph_id, text_runs, reviewed, origin, saved_at
            FROM revisions WHERE book_id = ? AND language = ? AND paragraph_id = ? ORDER BY id DESC;
            """, ReadSaved, bookId, language, paragraphId);
    }

    public void SaveParagraph(string bookId, string language, SavedParagraph paragraph) =>
        SaveParagraphs(bookId, language, [paragraph]);

    public bool TrySaveMissingParagraph(string bookId, string language, SavedParagraph paragraph) =>
        SaveMissingParagraphs(bookId, language, [paragraph]) != 0;

    public int SaveMissingParagraphs(string bookId, string language, IReadOnlyList<SavedParagraph> paragraphs) =>
        SaveRevisions(bookId, language, paragraphs, protectReviewed: false, onlyIfAbsent: true);

    public IReadOnlyList<SavedParagraph> SaveMissingParagraphsAndRead(string bookId, string language, IReadOnlyList<SavedParagraph> paragraphs)
    {
        EpubService.ValidateLanguage(language);
        if (paragraphs.Count == 0) return [];
        using var db = Open();
        return db.Transaction(() =>
        {
            var committed = new List<SavedParagraph>(paragraphs.Count);
            foreach (var paragraph in paragraphs)
            {
                if (WriteRevision(db, bookId, language, paragraph, protectReviewed: false, onlyIfAbsent: true))
                    committed.Add(paragraph);
                else
                    committed.Add(db.Query("""
                        SELECT paragraph_id, text_runs, reviewed, origin, saved_at
                        FROM translations WHERE book_id = ? AND language = ? AND paragraph_id = ?;
                        """, ReadSaved, bookId, language, paragraph.ParagraphId).Single());
            }
            return committed;
        });
    }

    public void SaveParagraphs(string bookId, string language, IEnumerable<SavedParagraph> paragraphs, bool protectReviewed = false) =>
        SaveRevisions(bookId, language, paragraphs, protectReviewed, onlyIfAbsent: false);

    private int SaveRevisions(string bookId, string language, IEnumerable<SavedParagraph> paragraphs, bool protectReviewed, bool onlyIfAbsent)
    {
        EpubService.ValidateLanguage(language);
        if (paragraphs.TryGetNonEnumeratedCount(out var count) && count == 0) return 0;
        using var db = Open();
        return db.Transaction(() =>
        {
            var written = 0;
            foreach (var paragraph in paragraphs)
                if (WriteRevision(db, bookId, language, paragraph, protectReviewed, onlyIfAbsent)) written++;
            return written;
        });
    }

    private static bool WriteRevision(SqliteDatabase db, string bookId, string language,
        SavedParagraph paragraph, bool protectReviewed, bool onlyIfAbsent)
    {
        var state = db.Query("""
            SELECT p.run_count, t.origin, t.reviewed, CASE WHEN ? THEN NULL ELSE t.text_runs END
            FROM book_paragraphs p LEFT JOIN translations t
              ON t.book_id = p.book_id AND t.paragraph_id = p.paragraph_id AND t.language = ?
            WHERE p.book_id = ? AND p.paragraph_id = ?;
            """, row => (RunCount: row.Integer(0), Origin: row.Text(1), Reviewed: row.Flag(2), Runs: row.Text(3)),
            onlyIfAbsent, language, bookId, paragraph.ParagraphId).SingleOrDefault();
        if (state.Origin is not null && (onlyIfAbsent || (protectReviewed && state.Reviewed) ||
            (state.Reviewed == paragraph.Reviewed && state.Origin == paragraph.Origin &&
             DeserializeRuns(state.Runs!).SequenceEqual(paragraph.TextRuns, StringComparer.Ordinal)))) return false;

        if (paragraph.TextRuns.Any(text => text is null) || paragraph.TextRuns.All(string.IsNullOrWhiteSpace) ||
            string.IsNullOrWhiteSpace(paragraph.Origin))
            throw new ArgumentException("已保存的译文或来源不能为空。", nameof(paragraph));
        try
        {
            foreach (var run in paragraph.TextRuns) XmlConvert.VerifyXmlChars(run);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException("译文中包含 EPUB 无法写入的字符，未提交修改。", ex);
        }

        if (state.RunCount == 0 || state.RunCount != paragraph.TextRuns.Count)
            throw new InvalidDataException("段落结构与原书不匹配，未提交修改。");

        object?[] values =
        [
            bookId, language, paragraph.ParagraphId, JsonSerializer.Serialize(paragraph.TextRuns, StoredJson), paragraph.Reviewed,
            paragraph.Origin, Timestamp(paragraph.SavedAt)
        ];
        db.Execute("""
            INSERT OR REPLACE INTO translations (book_id, language, paragraph_id, text_runs, reviewed, origin, saved_at)
            VALUES (?, ?, ?, ?, ?, ?, ?);
            """, values);
        db.Execute("""
            INSERT INTO revisions (book_id, language, paragraph_id, text_runs, reviewed, origin, saved_at)
            VALUES (?, ?, ?, ?, ?, ?, ?);
            """, values);
        return true;
    }

    public void DiscardPreparation(string jobId)
    {
        using var db = Open();
        db.Execute("DELETE FROM settings WHERE key = ?;", "job-materials:" + jobId);
    }

    public T? ReadSetting<T>(string key)
    {
        using var db = Open();
        var value = db.Query("SELECT value FROM settings WHERE key = ?;", row => row.Text(0), key).SingleOrDefault();
        return value is null ? default : JsonSerializer.Deserialize<T>(value);
    }

    // Credentials belong in the Windows-protected provider account store.
    public void SaveSetting<T>(string key, T value)
    {
        using var db = Open();
        var json = JsonSerializer.Serialize(value, StoredJson);
        if (key.StartsWith("material:", StringComparison.Ordinal))
        {
            var library = AttachMaterialLibrary(db);
            db.Transaction(() => { WriteMaterial(db, library, key, json); return true; });
        }
        else db.Execute("INSERT OR REPLACE INTO settings (key, value) VALUES (?, ?);", key, json);
    }

    private SqliteDatabase Open()
    {
        var db = new SqliteDatabase(databasePath);
        try
        {
            db.ExecuteScript("PRAGMA synchronous = FULL;");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static (string SourcePath, string OriginalPath, string Title, string SourceLanguage, bool SplitParallel)? FindBook(SqliteDatabase db, string bookId)
    {
        var matches = db.Query("""
            SELECT source_path, original_path, title, source_language, EXISTS(SELECT 1 FROM settings WHERE key = ?)
            FROM books WHERE id = ?;
            """, row => (SourcePath: row.Text(0)!, OriginalPath: row.Text(1)!, Title: row.Text(2)!,
                SourceLanguage: row.Text(3)!, SplitParallel: row.Flag(4)),
            ParallelKey(bookId), bookId);
        return matches.Count == 0 ? null : matches[0];
    }

    private static string ParallelKey(string bookId) => "parallel-book:" + bookId;
    private sealed record BookJobReference(string BookId);
    private sealed record JobKeyReference(string Id);

    private static bool MatchesSnapshot(string sourcePath, string bookId)
    {
        if (!File.Exists(sourcePath)) return false;
        using var snapshot = File.OpenRead(sourcePath);
        return Convert.ToHexStringLower(SHA256.HashData(snapshot)) == bookId;
    }

    private static SavedParagraph ReadSaved(SqliteDatabase.Row row) =>
        new(row.Text(0)!, DeserializeRuns(row.Text(1)!), row.Flag(2), row.Text(3)!, ParseTime(row.Text(4)!));

    private static string[] DeserializeRuns(string json) =>
        JsonSerializer.Deserialize<string[]>(json) ?? throw new InvalidDataException("本地译文数据有误。");

    private static string Timestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value) => DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture);
}
