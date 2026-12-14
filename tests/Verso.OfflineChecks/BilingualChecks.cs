using System.IO.Compression;
using System.Xml.Linq;
using Verso.Core;

internal static class BilingualChecks
{
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private const string Chapter = "OEBPS/texte français.xhtml";
    private const string Original = "Au bord de la rivière.";
    private const string Translation = "就在河畔。";

    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("verso-parallel-checks-");
        try
        {
            var store = new LocalStore(Path.Combine(root.FullName, "db"));
            var newPath = Fixture("verso.epub", $"""
                <h1 id="start"><span class="verso-parallel-translation" lang="zh-Hans">河流</span><span class="verso-parallel-source" lang="fr">Rivière</span></h1>
                <p><span class="verso-parallel-translation" lang="zh-Hans">就在<em>河畔</em>。</span><span class="verso-parallel-source" lang="fr">Au bord de <em>la rivière</em>.</span></p>
                <p id="note-1">Texte sans traduction.</p>
                """, "zh-Hans", "fr");
            var book = store.ImportBook(newPath);
            CheckEdition(book, "fr", "zh-Hans", paragraphs: 3, saved: 2);
            var paragraph = book.Chapters.Single().Paragraphs[1];
            var draft = store.ReadEdition(book.Id, "zh-Hans")[paragraph.Id];
            Check(draft.Origin == "imported-epub" && draft.TextRuns.SequenceEqual(new[] { "就在", "河畔", "。" }),
                "translated-first export retains original semantics and translates corresponding inline emphasis");
            Check(store.OpenBook(book.Id).ImportedTranslationLanguage == "zh-Hans", "edition recognized after restarting");
            store.SaveParagraph(book.Id, "zh-Hans", draft with { TextRuns = ["在", "河岸", "旁。"], Origin = "manual" });
            store.ImportBook(newPath);
            Check(store.ReadEdition(book.Id, "zh-Hans")[paragraph.Id].Text == "在河岸旁。" &&
                store.ReadHistory(book.Id, "zh-Hans", paragraph.Id).Count == 2, "reimport preserves edits and revision history");

            var mono = Path.Combine(root.FullName, "mono.epub");
            EpubService.Export(book, "zh-Hans", mono, store.ReadEdition(book.Id, "zh-Hans"));
            using (var zip = ZipFile.OpenRead(mono))
            {
                var chapter = ReadEntry(zip, Chapter);
                Check(!chapter.Descendants().Any(node => (string?)node.Attribute("class") is
                    "verso-parallel-translation" or "verso-parallel-source") && chapter.Root!.Value.Contains("在河岸旁。") &&
                    !chapter.Root.Value.Contains(Original, StringComparison.Ordinal),
                    "monolingual re-export strips the old comparison and uses edited text");
            }
            var reexport = Path.Combine(root.FullName, "reexport.epub");
            EpubService.Export(book, "zh-Hans", reexport, store.ReadEdition(book.Id, "zh-Hans"), true);
            CheckEdition(store.ImportBook(reexport), "fr", "zh-Hans", paragraphs: 3, saved: 2);

            var wrappedPath = Fixture("wrapped.epub", """
                <p id="start"><span class="verso-parallel-pair"><span class="verso-parallel-translation" lang="en-AU">By the river.</span><br class="verso-parallel-separator"/><span class="verso-parallel-source" lang="fr">Au bord de la rivière.</span></span></p>
                """, "en-AU", "fr");
            var wrapped = store.ImportBook(wrappedPath);
            CheckEdition(wrapped, "fr", "en-AU");
            Check(wrapped.Chapters[0].Paragraphs[0].HardBreaks is null &&
                store.ReadEdition(wrapped.Id, "en-AU").Values.Single().Text == "By the river.",
                "the exported separator is never imported as a book line break");

            var legacyPath = Fixture("legacy.epub", $"""
                <p id="start">{Original}<span class="verso-parallel-translation" lang="zh-Hans">{Translation}</span></p>
                """, "zh-Hans", "fr");
            CheckEdition(store.ImportBook(legacyPath), "fr", "zh-Hans");

            var libyxPath = Fixture("libyx.epub", $"""
                <p class="libyx-translation" id="start">{Translation}</p>
                <p class="libyx-original">Au <em>bord de la</em> rivière.</p>
                <p class="libyx-original" id="note-1" data-epyx-untranslated="true">Texte sans traduction.</p>
                """, "zh-Hans");
            var libyx = store.ImportBook(libyxPath);
            CheckEdition(libyx, "fr", "zh-Hans", paragraphs: 2);
            Check(libyx.Bookmarks[0].ParagraphId == libyx.Chapters[0].Paragraphs[0].Id &&
                  libyx.Bookmarks[1].ParagraphId == libyx.Chapters[0].Paragraphs[1].Id, "Libyx translated and untranslated anchors map to original");
            Check(store.ReadEdition(libyx.Id, "zh-Hans").Values.Single().Text == Translation,
                "external counterparts with different inline runs preserve the text");
            var unlabelled = FixtureWithRoot("libyx-unlabelled.epub", "zh-CN", """
                <p class="libyx-original">Dans cette ville, elle avait encore des lettres avec elle, alors que leurs amis étaient ailleurs.</p>
                <p class="libyx-translation">她还带着过去写给朋友的书信，在这座城里等了很久。</p>
                <p class="libyx-original">Depuis le matin, chacun se demandait pourquoi ils étaient encore dans cette maison, avec laquelle ils avaient peu de liens.</p>
                <p class="libyx-translation">从早上开始，每个人都在想，为什么他们还留在这间房里。</p>
                """, "zh-CN");
            var unlabelledImport = store.ImportBook(unlabelled);
            Check(unlabelledImport.SourceLanguage == "fr" && unlabelledImport.ImportedTranslationLanguage == "zh-CN" &&
                store.ReadEdition(unlabelledImport.Id, "zh-CN").Count == 2,
                "Libyx role markers and language evidence infer the source while preserving the exact declared target code");
            const string frenchProse = "Dans cette ville, elle avait encore les lettres avec elle. Alors que leurs amis étaient ailleurs, chaque voisin se demandait depuis quand ils étaient dans cette maison et lorsque les portes seraient enfin ouvertes.";
            const string chineseProse = "在这座安静的城市里，她还带着朋友从远方写给自己的书信。清晨到来的时候，街坊们一边朝窗外张望，一边想着院里的大门什么时候会打开。那些远行的人尚未归来，大家决定在老屋里等到天黑。";
            var staleLibyx = store.ImportBook(FixtureWithRoot("libyx-mistagged.epub", "zh-Hans", $"""
                <p class="libyx-original" lang="fr-FR">{frenchProse}</p>
                <p class="libyx-translation" lang="fr-FR" id="start">{chineseProse}</p>
                """, "zh-Hans"));
            Check(staleLibyx.SourceLanguage == "fr-FR" && staleLibyx.ImportedTranslationLanguage == "zh-Hans" &&
                staleLibyx.PreviousParallelSourceLanguage == "zh-Hans" && staleLibyx.PreviousParallelTargetLanguage == "fr-FR" &&
                staleLibyx.Chapters[0].Paragraphs.Single().Text == frenchProse &&
                store.ReadEdition(staleLibyx.Id, "zh-Hans").Values.Single().Text == chineseProse,
                "stale Libyx paragraph lang values cannot reverse a French original and a Chinese translation");
            var staleReexport = store.ImportBook(FixtureWithRoot("verso-mistagged.epub", "zh-Hans", $"""
                <p id="start"><span class="verso-parallel-translation" xml:lang="fr-FR">{chineseProse}</span><span class="verso-parallel-source" xml:lang="zh-Hans">{frenchProse}</span></p>
                """, "fr-FR", "zh-Hans"));
            Check(staleReexport.SourceLanguage == "fr-FR" && staleReexport.ImportedTranslationLanguage == "zh-Hans" &&
                staleReexport.PreviousParallelTargetLanguage == "fr-FR" &&
                staleReexport.Chapters[0].Paragraphs.Single().Id == staleLibyx.Chapters[0].Paragraphs.Single().Id &&
                store.ReadEdition(staleReexport.Id, "zh-Hans").Values.Single().Text == chineseProse,
                "role-level evidence also repairs a re-export with reversed labels, preserving paragraph ID and content");
            var shortLabels = store.ImportBook(Fixture("short-mistagged.epub", $"""
                <p id="start"><span class="verso-parallel-translation" xml:lang="fr-FR">{Translation}</span><span class="verso-parallel-source" xml:lang="zh-Hans">Rome</span></p>
                """, "fr-FR", "zh-Hans"));
            Check(shortLabels.ImportedTranslationLanguage == "fr-FR" && shortLabels.PreviousParallelTargetLanguage is null,
                "a stray name or brief foreign quotation cannot replace declared language labels");
            var noMetadata = FixtureWithRoot("no-languages.epub", "und", """
                <p class="parallel-source">She knew that the others were already waiting and that they would be there with their children.</p>
                <p class="parallel-translation">Βρισκόταν εκεί και ήξερε ότι οι υπόλοιποι περίμεναν ήδη τα παιδιά τους.</p>
                """);
            var inferred = store.ImportBook(noMetadata);
            Check(inferred.SourceLanguage == "en" && inferred.ImportedTranslationLanguage == "el" &&
                store.ReadEdition(inferred.Id, "el").Count == 1,
                "without metadata, strong language and script evidence preserves the unsupported Greek translation");
            var unclear = FixtureWithRoot("ambiguous-languages.epub", "und", """
                <p class="parallel-source">Rome</p><p class="parallel-translation">Roma</p>
                """);
            var ambiguous = store.ImportBook(unclear);
            Check(ambiguous.SourceLanguage == "und" && ambiguous.ImportedTranslationLanguage == "und" &&
                store.ReadEdition(ambiguous.Id, "und").Values.Single().Text == "Roma",
                "ambiguous short samples remain in the Other language edition");
            var weaklyMarked = Fixture("languages.epub", $"""
                <div><p xml:lang="fr">{Original}</p><p lang="zh-Hans">{Translation}</p>
                <p lang="fr">Les arbres se réveillent.</p><p xml:lang="zh-Hans">树木苏醒了。</p></div>
                """, "fr", "zh-Hans");
            CheckEdition(store.ImportBook(weaklyMarked), "fr", "zh-Hans", paragraphs: 2, saved: 2);
            var ordinary = Fixture("ordinary.epub", $"""
                <p lang="fr">{Original}</p><p lang="zh-Hans">引用片段。</p><p>On continue le récit.</p>
                """, "fr", "zh-Hans");
            var mixedQuote = store.ImportBook(ordinary);
            Check(mixedQuote.ImportedTranslationLanguage is null && mixedQuote.Chapters[0].Paragraphs.Count == 3,
                "a single foreign-language quotation and multiple metadata languages do not split a book");

            var safeOld = Fixture("safe-old.epub", $"""
                <p id="start">{Original}<span class="verso-parallel-translation" lang="zh-Hans">{Translation}</span></p>
                <p>Ancienne importation sans travaux.</p>
                """, "zh-Hans", "fr");
            RegisterLegacy(safeOld);
            CheckEdition(store.ImportBook(safeOld), "fr", "zh-Hans", paragraphs: 2);
            var editedOld = Fixture("edited-old.epub", $"""
                <p id="start">{Original}<span class="verso-parallel-translation" lang="zh-Hans">{Translation}</span></p>
                <p>Ancienne importation avec modifications.</p>
                """, "zh-Hans", "fr");
            var oldDocument = RegisterLegacy(editedOld);
            var oldParagraph = oldDocument.Chapters[0].Paragraphs[0];
            store.SaveParagraph(oldDocument.Id, "en", new SavedParagraph(oldParagraph.Id,
                oldParagraph.CreatePlainDraft("Preserved human revision"), true, "manual", DateTimeOffset.UtcNow));
            Check(store.ImportBook(editedOld).ImportedTranslationLanguage is null &&
                  store.OpenBook(oldDocument.Id).Chapters[0].Paragraphs[0].Text.Contains(Translation) &&
                  store.ReadHistory(oldDocument.Id, "en", oldParagraph.Id).Single().Text == "Preserved human revision",
                "legacy registrations with edits retain the original index and history");

            Console.WriteLine("Bilingual checks passed: role order, legacy Verso, Libyx, tagged pairs, quotation safety, re-export and durable edits.");

            void CheckEdition(BookDocument document, string source, string target, int paragraphs = 1, int saved = 1)
            {
                Check(document.SourceLanguage == source && document.ImportedTranslationLanguage == target,
                    $"edition language roles ({document.SourceLanguage}, {document.ImportedTranslationLanguage})");
                Check(document.Chapters.Single().Paragraphs.Count == paragraphs &&
                    store.ReadEdition(document.Id, target).Count == saved, "parallel source rows and saved comparison count");
                Check(document.Chapters[0].Paragraphs.Any(row => row.Text == Original) &&
                    document.Chapters[0].Paragraphs.All(row => !row.Text.Contains(Translation, StringComparison.Ordinal)),
                    "source column contains original text instead of the combined excerpt");
            }

            string Fixture(string name, string body, params string[] languages) => FixtureWithRoot(name, "fr", body, languages);

            string FixtureWithRoot(string name, string rootLanguage, string body, params string[] languages)
            {
                var path = Path.Combine(root.FullName, name);
                StorageChecks.MakeBook(path);
                using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
                zip.GetEntry(Chapter)!.Delete();
                using (var writer = new StreamWriter(zip.CreateEntry(Chapter).Open()))
                    writer.Write($"""<html xmlns="http://www.w3.org/1999/xhtml" lang="{rootLanguage}"><head><title>Texte</title></head><body>{body}</body></html>""");
                const string opf = "OEBPS/book.opf";
                var package = ReadEntry(zip, opf);
                package.Descendants(Dc + "language").Remove();
                var metadata = package.Root!.Elements().Single(element => element.Name.LocalName == "metadata");
                foreach (var language in languages) metadata.Add(new XElement(Dc + "language", language));
                zip.GetEntry(opf)!.Delete();
                using var output = zip.CreateEntry(opf).Open();
                package.Save(output);
                return path;
            }

            BookDocument RegisterLegacy(string file)
            {
                var previous = EpubService.Import(file, "Existing registration", detectBilingual: false);
                var snapshot = Path.Combine(store.DataDirectory, "books", previous.Id + ".epub");
                File.Copy(file, snapshot);
                using var db = new SqliteDatabase(Path.Combine(store.DataDirectory, "verso.db"));
                db.Execute("""
                    INSERT INTO books (id, source_path, original_path, title, author, source_language, imported_at)
                    VALUES (?, ?, ?, ?, ?, ?, ?);
                    """, previous.Id, snapshot, file, previous.Title, previous.Author, previous.SourceLanguage, DateTimeOffset.UtcNow.ToString("O"));
                foreach (var block in previous.Chapters.SelectMany(chapter => chapter.Paragraphs))
                    db.Execute("INSERT INTO book_paragraphs (book_id, paragraph_id, run_count) VALUES (?, ?, ?);",
                        previous.Id, block.Id, block.TextRuns.Count);
                return previous;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static XDocument ReadEntry(ZipArchive zip, string name)
    {
        using var file = zip.GetEntry(name)!.Open();
        return XDocument.Load(file);
    }

    private static void Check(bool valid, string condition)
    {
        if (!valid) throw new InvalidOperationException("Bilingual check failed: " + condition);
    }
}
