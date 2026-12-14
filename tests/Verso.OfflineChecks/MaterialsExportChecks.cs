using System.IO.Compression;
using System.Xml.Linq;
using Verso.Core;

internal static class MaterialsExportChecks
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("verso-edition-").FullName;
        try
        {
            var input = Path.Combine(root, "book.epub");
            StorageChecks.MakeBook(input);
            var store = new LocalStore(Path.Combine(root, "workspace"));
            var book = store.ImportBook(input);
            var p = book.Chapters[0].Paragraphs[1];
            var old = new SavedParagraph(p.Id, new[] { "来到古", "城", "，古城的古城人。" }, true, "manual", DateTimeOffset.UtcNow);
            store.SaveParagraph(book.Id, "zh-Hans", old);
            store.SaveParagraph(book.Id, "ja", old);
            var materialKey = $"material:{book.Id}:zh-hans";
            store.SaveSetting(materialKey, "previous");
            var moved = Path.Combine(store.DataDirectory, "Materials");
            var mirrorFile = Path.Combine(moved, "Verso-Materials.db");
            Require(File.Exists(mirrorFile), "automatic material folder");
            store.SaveSetting("material-folder", Path.Combine(root, "offline"));
            File.Delete(mirrorFile);
            store = new LocalStore(store.DataDirectory);
            using (var rebuilt = new SqliteDatabase(mirrorFile))
                Require(store.ReadSetting<string>("material-folder") == null &&
                    rebuilt.Query("SELECT value FROM verso_materials WHERE key=?;", r => r.Text(0), materialKey).Single() == "\"previous\"",
                    "automatic backfill without legacy disk");
            var revised = store.SaveBookMaterial(book, "zh-Hans", "new", new GlossaryRevision([
                new("ville", "古城", "旧都"), new("ville", "古城人", "古城人")]));
            Require(revised.Single().Text == "来到旧都，旧都的古城人。" && revised[0].TextRuns[2] == "，旧都的古城人。",
                "term feedback spans inline styles and protects longer spellings");
            var reopened = new LocalStore(store.DataDirectory);
            Require(reopened.MaterialDirectory == moved && File.Exists(Path.Combine(moved, "Verso-Materials.db")) &&
                reopened.ReadHistory(book.Id, "zh-Hans", p.Id).Count == 2 && reopened.ReadEdition(book.Id, "ja")[p.Id].Text == old.Text &&
                reopened.ReadSetting<string>(materialKey) == "new", "terminology feedback is durable, versioned, edition-specific and mirrored to the selected folder");
            using (var mirror = new SqliteDatabase(Path.Combine(moved, "Verso-Materials.db")))
                Require(mirror.Query("SELECT value FROM verso_materials WHERE key=?;", row => row.Text(0), materialKey).Single() == "\"new\"",
                    "the selected folder contains the updated material data");
            var location = new WorkspaceLocation(store.DataDirectory);
            location.Schedule(root, true);
            location.Cancel();
            Require(location.Pending == null && location.Current == store.DataDirectory, "cancel workspace move");
            location.Schedule(root, false);
            store.SaveSetting("late-progress", 37);
            var target = Path.Combine(root, "Verso-Data");
            Directory.CreateDirectory(target);
            Require(location.ApplyPending() != null && location.Current == store.DataDirectory, "never overwrite existing location");
            Directory.Delete(target);
            var warning = location.ApplyPending();
            Require(warning == null, warning ?? "move completed");
            var relocated = new LocalStore(location.Current);
            Require(relocated.DataDirectory == target && relocated.OpenBook(book.Id).SourcePath.StartsWith(target) &&
                relocated.ReadSetting<int>("late-progress") == 37 && relocated.MaterialDirectory == Path.Combine(target, "Materials") &&
                relocated.ReadHistory(book.Id, "zh-Hans", p.Id).Count == 2 && relocated.ReadEdition(book.Id, "ja")[p.Id].Text == old.Text,
                "relocation preserves late progress, source paths, editions, revisions and workspace materials");
            using (var migrated = new SqliteDatabase(Path.Combine(relocated.MaterialDirectory, "Verso-Materials.db")))
                Require(migrated.Query("SELECT value FROM verso_materials WHERE key=?;", r => r.Text(0), materialKey).Single() == "\"new\"",
                    "migration recreates mirror at destination");
            var second = Directory.CreateDirectory(Path.Combine(root, "第二个位置")).FullName;
            location.Schedule(second, true);
            Require(location.ApplyPending() == null && !File.Exists(Path.Combine(target, "verso.db")) &&
                !File.Exists(Path.Combine(relocated.MaterialDirectory, "Verso-Materials.db")) &&
                !File.Exists(Path.Combine(target, "books", book.Id + ".epub")) && File.Exists(input) &&
                File.Exists(new LocalStore(location.Current).OpenBook(book.Id).SourcePath), "verified cleanup keeps original");
            Directory.Move(location.Current, Path.Combine(root, "disconnected"));
            try { _ = location.Current; throw new Exception("unavailable workspace reopened"); }
            catch (IOException) { }
            var untouched = new GlossaryRevision([new("absent", "古城", "新")]);
            Require(untouched.Apply(p, old) is null && new GlossaryRevision([new("ville", "古城", "新")]).Apply(p, old with { Origin = "keep-source" }) is null,
                "unrelated meanings and intentionally kept source text are preserved");
            var index = new TermIndex(["Maria", "Mariana", "城", "古城"]);
            Require(index.Find("Maria Mariana Mariax 古城").Select(h => h.Term).Order().SequenceEqual(new[] { "Maria", "Mariana", "城", "古城" }.Order()),
                "term counts distinguish names embedded in other words and count overlapping CJK terms");
            var longText = string.Concat(Enumerable.Repeat("À propos de Maria 😀. ", 95));
            var chunks = TranslationPreparation.Passages([new BookChapter("x", "x", [new("p", longText, [longText])])], 256).Select(chunk => chunk.Text).ToArray();
            Require(chunks.Length > 1 && string.Join("", chunks) == longText.Trim() && chunks.All(s => s.Length <= 256 && !char.IsHighSurrogate(s[^1])),
                "long preparation passages cover the whole source without splitting surrogate pairs");
            var terms = TranslationPreparation.ReadEntries("""{"entries":[{"category":"name","source":"Maria","target":"玛丽亚"},{"category":"term","source":"ville","target":"城市"}]}""", GlossaryKinds.Names);
            Require(terms is [{ Source: "Maria" }] && TranslationPreparation.DepthInstruction(0).Length == 0 &&
                TranslationPreparation.DepthInstruction(1) != TranslationPreparation.DepthInstruction(2), "preparation choices change collection and instructions");
            var supplements = new EpubSupplement([new("术语", "ville", "旧都", "A & B")], "叙述平实。\n保留长句。");
            var saved = store.ReadEdition(book.Id, "zh-Hans");
            var filenames = new HashSet<string>();
            var identifiers = new HashSet<string>();
            for (var n = 1; n < 16; n++)
            {
                var mask = (EpubParts)n;
                var options = new EpubExportOptions(Contents: mask, OriginalFirst: false, LargerPrimary: true);
                var output = Path.Combine(root, $"{n}.epub");
                EpubService.Export(book, "zh-Hans", output, saved, options, supplement: supplements);
                using var zip = ZipFile.OpenRead(output);
                Require(zip.Entries[0].FullName == "mimetype", "mimetype comes first");
                var packagePath = zip.Entries.Single(e => e.Name.EndsWith(".opf")).FullName;
                var package = Read(zip, packagePath);
                var folder = packagePath[..(packagePath.LastIndexOf('/') + 1)];
                var ns = package.Root!.Name.Namespace;
                Require(filenames.Add(EpubService.SuggestedFileName(book, "zh-Hans", options)) &&
                    identifiers.Add(package.Descendants().First(e => e.Name.LocalName == "identifier").Value),
                    "each choice of edition parts has a distinct filename and identifier");
                var items = package.Descendants(ns + "item").ToDictionary(item => (string)item.Attribute("id")!);
                var spine = package.Descendants(ns + "itemref").Select(node => items[(string)node.Attribute("idref")!]).ToArray();
                var appendixCount = (mask.HasFlag(EpubParts.Glossary) ? 1 : 0) + (mask.HasFlag(EpubParts.Style) ? 1 : 0);
                var body = options.SourceIncluded || options.TranslationIncluded;
                Require(spine.Length == (body ? 1 : 0) + appendixCount, "spine contains exactly the checked parts");
                Require(body == (zip.GetEntry("OEBPS/texte français.xhtml") is not null), "appendix-only EPUB excludes original resources");
                foreach (var item in spine.Skip(body ? 1 : 0))
                {
                    var href = (string)item.Attribute("href")!;
                    var sheet = Read(zip, folder + href);
                    var title = sheet.Descendants().Single(x => x.Name.LocalName == "h1").Value;
                    Require((title == "词汇对照表" && sheet.Root!.Value.Contains("A & B")) ||
                        (title == "文风" && sheet.Root!.Value.Contains("保留长句")), "supplement XML retains material content");
                    foreach (var nav in items.Values.Where(v => (string?)v.Attribute("properties") == "nav" || (string?)v.Attribute("media-type") == "application/x-dtbncx+xml"))
                        Require(Read(zip, folder + (string)nav.Attribute("href")!).Descendants().Any(e =>
                            (string?)e.Attribute("src") == href || (string?)e.Attribute("href") == href), "each supplied navigation format links the appendix");
                }
                if (body)
                {
                    var doc = Read(zip, "OEBPS/texte français.xhtml");
                    var text = doc.Descendants().Single(x => x.Name.LocalName == "body").Value;
                    Require(text.Contains("Avant-hier") == options.SourceIncluded && text.Contains("旧都") == options.TranslationIncluded &&
                        text.Contains("Chapitre premier") == options.SourceIncluded, "exported prose matches chosen languages, including untranslated paragraphs");
                    if (options.Parallel) Require(doc.Descendants().Any(e => e.Name.LocalName == "style" && e.Value.Contains("1.10em")), "enlarged primary text is present");
                }
            }
            CheckLegacyNavigation(root, input, supplements);
            Console.WriteLine("Material storage, term feedback, preparation and all 15 EPUB content combinations passed.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckLegacyNavigation(string root, string input, EpubSupplement supplement)
    {
        foreach (var missing in new[] { false, true })
        {
            var path = Path.Combine(root, $"epub2-{missing}.epub");
            File.Copy(input, path);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var opf = Read(zip, "OEBPS/book.opf");
                var ns = opf.Root!.Name.Namespace;
                opf.Root.SetAttributeValue("version", "2.0");
                opf.Descendants(ns + "item").First(n => (string?)n.Attribute("id") == "nav").Remove();
                var ncx = opf.Descendants(ns + "item").First(n => (string?)n.Attribute("id") == "ncx");
                if (missing) ncx.Remove();
                else
                {
                    var toc = Read(zip, "OEBPS/toc.ncx");
                    ncx.SetAttributeValue("href", "nav/toc.ncx");
                    foreach (var link in toc.Descendants().Attributes("src")) link.Value = "../" + link.Value;
                    using var outNcx = zip.CreateEntry("OEBPS/nav/toc.ncx").Open();
                    toc.Save(outNcx);
                }
                zip.GetEntry("OEBPS/book.opf")!.Delete();
                using (var stream = zip.CreateEntry("OEBPS/book.opf").Open()) opf.Save(stream);
                using var collision = zip.CreateEntry("OEBPS/verso-glossary.xhtml").Open();
                collision.Write("original resource"u8);
            }
            var book = EpubService.Import(path);
            var output = Path.Combine(root, $"legacy-export-{missing}.epub");
            EpubService.Export(book, "zh-Hans", output, new Dictionary<string, SavedParagraph>(),
                new EpubExportOptions(Contents: EpubParts.Source | EpubParts.Glossary), supplement: supplement);
            using var result = ZipFile.OpenRead(output);
            var pkg = Read(result, "OEBPS/book.opf");
            var tocId = pkg.Descendants().Single(n => n.Name.LocalName == "spine").Attribute("toc")!.Value;
            var href = pkg.Descendants().First(n => (string?)n.Attribute("id") == tocId).Attribute("href")!.Value;
            var tocDoc = Read(result, "OEBPS/" + href);
            Require(tocDoc.Descendants().Attributes("src").Any(link => link.Value == (missing ? "" : "../") + "verso-glossary-2.xhtml"),
                "EPUB 2 appendix link resolves from a nested or newly created NCX and avoids filename collisions");
            Require(EpubService.Import(output).Bookmarks.Any(b => b.Title == "词汇对照表"), "the exported EPUB 2 glossary bookmark reopens");
        }
    }

    private static XDocument Read(ZipArchive zip, string path)
    {
        using var stream = zip.GetEntry(path)!.Open();
        return XDocument.Load(stream);
    }

    private static void Require(bool passed, string label)
    {
        if (!passed) throw new InvalidOperationException("Edition checks failed: " + label);
    }
}
