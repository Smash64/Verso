using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Verso.Core;

internal static class ParallelRepairChecks
{
    internal static void Run()
    {
        var workspace = Directory.CreateTempSubdirectory("verso-repair-").FullName;
        try
        {
            var store = new LocalStore(Path.Combine(workspace, "store"));
            var original = Path.Combine(workspace, "exercise.zh-Hans.epub");
            WriteReversedBook(original);
            var input = File.ReadAllBytes(original);
            var book = store.ImportBook(original);
            Require(book.SourceLanguage == "fr-FR" && book.ImportedTranslationLanguage == "zh-Hans" &&
                book.PreviousParallelSourceLanguage == "zh-Hans" && book.PreviousParallelTargetLanguage == "fr-FR",
                "the new parser identifies the misleading roles as French source and Chinese target");
            var paragraphs = book.Chapters[0].Paragraphs;
            var previous = store.ReadEdition(book.Id, "zh-Hans");
            Require(previous.Count == 4, "normal initial import only populates the corrected target");

            SimulateStoredLabels();
            var edited = new SavedParagraph(paragraphs[0].Id, paragraphs[0].CreatePlainDraft("我已经审校并改过这段译文。"),
                true, "manual", DateTimeOffset.UtcNow);
            store.SaveParagraph(book.Id, "fr-FR", edited);
            var correctDraft = new SavedParagraph(paragraphs[1].Id, paragraphs[1].CreatePlainDraft("此前正确保存的中文版本。"),
                true, "manual", DateTimeOffset.UtcNow);
            store.SaveParagraph(book.Id, "zh-Hans", correctDraft);
            var frenchDraft = new SavedParagraph(paragraphs[2].Id,
                paragraphs[2].CreatePlainDraft("Cette autre version française était écrite avec leurs notes, alors que chacun était encore dans la salle."),
                false, "machine:fixture", DateTimeOffset.UtcNow);
            store.SaveParagraph(book.Id, "fr-FR", frenchDraft);
            store.SaveSetting("cursor:" + book.Id, new { Language = "fr-FR", Chapter = book.Chapters[0].Id, Paragraph = paragraphs[0].Id });
            store.SaveSetting("jobs", new[] { new { Id = "completed-job", BookId = book.Id, Language = "fr-FR", State = "完成", Done = 1 } });

            var reopened = store.OpenBook(book.Id);
            var corrected = store.ReadEdition(book.Id, "zh-Hans");
            var unchanged = store.ReadEdition(book.Id, "fr-FR");
            Require(reopened.SourceLanguage == "fr-FR" && store.ListBooks().Single().SourceLanguage == "fr-FR" &&
                reopened.Chapters[0].Paragraphs.Select(p => (p.Id, p.Text)).SequenceEqual(paragraphs.Select(p => (p.Id, p.Text))),
                "repair updates both the stored and loaded source language without changing paragraph identity");
            Require(corrected.Count == 4 && corrected[edited.ParagraphId].Text == edited.Text && corrected[edited.ParagraphId].Reviewed &&
                store.ReadHistory(book.Id, "zh-Hans", edited.ParagraphId).Count == 2,
                "the imported revision and subsequent reviewed edit move together");
            Require(corrected[correctDraft.ParagraphId].Text == correctDraft.Text &&
                store.ReadEdition(book.Id, "zh-Hans-x-imported")[correctDraft.ParagraphId].Text == previous[correctDraft.ParagraphId].Text,
                "the existing correct draft wins on collision and the imported one stays separately accessible");
            Require(unchanged.Count == 1 && unchanged[frenchDraft.ParagraphId].Text == frenchDraft.Text &&
                store.ReadHistory(book.Id, "fr-FR", frenchDraft.ParagraphId).Count == 2 &&
                corrected[frenchDraft.ParagraphId].Text == previous[frenchDraft.ParagraphId].Text,
                "mixed histories remain intact and recover only the original imported text into the corrected target");
            Require(store.ReadSetting<JsonElement>("cursor:" + book.Id).GetProperty("Language").GetString() == "zh-Hans" &&
                store.ReadSetting<JsonElement>("jobs")[0].GetProperty("Language").GetString() == "fr-FR",
                "an affected reading cursor follows the recovered edition while the job is preserved");
            store.ImportBook(original);
            store.OpenBook(book.Id);
            Require(store.ReadHistory(book.Id, "zh-Hans", edited.ParagraphId).Count == 2 &&
                store.ListEditions(book.Id).SequenceEqual(["fr-FR", "zh-Hans", "zh-Hans-x-imported"]) &&
                File.ReadAllBytes(original).SequenceEqual(input) && File.ReadAllBytes(book.SourcePath).SequenceEqual(input),
                "reopening or importing again is idempotent and both EPUB files remain byte identical");

            // The screenshot's cursor can be on an unpaired heading while the surrounding text is mislabelled.
            var second = Path.Combine(workspace, "ordinary-repair.epub");
            WriteReversedBook(second);
            using (var zip = ZipFile.Open(second, ZipArchiveMode.Update)) zip.CreateEntry("second-edition.txt");
            book = store.ImportBook(second);
            SimulateStoredLabels();
            var heading = book.Chapters[0].Paragraphs[^1];
            store.SaveSetting("cursor:" + book.Id, new { Language = "fr-FR", Chapter = book.Chapters[0].Id, Paragraph = heading.Id });
            var reimported = store.ImportBook(second);
            Require(reimported.ImportedTranslationLanguage == "zh-Hans" && store.ReadEdition(book.Id, "fr-FR").Count == 0 &&
                store.ReadEdition(book.Id, "zh-Hans").Count == 4 &&
                store.ReadSetting<JsonElement>("cursor:" + book.Id).GetProperty("Language").GetString() == "zh-Hans",
                "ordinary reimport moves the former wrong-language edition and fixes a cursor on an untranslated heading");
            Console.WriteLine("Bilingual repair checks passed: wrong language, version history, collision, cursor and idempotence.");

            void SimulateStoredLabels()
            {
                using var db = new SqliteDatabase(Path.Combine(store.DataDirectory, "verso.db"));
                db.Transaction(() =>
                {
                    db.Execute("UPDATE books SET source_language = 'zh-Hans' WHERE id = ?;", book.Id);
                    db.Execute("UPDATE translations SET language = 'fr-FR' WHERE book_id = ?;", book.Id);
                    db.Execute("UPDATE revisions SET language = 'fr-FR' WHERE book_id = ?;", book.Id);
                    return true;
                });
            }
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static void WriteReversedBook(string path)
    {
        StorageChecks.MakeBook(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        var opf = Read("OEBPS/book.opf");
        opf.Descendants(XName.Get("language", "http://purl.org/dc/elements/1.1/")).First().Value = "zh-Hans";
        Write("OEBPS/book.opf", opf);

        var ns = XNamespace.Get("http://www.w3.org/1999/xhtml");
        var body = new XElement(ns + "body");
        for (var i = 0; i < 4; i++)
        {
            body.Add(new XElement(ns + "p", new XAttribute("class", "libyx-original"), new XAttribute("lang", "fr-FR"),
                $"Dans cette ville, elle était encore avec ceux qui étaient dans la maison, alors que leurs voisins attendaient dehors depuis longtemps. {i}"));
            body.Add(new XElement(ns + "p", new XAttribute("class", "libyx-translation"), new XAttribute("lang", "fr-FR"),
                $"在这座城市，她还和住在屋里的人在一起，而邻居们已经在门外等了很长时间。后来大家问起这件事，她又说了经过。{i}"));
        }
        body.Add(new XElement(ns + "h1", "Chapitre sans traduction"));
        Write("OEBPS/texte français.xhtml", new XDocument(new XElement(ns + "html",
            new XAttribute("lang", "fr-FR"), new XElement(ns + "head", new XElement(ns + "title", "Sample")), body)));
        return;

        XDocument Read(string name)
        {
            using var stream = zip.GetEntry(name)!.Open();
            return XDocument.Load(stream);
        }

        void Write(string name, XDocument document)
        {
            zip.GetEntry(name)!.Delete();
            using var stream = zip.CreateEntry(name).Open();
            document.Save(stream);
        }
    }

    private static void Require(bool valid, string description)
    {
        if (!valid) throw new InvalidOperationException("Bilingual repair check failed: " + description);
    }
}
