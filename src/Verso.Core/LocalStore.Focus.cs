using System.Text.Json;
using System.Text.RegularExpressions;

namespace Verso.Core;

public sealed record FocusNote(TranslationCandidate? Candidate = null, string? Error = null, string? Stamp = null);
public sealed record FocusSnapshot(string Id, SavedParagraph? Current, List<SavedParagraph> History, FocusNote Note);
public enum FocusAction { Edit, Keep, Review, Reopen, Discard, Adopt, Delete, Restore }
public sealed record FocusEdit(BookParagraph Item, FocusAction Action, string? Text = null, bool Merge = false,
    IReadOnlyList<string>? Runs = null, string? Expected = null);
public sealed record FocusUndo(string Book, string Language, List<FocusSnapshot> Before, List<FocusSnapshot> After, long Deadline);
public sealed record FocusResult(BookParagraph Item, TranslationCandidate? Candidate, string? Error, string? Expected, bool Protect = false, string Model = "translation");

public readonly record struct FocusFacts(bool Missing, bool Echo, bool Pending, string? Issue)
{
    public bool Matches(int filter) => filter switch
    {
        1 => Missing,
        2 => Echo,
        3 => Issue != null,
        4 => Pending,
        _ => true
    };

    private static readonly Regex Numbers = new(@"(?<!\p{L})[0-9]+(?:[.,\u00a0\u202f ][0-9]+)*", RegexOptions.Compiled);
    private static IEnumerable<string> Digits(string text) =>
        Numbers.Matches(text).Select(m => string.Concat(m.Value.Where(char.IsAsciiDigit))).Order();

    public static FocusFacts Get(BookParagraph p, SavedParagraph? draft, FocusNote note, string source, string target)
    {
        var text = draft == null ? "" : p.DisplayDraft(draft).Trim();
        var pending = text.Length > 0 && draft is { Reviewed: false, Origin: not "keep-source" };
        var echo = pending && text == p.Text.Trim();
        string? issue = note.Candidate != null ? note.Candidate.Issue ?? "有待处理候选" : note.Error;
        if (pending && issue == null)
        {
            if (draft!.Origin == "candidate-incomplete") issue = "候选内容不完整";
            else if ((p.Text.Any(char.IsAsciiDigit) || text.Any(char.IsAsciiDigit)) && !Digits(p.Text).SequenceEqual(Digits(text)))
                issue = "数字可能不一致";
            else if (!echo)
            {
                var reason = TranslationDiagnostics.ProseConcern(p.TranslationSource, text, new(source, target));
                if (reason != null) issue = TranslationDiagnostics.DescribeConcern(reason);
                else if (TranslationDiagnostics.HasWrongScript(text, target))
                    issue = "译文语种可能不符";
            }
        }
        return new(text.Length == 0, echo, pending, issue);
    }
}

public sealed partial class LocalStore
{
    private static readonly FocusNote EmptyNote = new();

    // Reuse the existing settings table without rewriting books or revision logs on open.
    private static string FocusPrefix(string book, string lang) => $"focus:{book}:{lang.ToLowerInvariant()}:";
    public static string? FocusVersion(SavedParagraph? draft, FocusNote note) =>
        draft is null ? note.Stamp : Timestamp(draft.SavedAt) + "/" + note.Stamp;

    public Dictionary<string, FocusNote> FocusNotes(string book, string lang)
    {
        using var db = Open();
        var prefix = FocusPrefix(book, lang);
        var result = db.Query("SELECT key,value FROM settings WHERE key GLOB ?;",
            row => (Id: row.Text(0)![prefix.Length..], Note: JsonSerializer.Deserialize<FocusNote>(row.Text(1)!)!), prefix + "*")
            .ToDictionary(x => x.Id, x => x.Note);
        var legacy = $"candidate:{book}:{lang}:";
        foreach (var json in db.Query("SELECT value FROM settings WHERE key GLOB ?;", r => r.Text(0)!, legacy + "*"))
            if (JsonSerializer.Deserialize<FocusNote>(json)?.Candidate is { } candidate)
                result.TryAdd(candidate.Id, new(candidate));
        return result;
    }

    // Preserve pending suggestions from older task records even if the task is later removed.
    public void PreserveCandidate(string book, string lang, TranslationCandidate candidate)
    {
        using var db = Open();
        db.Execute("INSERT OR IGNORE INTO settings(key,value) VALUES(?,?);", FocusPrefix(book, lang) + candidate.Id,
            JsonSerializer.Serialize(new FocusNote(candidate), StoredJson));
    }

