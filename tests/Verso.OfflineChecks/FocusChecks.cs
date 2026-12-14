using Verso.Core;

internal static class FocusChecks
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("VersoFocus-").FullName;
        try
        {
            var file = Path.Combine(root, "fixture.epub");
            StorageChecks.MakeBook(file);
            var store = new LocalStore(root);
            var book = store.ImportBook(file);
            var p = book.Chapters[0].Paragraphs[1];
            var other = book.Chapters[0].Paragraphs[0];
            const string lang = "zh-Hans";
            FocusSnapshot Read() => store.FocusRead(book.Id, lang, p.Id);
            FocusUndo Change(FocusAction op, string? text = null, bool merge = false) =>
                store.FocusChange(book.Id, lang, [new(p, op, text, Merge: merge)]);
            void Assert(bool value, string message) { if (!value) throw new Exception(message); }
            Assert(Read().Current == null, "new book");
            Change(FocusAction.Edit, p.Text);
            var state = FocusFacts.Get(p, Read().Current, new(), "fr", lang);
            Assert(state.Matches(2) && state.Matches(4) && !state.Matches(1), "echo overlaps review");
            Change(FocusAction.Edit, "手改");
            Change(FocusAction.Edit, "手改稿", true);
            Assert(Read().History.Count == 1 && Read().History[0].Text == p.Text, "merged editing session");
            var savedAt = Read().Current!.SavedAt;
            store.FocusResults(book.Id, lang, [new(p, new(p.Id, "备选", true, true), null, null)]);
            Change(FocusAction.Discard);
            Assert(Read().Current!.SavedAt == savedAt && Read().History.Count == 1 && Read().Note.Candidate == null,
                "discard must leave the current revision and its time intact");
            store.FocusResults(book.Id, lang, [new(p, new(p.Id, "候选", true, true), null, null)]);
            Assert(Read().Current!.Text == "手改稿" && Read().Note.Candidate != null, "late result");
            var keep = Change(FocusAction.Keep);
            Assert(Read().Current!.Origin == "keep-source" && Read().Note.Candidate == null, "keep clears pending");
            Assert(store.FocusUndoChange(keep) && Read().Note.Candidate != null, "undo keep");
            Change(FocusAction.Adopt, "采用");
            var before = Read();
            Assert(before.History[0].Text == "手改稿" && before.Note.Candidate == null, "adopt");
            var delete = Change(FocusAction.Delete, before.History[0].SavedAt.ToString("O"));
            Assert(Read().History.Count == before.History.Count - 1 && store.FocusUndoChange(delete), "delete undo");
            Change(FocusAction.Restore, Read().History[0].SavedAt.ToString("O"));
            Assert(Read().Current!.Text == "手改稿" && Read().History[0].Text == "采用", "swap");
            var review = Change(FocusAction.Review);
            Assert(Read().Current!.Reviewed && Read().History.Count == 0, "review");
            Assert(store.FocusUndoChange(review) && !Read().Current!.Reviewed && Read().History.Count > 0, "review undo");
            var batch = store.FocusChange(book.Id, lang, [new(p, FocusAction.Keep), new(other, FocusAction.Keep)]);
            Change(FocusAction.Edit, "后续修改");
            Assert(!store.FocusUndoChange(batch) && Read().Current!.Text == "后续修改", "stale undo");
            Assert(new LocalStore(root).ReadEdition(book.Id, lang)[p.Id].Text == "后续修改" && store.ReadEdition(book.Id, "en").Count == 0, "reopen");
            Change(FocusAction.Edit, "  ");
            Assert(Read().Current == null && Read().History[0].Text == "后续修改", "blank");
            Change(FocusAction.Keep);
            store.FocusResults(book.Id, lang, [new(p, new(p.Id, "NEVER_INCLUDE_THIS", true, true), null, null, true)]);
            var path = Path.Combine(root, "kept.epub");
            EpubService.Export(book, lang, path, store.ReadEdition(book.Id, lang));
            using (var archive = System.IO.Compression.ZipFile.OpenRead(path))
            {
                var entry = archive.Entries.Single(e => e.FullName.EndsWith("français.xhtml"));
                using var reader = new StreamReader(entry.Open());
                var xml = reader.ReadToEnd();
                Assert(!xml.Contains("NEVER_INCLUDE_THIS") && xml.Contains("en vérité") && xml.Contains("#note-1") &&
                    xml.Contains("footnote") && archive.Entries.Any(e => e.FullName.EndsWith("cover.png")), "keep original with footnote, image and no pending candidate");
            }
            Change(FocusAction.Discard);
            Change(FocusAction.Reopen);
            var expired = Change(FocusAction.Keep) with { Deadline = Environment.TickCount64 - 1 };
            Assert(!store.FocusUndoChange(expired), "expiry");
            var external = Change(FocusAction.Edit, "本地改动");
            store.SaveParagraph(book.Id, lang, new(p.Id, p.CreatePlainDraft("词汇表同步"), true, "manual", DateTimeOffset.UtcNow.AddSeconds(1)));
            Assert(!store.FocusUndoChange(external) && Read().Current!.Text == "词汇表同步", "external edit protection");
            try
            {
                store.FocusChange(book.Id, lang, [new(p, FocusAction.Edit, "失败的操作"), new(other, FocusAction.Edit, "\u0001")]);
                throw new Exception("invalid characters must fail");
            }
            catch (InvalidDataException) { }
            Assert(Read().Current!.Text == "词汇表同步", "rollback after failed save");
            Console.WriteLine("Focus transaction, filter, history and late result checks passed.");
        }
        finally { Directory.Delete(root, true); }
    }
}
