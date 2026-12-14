using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Verso.Core;

internal static class StorageChecks
{
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Html = "http://www.w3.org/1999/xhtml";

    internal static void Run()
    {
        var outputRoot = Environment.GetEnvironmentVariable("VERSO_CHECK_ROOT") ?? Path.GetTempPath();
        var work = Path.Combine(outputRoot, $"verso-storage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var source = Path.Combine(work, "E书籍文学与人文书库不是书名.epub");
            MakeBook(source);
            var data = Path.Combine(work, "store");
            var store = new LocalStore(data);
            var book = store.ImportBook(source);
            Check(EpubService.ReadCover(book.SourcePath)?.Length == 4, "cover uses the embedded EPUB manifest resource");
            Check(book.Title == "Le Temps retrouvé", "OPF title selected");
            Check(book.Chapters[0].Title == "Texte français", "EPUB nav and URI escaping");
            Check(book.Chapters.Count == 1 && book.Chapters[0].Paragraphs.Count == 3, "spine order and footnote text");
            Check(book.Bookmarks.Count == 2 && book.Bookmarks[1].Depth == 1 &&
                book.Bookmarks[1].ParagraphId == book.Chapters[0].Paragraphs[2].Id, "nested HTML and NCX bookmarks map to a fragment inside the same XHTML");
            Check(store.ListBooks().Count == 1 && store.ImportBook(source).Id == book.Id && store.ListBooks().Count == 1,
                "idempotent import");
            Check(book.SourcePath != source && File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(book.SourcePath)),
                "original copy is immutable");
            var paragraph = book.Chapters[0].Paragraphs[1];
            Check(paragraph.Text == "Avant-hier, en vérité, dans cette ville.", "protected note mark stayed out of request");
            Check(paragraph.TextRuns.Count == 3 && paragraph.TranslationSource.Contains("⟦R1⟧en vérité⟦R2⟧"),
                "inline structure in translation source");
            Check(paragraph.TryStructuredDraft("甲 ⟦R2⟧ 乙 ⟦R1⟧ 丙") is null, "out-of-order runs rejected");
            var date = DateTimeOffset.UtcNow;
            var draft = paragraph.TryStructuredDraft("前天，⟦R1⟧的确⟦R2⟧，就在这座城里。")!;
            var reviewed = new SavedParagraph(paragraph.Id, draft, true, "manual", date);
            var en = paragraph.TryStructuredDraft("The day before yesterday, ⟦R1⟧indeed⟦R2⟧, in this city.")!;

            store.SaveParagraph(book.Id, "zh-Hans", new SavedParagraph(paragraph.Id, paragraph.TextRuns, false, "translation", date));
            store.SaveParagraph(book.Id, "zh-Hans", reviewed);
            store.SaveParagraphs(book.Id, "zh-Hans",
                [new SavedParagraph(paragraph.Id, paragraph.TextRuns, false, "racing-job", date)], protectReviewed: true);
            Check(!store.TrySaveMissingParagraph(book.Id, "zh-Hans",
                new SavedParagraph(paragraph.Id, paragraph.TextRuns, false, "racing-job", date)), "checkpoint never overwrites a manual save");
            var observed = store.SaveMissingParagraphsAndRead(book.Id, "zh-Hans",
                [new SavedParagraph(paragraph.Id, paragraph.TextRuns, false, "racing-job", date)]);
            Check(observed.Single().Reviewed && store.ReadHistory(book.Id, "zh-Hans", paragraph.Id).Count == 2,
                "a manual save wins over an in-flight job and the live reader observes the manual version");
            var note = book.Chapters[0].Paragraphs[2];
            Check(note.Text == "Note originale.\nFin de la note." &&
                note.DisplayDraft(new SavedParagraph(note.Id, ["Note traduite.", "Fin."], false, "machine:test", date)) == "Note traduite.\nFin.",
                "explicit XHTML breaks are retained in the paired reader");
            var old = new SavedParagraph(paragraph.Id, ["Texte\r\n\r\n ", "français", "\n\n ici."], false, "machine:test", date);
            Check(paragraph.DisplayDraft(old) == "Texte français ici." && old.Text.Contains('\n'),
                "legacy model whitespace is repaired in the reader without writing the saved revision");
            Check(store.TrySaveMissingParagraph(book.Id, "zh-Hans",
                new SavedParagraph(note.Id, note.TextRuns, true, "keep-source", date)), "checkpoint wrote a missing paragraph");
            Throws<InvalidDataException>(() => store.SaveParagraph(book.Id, "zh-Hans",
                reviewed with { TextRuns = ["坏\u0001字符", "", ""] }));
            store.SaveParagraph(book.Id, "en", new SavedParagraph(paragraph.Id, en, true, "manual", date));
            Throws<InvalidDataException>(() => store.SaveParagraphs(book.Id, "zh-Hans",
                [reviewed with { Origin = "to-be-rolled-back" }, reviewed with { ParagraphId = "unmatched" }]));
            store.SaveSetting("demo", new TestSetting("fr", 7));
            var reopened = new LocalStore(data);
            var loaded = reopened.OpenBook(book.Id);
            var zhEdition = reopened.ReadEdition(loaded.Id, "zh-hans");
            Check(loaded.Chapters[0].Paragraphs[1].Id == paragraph.Id, "stable paragraph after source reopen");
            Check(zhEdition[paragraph.Id].Reviewed && zhEdition[paragraph.Id].Text == "前天，的确，就在这座城里。" &&
                zhEdition[paragraph.Id].Origin == "manual", "durable review and transaction rollback");
            Check(reopened.ReadHistory(book.Id, "zh-Hans", paragraph.Id).Count == 2 &&
                reopened.ListEditions(book.Id).SequenceEqual(["en", "zh-Hans"]), "revision history and separate language editions");
            Check(reopened.ListEditionProgress().Any(item => item.Language == "zh-Hans" && item.Saved == 2 && item.Total == 3),
                "book library reads progress and totals from the saved edition");
            Check(reopened.ReadSetting<TestSetting>("demo") == new TestSetting("fr", 7), "reopened settings");
            CheckModelCheckpoints(reopened, loaded);
            var saveFolder = Path.Combine(work, "任意位置", "译文");
            Directory.CreateDirectory(saveFolder);
            var suggested = EpubService.SuggestedFileName(loaded, "zh-Hans");
            Check(suggested == "Le Temps retrouvé (zh-Hans).epub", "basename and language suffix");
            var zhPath = Path.Combine(saveFolder, suggested);
            var enPath = Path.Combine(saveFolder, EpubService.SuggestedFileName(loaded, "en"));
            var parallelPath = Path.Combine(saveFolder, EpubService.SuggestedFileName(loaded, "zh-Hans", true));
            Throws<IOException>(() => EpubService.Export(book, "zh-Hans", source, zhEdition));
            EpubService.Export(loaded, "zh-Hans", zhPath, zhEdition, bookmarkTranslations: new Dictionary<string, string>
            {
                [loaded.Bookmarks[0].Id] = "法语正文",
                [loaded.Bookmarks[1].Id] = "注释"
            });
            EpubService.Export(loaded, "en", enPath, reopened.ReadEdition(book.Id, "en"));
            EpubService.Export(loaded, "zh-Hans", parallelPath, zhEdition, bilingual: true);
            var reversedPath = Path.Combine(saveFolder, "译文为主.epub");
            EpubService.Export(loaded, "zh-Hans", reversedPath, zhEdition, new EpubExportOptions(true, false, true, true));
            CheckParallelLayout(parallelPath, translationFirst: false);
            CheckParallelLayout(reversedPath, translationFirst: true);
            var rtlPath = Path.Combine(saveFolder, "direction.epub");
            EpubService.Export(loaded, "ar", rtlPath, new Dictionary<string, SavedParagraph>
            {
                [paragraph.Id] = reviewed with { TextRuns = paragraph.CreatePlainDraft("عدت إلى هذه المدينة أول أمس.") }
            }, new EpubExportOptions(Bilingual: true, OriginalFirst: false));
            using (var rtl = ZipFile.OpenRead(rtlPath))
            {
                var directions = Read(rtl, "OEBPS/texte français.xhtml").Descendants(Html + "span")
                    .Single(element => (string?)element.Attribute("class") == "verso-parallel-pair").Elements(Html + "span")
                    .Select(element => ((string?)element.Attribute("lang"), (string?)element.Attribute("dir")));
                Check(directions.SequenceEqual([("ar", "rtl"), ("fr", "ltr")]), "each language retains its own direction");
            }
            var zhId = CheckExport(zhPath, "zh-Hans", "的确", bilingual: false);
            var enId = CheckExport(enPath, "en", "indeed", bilingual: false);
            var parallelId = CheckExport(parallelPath, "zh-Hans", "的确", bilingual: true);
            using (var translated = ZipFile.OpenRead(zhPath))
            {
                var toc = Read(translated, "OEBPS/toc.xhtml");
                var links = toc.Descendants(Html + "a").ToArray();
                Check(links[1].Value == "注释" && links[1].Attribute("href")?.Value.EndsWith("#note-1") == true,
                    "translated EPUB 3 bookmark preserves its target");
                var ncx = Read(translated, "OEBPS/toc.ncx");
                Check(ncx.Descendants().Where(node => node.Name.LocalName == "text").Any(node => node.Value == "注释"),
                    "translated EPUB 2 NCX bookmark mirrors its EPUB 3 entry");
            }
            Check(new[] { zhId, enId, parallelId, "urn:isbn:9781234567890" }.Distinct().Count() == 4,
                "distinct IDs per language, mode and source");
            EpubService.Export(loaded, "zh-Hans", zhPath, zhEdition);
            Check(CheckExport(zhPath, "zh-Hans", "的确", false) == zhId, "stable ID across exports");
            var calibre = Environment.GetEnvironmentVariable("VERSO_CALIBREDB");
            if (!string.IsNullOrWhiteSpace(calibre)) VerifyCalibre(calibre, work, source, zhPath, enPath, parallelPath);
            Console.WriteLine("EPUB import, durable edits, metadata and export checks passed.");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static void CheckParallelLayout(string path, bool translationFirst)
    {
        using var zip = ZipFile.OpenRead(path);
        var chapter = Read(zip, "OEBPS/texte français.xhtml");
        var block = chapter.Descendants(Html + "p").Single(node => node.Value.Contains("Avant-hier", StringComparison.Ordinal));
        var pair = block.Elements(Html + "span").Single(element => (string?)element.Attribute("class") == "verso-parallel-pair");
        var spans = pair.Elements(Html + "span").ToArray();
        Check(pair.Elements().Select(element => element.Name.LocalName).SequenceEqual(["span", "br", "span"]),
            "a line break keeps the two passages separate even without publisher CSS");
        Check(spans.Length == 2 && (string?)spans[0].Attribute("lang") == (translationFirst ? "zh-Hans" : "fr") &&
            (string?)spans[1].Attribute("lang") == (translationFirst ? "fr" : "zh-Hans") &&
            (string?)spans[0].Attribute(XNamespace.Xml + "lang") == (string?)spans[0].Attribute("lang") &&
            ((string?)spans[1].Attribute("class"))?.Contains("verso-parallel-comparison", StringComparison.Ordinal) == true,
            "visual XHTML order, comparison role and language tags agree");
        var css = chapter.Descendants(Html + "style").Single(node => node.Value.Contains("Verso parallel edition", StringComparison.Ordinal)).Value;
        Check(css.Contains("Source Han Serif SC", StringComparison.Ordinal) && css.Contains("Georgia", StringComparison.Ordinal),
            "bilingual EPUB has separate Chinese and European print font stacks");
        Check(css.Contains("font-size:inherit", StringComparison.Ordinal) && css.Contains("color:inherit", StringComparison.Ordinal) &&
            css.Contains("font-size:0.9em", StringComparison.Ordinal) == translationFirst &&
            css.Contains("opacity:0.82", StringComparison.Ordinal) == translationFirst,
            "only explicitly selected optional settings change comparison size or color");
    }

    private static void CheckModelCheckpoints(LocalStore store, BookDocument book)
    {
        var drafts = book.Chapters.SelectMany(chapter => chapter.Paragraphs).Select(paragraph =>
            new SavedParagraph(paragraph.Id, paragraph.TextRuns.Select(value => "译文 " + value).ToArray(),
                false, "machine:test", DateTimeOffset.UnixEpoch)).ToArray();
        var manual = drafts[0] with { TextRuns = ["人工定稿"], Origin = "manual", Reviewed = true };
        store.SaveParagraph(book.Id, "es", manual);
        Throws<InvalidDataException>(() => store.SaveMissingParagraphs(book.Id, "es",
            [drafts[1], drafts[2] with { ParagraphId = "unmatched" }]));
        Check(store.ReadEdition(book.Id, "es").Count == 1 && store.ReadHistory(book.Id, "es", drafts[1].ParagraphId).Count == 0,
            "a malformed checkpoint rolls back both current drafts and revision history");
        var counts = new int[2];
        Parallel.For(0, counts.Length, i => counts[i] = store.SaveMissingParagraphs(book.Id, "ES", [.. drafts, drafts[1]]));
        Check(counts.Sum() == 2 && drafts.All(p => store.ReadHistory(book.Id, "es", p.ParagraphId).Count == 1) &&
            store.ReadEdition(book.Id, "es")[manual.ParagraphId].Text == "人工定稿",
            "overlapping batch checkpoints keep the manual revision and write each remaining paragraph once");
        Check(store.ReadSavedParagraphIds(book.Id, "eS").SetEquals(drafts.Select(p => p.ParagraphId)) &&
            store.ReadSavedParagraphIds(book.Id, "en").Count == 1 && store.ReadSavedParagraphIds(book.Id, "it").Count == 0,
            "checkpoint reconciliation includes manual saves and isolates editions");

        // The Windows desktop test executable links this file for the EPUB fixture only.
#if !WINDOWS
        // Simulate pre-0.1.7 JSON. A retry or save of identical text must not create a new revision.
        using var db = new SqliteDatabase(Path.Combine(store.DataDirectory, "verso.db"));
        db.Execute("UPDATE translations SET text_runs = ? WHERE book_id = ? AND language = ? AND paragraph_id = ?;",
            JsonSerializer.Serialize(manual.TextRuns), book.Id, "es", manual.ParagraphId);
        store.SaveParagraph(book.Id, "es", manual);
        Check(store.ReadHistory(book.Id, "es", manual.ParagraphId).Count == 1 &&
            store.ReadEdition(book.Id, "es")[manual.ParagraphId].Text == manual.Text, "legacy escaped Unicode round-trip");
#endif
    }

    private static string CheckExport(string path, string target, string emphasized, bool bilingual)
    {
        var zipBytes = File.ReadAllBytes(path);
        Check(BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(8, 2)) == 0 &&
            System.Text.Encoding.ASCII.GetString(zipBytes, 30, 8) == "mimetype", "EPUB stored mimetype first");
        using var zip = ZipFile.OpenRead(path);
        Check(zip.GetEntry("OEBPS/cover.png")?.Length == 4 && zip.GetEntry("OEBPS/toc.xhtml") is not null,
            "media and nav preserved");
        var chapter = Read(zip, "OEBPS/texte français.xhtml");
        Check(chapter.Descendants(Html + "em").Any(node => node.Value == emphasized), "translated emphasis preserved");
        Check(chapter.Descendants(Html + "a").Single().Attribute("href")?.Value == "#note-1", "note linkage preserved");
        Check(chapter.Descendants(Html + "aside").Single().Attribute("id")?.Value == "note-1", "stable note anchor");
        Check(chapter.Descendants(Html + "p").Any(node => node.Value.Contains("Avant-hier", StringComparison.Ordinal)) == bilingual,
            "parallel and translation-only content");
        var metadata = Read(zip, "OEBPS/book.opf");
        Check(metadata.Descendants(Dc + "creator").Single().Value == "Marcel Proust", "author unchanged");
        Check(metadata.Descendants(Dc + "language").First().Value == target, "target language metadata");
        Check(metadata.Descendants(Dc + "title").First().Value == (bilingual ?
            $"Le Temps retrouvé ({target}, 双语)" : $"Le Temps retrouvé ({target})"), "edition title metadata");
        Check(metadata.Root?.Attribute("unique-identifier")?.Value == "verso-edition", "package identity points at translated edition");
        return metadata.Descendants(Dc + "identifier").Single().Value;
    }