    public FocusSnapshot FocusRead(string book, string lang, string id)
    {
        using var db = Open();
        return db.Transaction(() => Snapshot(db, book, lang, id));
    }

    private static FocusSnapshot Snapshot(SqliteDatabase db, string book, string lang, string id, bool includeHistory = true)
    {
        object[] key = [book, lang, id];
        var current = db.Query("SELECT paragraph_id,text_runs,reviewed,origin,saved_at FROM translations WHERE book_id=? AND language=? AND paragraph_id=?;",
            ReadSaved, key).SingleOrDefault();
        List<SavedParagraph> history = !includeHistory ? [] : db.Query("SELECT paragraph_id,text_runs,reviewed,origin,saved_at FROM revisions WHERE book_id=? AND language=? AND paragraph_id=? ORDER BY id DESC;",
            ReadSaved, key).Where(x => x.Text != current?.Text).DistinctBy(x => x.Text).ToList();
        var note = db.Query("SELECT value FROM settings WHERE key IN (?,?) ORDER BY key DESC;",
            row => JsonSerializer.Deserialize<FocusNote>(row.Text(0)!), FocusPrefix(book, lang) + id, $"candidate:{book}:{lang}:{id}").FirstOrDefault();
        return new(id, current, history, note ?? EmptyNote);
    }

    private static void PutNote(SqliteDatabase db, string book, string lang, string id, FocusNote note) =>
        db.Execute("INSERT OR REPLACE INTO settings(key,value) VALUES(?,?);", FocusPrefix(book, lang) + id, JsonSerializer.Serialize(note, StoredJson));

    private static void ReplaceDraft(SqliteDatabase db, string book, string lang, FocusSnapshot value)
    {
        // Keep the current row at the head for pre-Focus releases. Only distinct older texts appear in history.
        db.Execute("DELETE FROM revisions WHERE book_id=? AND language=? AND paragraph_id=?;", book, lang, value.Id);
        db.Execute("DELETE FROM translations WHERE book_id=? AND language=? AND paragraph_id=?;", book, lang, value.Id);
        foreach (var old in value.History.Where(x => x.Text != value.Current?.Text).DistinctBy(x => x.Text).Reverse())
            db.Execute("INSERT INTO revisions(book_id,language,paragraph_id,text_runs,reviewed,origin,saved_at) VALUES(?,?,?,?,?,?,?);",
                book, lang, value.Id, JsonSerializer.Serialize(old.TextRuns, StoredJson), old.Reviewed, old.Origin, Timestamp(old.SavedAt));
        if (value.Current != null) WriteRevision(db, book, lang, value.Current, false, false);
        PutNote(db, book, lang, value.Id, value.Note);
    }

