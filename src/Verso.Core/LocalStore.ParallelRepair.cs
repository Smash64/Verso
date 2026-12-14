using System.Text.Json;
using System.Text.Json.Nodes;

namespace Verso.Core;

public sealed partial class LocalStore
{
    private static bool NeedsParallelLanguageRepair(string storedSource, BookDocument book) =>
        book.PreviousParallelSourceLanguage is { } previousSource &&
        book.PreviousParallelTargetLanguage is { } previousTarget &&
        book.ImportedTranslationLanguage is { } trueTarget &&
        !string.Equals(storedSource, book.SourceLanguage, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(storedSource, previousSource, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(previousTarget, trueTarget, StringComparison.OrdinalIgnoreCase);

    private static bool RepairParallelLanguage(SqliteDatabase db, BookDocument book)
    {
        if (FindBook(db, book.Id) is not { SplitParallel: true } stored || !NeedsParallelLanguageRepair(stored.SourceLanguage, book))
            return false;
        var oldTarget = book.PreviousParallelTargetLanguage!;
        var trueTarget = book.ImportedTranslationLanguage!;
        var shape = book.Chapters.SelectMany(chapter => chapter.Paragraphs)
            .ToDictionary(paragraph => paragraph.Id, paragraph => paragraph.TextRuns.Count, StringComparer.Ordinal);
        var enrolled = db.Query("SELECT paragraph_id, run_count FROM book_paragraphs WHERE book_id = ?;",
            row => (Id: row.Text(0)!, Runs: row.Integer(1)), book.Id);
        if (enrolled.Count != shape.Count || enrolled.Any(row => shape.GetValueOrDefault(row.Id) != row.Runs))
            return false;

        var legacy = db.Query("""
            SELECT t.paragraph_id, t.text_runs, t.origin
            FROM translations t
            WHERE t.book_id = ? AND t.language = ? AND EXISTS (
                SELECT 1 FROM revisions r
                WHERE r.book_id = t.book_id AND r.language = t.language AND r.paragraph_id = t.paragraph_id
                  AND r.origin = 'imported-epub');
            """, row => (Id: row.Text(0)!, Runs: row.Text(1)!, Origin: row.Text(2)!), book.Id, oldTarget);

        if (legacy.Count == 0) return false;

        var occupied = db.Query("""
            SELECT paragraph_id FROM translations WHERE book_id = ? AND language = ?
            UNION SELECT paragraph_id FROM revisions WHERE book_id = ? AND language = ?;
            """, row => row.Text(0)!, book.Id, trueTarget, book.Id, trueTarget).ToHashSet(StringComparer.Ordinal);
        var moved = new HashSet<string>(StringComparer.Ordinal);
        string? alternative = null;
        foreach (var row in legacy)
        {
            var history = db.Query("""
                SELECT paragraph_id, text_runs, reviewed, origin, saved_at FROM revisions
                WHERE book_id = ? AND language = ? AND paragraph_id = ? ORDER BY id;
                """, ReadSaved, book.Id, oldTarget, row.Id);
            var baseline = history.First(item => item.Origin == "imported-epub");
            var mixed = history.Any(item => item.Origin is not ("imported-epub" or "manual" or "keep-source")) ||
                (row.Origin == "manual" && EpubService.DetectParallelTextLanguage(BookParagraph.DraftText(DeserializeRuns(row.Runs))) is { } detected &&
                    SameLanguageFamily(detected, book.SourceLanguage) && !SameLanguageFamily(detected, trueTarget));
            if (mixed)
            {
                // Keep deliberately translated work and its history grouped under the language chosen at that time.
                // Only recover the original imported text into an otherwise empty corrected edition.
                if (!occupied.Contains(row.Id))
                    WriteRevision(db, book.Id, trueTarget, baseline, protectReviewed: false, onlyIfAbsent: true);
                continue;
            }

            // Local drafts already saved in the correct edition win. Preserve the independently edited
            // imported revision chain in a separate variant if moving it there would replace anything.
            var destination = occupied.Contains(row.Id) ? alternative ??= AvailableImportVariant(db, book.Id, trueTarget) : trueTarget;
            db.Execute("UPDATE translations SET language = ? WHERE book_id = ? AND language = ? AND paragraph_id = ?;",
                destination, book.Id, oldTarget, row.Id);
            db.Execute("UPDATE revisions SET language = ? WHERE book_id = ? AND language = ? AND paragraph_id = ?;",
                destination, book.Id, oldTarget, row.Id);
            moved.Add(row.Id);
        }

        db.Execute("UPDATE books SET source_language = ? WHERE id = ?;", book.SourceLanguage, book.Id);
        RepairReadingCursor(db, book.Id, oldTarget, trueTarget, moved);
        return true;
    }

    private static bool SameLanguageFamily(string left, string right) =>
        left.Split('-', 2)[0].Equals(right.Split('-', 2)[0], StringComparison.OrdinalIgnoreCase);

    private static string AvailableImportVariant(SqliteDatabase db, string bookId, string target)
    {
        var root = target.Split("-x-", 2, StringSplitOptions.None)[0];
        if (root.Length > 22) root = root.Split('-', 2)[0];
        var used = db.Query("""
            SELECT language FROM translations WHERE book_id = ?
            UNION SELECT language FROM revisions WHERE book_id = ?;
            """, row => row.Text(0)!, bookId, bookId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = $"{root}-x-imported";
        for (int suffix = 2; used.Contains(candidate); suffix++) candidate = $"{root}-x-imported-{suffix}";
        return candidate;
    }

    private static void RepairReadingCursor(SqliteDatabase db, string bookId, string oldTarget, string trueTarget, IReadOnlySet<string> moved)
    {
        var key = "cursor:" + bookId;
        var raw = db.Query("SELECT value FROM settings WHERE key = ?;", row => row.Text(0), key).SingleOrDefault();
        if (raw is null) return;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject cursor ||
                !string.Equals(Value(cursor["Language"]), oldTarget, StringComparison.OrdinalIgnoreCase)) return;
            var paragraph = Value(cursor["Paragraph"]);
            var hasOtherWork = db.Query("""
                SELECT EXISTS(SELECT 1 FROM translations WHERE book_id = ? AND language = ?);
                """, row => row.Flag(0), bookId, oldTarget).Single();
            if (hasOtherWork && (paragraph is null || !moved.Contains(paragraph))) return;
            cursor["Language"] = trueTarget;
            db.Execute("UPDATE settings SET value = ? WHERE key = ?;", cursor.ToJsonString(StoredJson), key);
        }
        catch (JsonException) { }

        static string? Value(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    }
}