    private static void VerifyCalibre(string calibre, string work, params string[] books)
    {
        var library = Path.Combine(work, "calibre");
        Directory.CreateDirectory(library);
        RunCalibre(["add", "--with-library", library, .. books]);
        using var entries = JsonDocument.Parse(RunCalibre(["list", "--with-library", library, "--fields", "id,title",
            "--for-machine"]));
        var titles = entries.RootElement.EnumerateArray().Select(row => row.GetProperty("title").GetString()).ToHashSet();
        Check(titles.SetEquals(["Le Temps retrouvé", "Le Temps retrouvé (zh-Hans)", "Le Temps retrouvé (en)", "Le Temps retrouvé (zh-Hans, 双语)"]),
            "Calibre created distinct source, translation and bilingual records");
        Console.WriteLine("Calibre import check passed (source, two translation editions and a bilingual EPUB).");

        string RunCalibre(IEnumerable<string> arguments)
        {
            var options = new ProcessStartInfo(calibre) { RedirectStandardOutput = true, RedirectStandardError = true };
            options.Environment["PYTHONIOENCODING"] = "utf-8";
            options.Environment["CALIBRE_CONFIG_DIRECTORY"] = Path.Combine(work, "calibre-config");
            foreach (var argument in arguments) options.ArgumentList.Add(argument);
            using var process = Process.Start(options) ?? throw new InvalidOperationException("Calibre did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000))
            {
                process.Kill(entireProcessTree: true);
                throw new InvalidOperationException("Calibre check timed out.");
            }
            if (process.ExitCode != 0) throw new InvalidOperationException($"Calibre check failed: {error.GetAwaiter().GetResult()}");
            return output.GetAwaiter().GetResult();
        }
    }

    internal static void MakeBook(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open()))
            writer.Write("application/epub+zip");
        Write("META-INF/container.xml",
            """
            <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0">
              <rootfiles><rootfile full-path="OEBPS/book.opf" media-type="application/oebps-package+xml"/></rootfiles>
            </container>
            """);
        Write("OEBPS/book.opf",
            """
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="original">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title id="title">Le Temps retrouvé</dc:title>
                <dc:creator>Marcel Proust</dc:creator>
                <dc:language>fr</dc:language>
                <dc:identifier id="original">urn:isbn:9781234567890</dc:identifier>
                <meta property="dcterms:modified">2025-01-01T00:00:00Z</meta>
              </metadata>
              <manifest>
                <item id="nav" href="toc.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
                <item id="chapter" href="texte%20fran%C3%A7ais.xhtml" media-type="application/xhtml+xml"/>
                <item id="cover" href="cover.png" media-type="image/png" properties="cover-image"/>
              </manifest>
              <spine toc="ncx"><itemref idref="chapter"/></spine>
            </package>
            """);
        Write("OEBPS/toc.xhtml",
            """
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="fr">
              <head><title>Sommaire</title></head>
              <body><nav epub:type="toc"><ol><li><a href="texte%20fran%C3%A7ais.xhtml#start">Texte français</a>
                <ol><li><a href="texte%20fran%C3%A7ais.xhtml#note-1">Notes</a></li></ol>
              </li></ol></nav></body>
            </html>
            """);
        Write("OEBPS/toc.ncx",
            """
            <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
              <navMap><navPoint id="start" playOrder="1"><navLabel><text>Texte français</text></navLabel>
              <content src="texte%20fran%C3%A7ais.xhtml#start"/>
              <navPoint id="notes" playOrder="2"><navLabel><text>Notes</text></navLabel>
              <content src="texte%20fran%C3%A7ais.xhtml#note-1"/></navPoint></navPoint></navMap>
            </ncx>
            """);
        Write("OEBPS/texte français.xhtml",
            """
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="fr" xml:lang="fr">
              <head><title>Texte</title></head>
              <body>
                <h1 id="start">Chapitre premier</h1>
                <p>Avant-hier, <em>en vérité</em>, dans cette ville.<a href="#note-1" epub:type="noteref">1</a></p>
                <aside id="note-1" epub:type="footnote"><p>Note originale.<br/>Fin de la note.</p></aside>
              </body>
            </html>
            """);
        using var image = zip.CreateEntry("OEBPS/cover.png").Open();
        image.Write([137, 80, 78, 71]);
        return;

        void Write(string name, string value)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(value);
        }
    }

    private static XDocument Read(ZipArchive zip, string path)
    {
        using var entry = zip.GetEntry(path)!.Open();
        return XDocument.Load(entry);
    }

    private static void Check(bool actual, string description)
    {
        if (!actual) throw new InvalidOperationException($"Check failed: {description}");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed record TestSetting(string Language, int Number);
}