    public FocusUndo FocusChange(string book, string lang, IReadOnlyList<FocusEdit> edits)
    {
        using var db = Open();
        return db.Transaction(() =>
        {
            var before = new List<FocusSnapshot>();
            var after = new List<FocusSnapshot>();
            var stamp = Guid.NewGuid().ToString("N");
            foreach (var edit in edits)
            {
                var p = edit.Item;
                var s = Snapshot(db, book, lang, p.Id);
                var old = s.Current;
                if (edit.Expected != null && edit.Expected != (FocusVersion(old, s.Note) ?? ""))
                    throw new InvalidOperationException("本段已有更新，请重新打开核对。");
                var history = s.History.ToList();
                var note = s.Note with { Stamp = stamp, Error = null };
                var current = old;
                SavedParagraph Draft(IReadOnlyList<string> runs, string origin = "manual", bool reviewed = false) =>
                    new(p.Id, runs, reviewed, origin, DateTimeOffset.UtcNow);
                switch (edit.Action)
                {
                    case FocusAction.Keep:
                        if (old?.Origin == "keep-source") continue;
                        current = Draft(p.TextRuns, "keep-source", true);
                        note = new(Stamp: stamp);
                        break;
                    case FocusAction.Review:
                        if (old == null) throw new InvalidOperationException("请先填写译文。");
                        current = Draft(old.TextRuns, old.Origin, true);
                        history.Clear();
                        note = new(Stamp: stamp);
                        break;
                    case FocusAction.Reopen:
                        if (old == null) continue;
                        current = Draft(old.TextRuns, old.Origin == "keep-source" ? "manual" : old.Origin);
                        break;
                    case FocusAction.Edit:
                    case FocusAction.Adopt:
                        current = string.IsNullOrWhiteSpace(edit.Text) && edit.Runs == null ? null :
                            Draft(edit.Runs ?? p.EditDisplayDraft(old, edit.Text!), edit.Action == FocusAction.Edit ? "manual" : "candidate");
                        if (edit.Action == FocusAction.Adopt) note = new(Stamp: stamp);
                        break;
                    case FocusAction.Discard:
                        note = new(Stamp: stamp);
                        break;
                    case FocusAction.Restore:
                    case FocusAction.Delete:
                        var entry = history.First(x => x.SavedAt.ToString("O") == edit.Text);
                        history.Remove(entry);
                        if (edit.Action == FocusAction.Restore) current = Draft(entry.TextRuns);
                        else note = s.Note with { Stamp = stamp };
                        break;
                }
                if (old != null && old.Text != current?.Text && !edit.Merge && edit.Action != FocusAction.Review)
                    history.Insert(0, old);
                before.Add(s);
                after.Add(new(p.Id, current, history, note));
                if (edit.Action == FocusAction.Discard)
                {
                    PutNote(db, book, lang, p.Id, note);
                }
                else if (edit.Action == FocusAction.Edit && current != null && old?.Text != current.Text &&
                    !history.Any(previous => previous.Text == current.Text))
                {
                    // Append a distinct manual revision without rewriting older versions. The transient
                    // head from this input session may be coalesced, but never remove an unrelated one.
                    if (edit.Merge && old?.Origin == "manual")
                        db.Execute("""
                            DELETE FROM revisions WHERE id=(SELECT id FROM revisions
                            WHERE book_id=? AND language=? AND paragraph_id=? ORDER BY id DESC LIMIT 1)
                            AND saved_at=? AND origin='manual';
                            """, book, lang, p.Id, Timestamp(old.SavedAt));
                    WriteRevision(db, book, lang, current, false, false);
                    PutNote(db, book, lang, p.Id, note);
                }
                else ReplaceDraft(db, book, lang, after[^1]);
            }
            return new FocusUndo(book, lang, before, after, Environment.TickCount64 + 8000);
        });
    }

    public bool FocusUndoChange(FocusUndo undo)
    {
        using var db = Open();
        return db.Transaction(() =>
        {
            foreach (var expected in undo.After)
            {
                var actual = Snapshot(db, undo.Book, undo.Language, expected.Id, includeHistory: false);
                if (FocusVersion(actual.Current, actual.Note) != FocusVersion(expected.Current, expected.Note)) return false;
            }
            if (Environment.TickCount64 > undo.Deadline) return false;
            foreach (var s in undo.Before) ReplaceDraft(db, undo.Book, undo.Language, s);
            return true;
        });
    }

    public IReadOnlyList<FocusSnapshot> FocusResults(string book, string lang, IReadOnlyList<FocusResult> results)
    {
        using var db = Open();
        return db.Transaction(() =>
        {
            var saved = new List<FocusSnapshot>();
            foreach (var r in results)
            {
                var p = r.Item;
                var s = Snapshot(db, book, lang, p.Id, includeHistory: false);
                var c = r.Candidate;
                if (s.Note.Candidate != null || c == null && r.Expected != FocusVersion(s.Current, s.Note)) { saved.Add(s); continue; }
                if (!r.Protect && s.Current == null && r.Expected == FocusVersion(s.Current, s.Note) &&
                    c is { IsComplete: true, FormatValid: true, Issue: null } && p.TryStructuredDraft(c.Text) is { } runs)
                {
                    var draft = new SavedParagraph(p.Id, runs, false, "machine:" + r.Model, DateTimeOffset.UtcNow);
                    WriteRevision(db, book, lang, draft, false, true);
                    // The revision already identifies a first draft. Only a prior error or a legacy
                    // tombstone needs a separate settings record when a retry succeeds.
                    var hadNote = s.Note != EmptyNote;
                    s = s with { Current = draft, Note = EmptyNote };
                    if (hadNote) PutNote(db, book, lang, p.Id, s.Note);
                }
                else
                {
                    s = s with { Note = new(c, r.Error, Guid.NewGuid().ToString("N")) };
                    PutNote(db, book, lang, p.Id, s.Note);
                }
                saved.Add(s);
            }
            return saved;
        });
    }
}
