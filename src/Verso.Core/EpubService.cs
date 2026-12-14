using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Verso.Core;

public static partial class EpubService
{
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Epub = "http://www.idpf.org/2007/ops";
    private static readonly XNamespace Container = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static readonly XNamespace Encryption = "http://www.w3.org/2001/04/xmlenc#";
    private const int MaxXmlBytes = 32 * 1024 * 1024;
    private const long MaxExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxEntries = 40_000;

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "body", "caption", "dd", "div", "dt", "figcaption",
        "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "li", "main", "nav", "ol",
        "p", "section", "table", "tbody", "td", "th", "thead", "tr", "ul"
    };

    private static readonly HashSet<string> LocallyPreservedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio", "canvas", "code", "iframe", "img", "input", "kbd", "math", "object", "pre", "ruby", "samp",
        "script", "select", "style", "svg", "textarea", "video"
    };

    private static readonly Regex LanguageTag = new(@"^[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8})*$",
        RegexOptions.CultureInvariant);

    public static BookDocument Import(string path) => Import(path, Path.GetFileNameWithoutExtension(path));

    internal static BookDocument Import(string path, string fallbackTitle, bool detectBilingual = true,
        bool collectImportedDrafts = true)
    {
        var sourcePath = Path.GetFullPath(path);
        using var stream = File.OpenRead(sourcePath);
        var bookId = Convert.ToHexStringLower(SHA256.HashData(stream));
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = GetEntries(archive);
        var package = ReadPackage(entries);
        var metadata = package.Metadata;
        var title = MainTitle(metadata)?.Value.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = fallbackTitle;
        title = StripTitlePath(title);
        var authors = metadata.Elements(Dc + "creator").Select(element => element.Value.Trim())
            .Where(value => value.Length != 0);
        var languages = ReadMetadataLanguages(metadata);
        var language = languages.FirstOrDefault() ?? "und";
        var parallel = detectBilingual ? new ParallelImport(languages, collectImportedDrafts) : null;
        var navigation = ReadBookmarkFiles(package, entries).ToArray();
        var chapters = ReadChapters(package, entries, navigation, parallel, out var bookmarks);
        var edition = parallel?.GetEdition();
        if (edition is { } imported && parallel!.HasVerso)
        {
            var suffix = $" ({imported.PreviousTarget ?? imported.Target}, 双语)";
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && title.Length > suffix.Length)
                title = title[..^suffix.Length];
        }
        return new BookDocument(bookId, sourcePath, title, string.Join("、", authors), edition?.Source ?? language, chapters)
        {
            Bookmarks = bookmarks,
            ImportedTranslationLanguage = edition?.Target,
            PreviousParallelSourceLanguage = edition?.PreviousSource,
            PreviousParallelTargetLanguage = edition?.PreviousTarget,
            ImportedTranslations = parallel?.Drafts ?? []
        };
    }

    public static string SuggestedFileName(BookDocument book, string targetLanguage, bool bilingual = false)
    {
        ValidateLanguage(targetLanguage);
        var title = CleanFileTitle(book.Title);
        var suffix = bilingual ? $" ({targetLanguage}, 双语).epub" : $" ({targetLanguage}).epub";
        if (title.Length + suffix.Length > 160)
        {
            var cut = 160 - suffix.Length;
            if (char.IsHighSurrogate(title[cut - 1])) cut--;
            title = title[..cut].TrimEnd(' ', '.');
        }
        return title + suffix;
    }

    public static void Export(BookDocument book, string targetLanguage, string destination,
        IReadOnlyDictionary<string, SavedParagraph> paragraphs, bool bilingual = false,
        IReadOnlyDictionary<string, string>? bookmarkTranslations = null) =>
        Export(book, targetLanguage, destination, paragraphs, new EpubExportOptions(Bilingual: bilingual), bookmarkTranslations);

    public static void Export(BookDocument book, string targetLanguage, string destination,
        IReadOnlyDictionary<string, SavedParagraph> paragraphs, EpubExportOptions options,
        IReadOnlyDictionary<string, string>? bookmarkTranslations = null, EpubSupplement? supplement = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateLanguage(targetLanguage);
        var hasText = book.Chapters.Any(chapter => chapter.Paragraphs.Any(paragraph => paragraphs.ContainsKey(paragraph.Id)));
        var hasBookmarks = bookmarkTranslations is not null && book.Bookmarks.Any(bookmark =>
            bookmarkTranslations.TryGetValue(bookmark.Id, out var title) && !string.IsNullOrWhiteSpace(title));
        if (options.Parts == EpubParts.None || (options.Parts & ~(EpubParts.Source | EpubParts.Translation | EpubParts.Glossary | EpubParts.Style)) != 0)
            throw new ArgumentException("请至少选择一项导出内容。");
        if (options.Parts.HasFlag(EpubParts.Glossary) && supplement?.Terms.Count is not > 0 ||
            options.Parts.HasFlag(EpubParts.Style) && string.IsNullOrWhiteSpace(supplement?.Voice))
            throw new InvalidOperationException("所选附录尚无内容。");
        if (options.TranslationIncluded && !hasText && !hasBookmarks) throw new InvalidOperationException("还没有与这本书匹配的译文或书签译名。");
        var destinationPath = Path.GetFullPath(destination);
        if (string.Equals(destinationPath, Path.GetFullPath(book.SourcePath), StringComparison.OrdinalIgnoreCase) ||
            (book.OriginalPath is { } original && string.Equals(destinationPath, Path.GetFullPath(original),
                StringComparison.OrdinalIgnoreCase)))
            throw new IOException("请为译本另选文件，原书不能被覆盖。");

        var outputFolder = Path.GetDirectoryName(destinationPath) ?? throw new IOException("找不到导出目录。");
        var temporary = Path.Combine(outputFolder, $".verso-{Guid.NewGuid():N}.epub");
        try
        {
            using (var input = File.OpenRead(book.SourcePath))
            {
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(input)), book.Id, StringComparison.Ordinal))
                    throw new InvalidDataException("工作区中的原书已变化，请重新导入。");
                input.Position = 0;
                using var source = new ZipArchive(input, ZipArchiveMode.Read);
                var entries = GetEntries(source);
                var package = ReadPackage(entries);
                var body = options.SourceIncluded || options.TranslationIncluded;
                var changed = new Dictionary<string, XDocument>(StringComparer.Ordinal);
                if (body)
                {
                    changed = UpdateChapters(package, entries, book, targetLanguage, paragraphs, options);
                    if (options.TranslationIncluded)
                        UpdateBookmarks(package, entries, changed, book, paragraphs, bookmarkTranslations);
                }
                else
                {
                    entries.Clear();
                    package = CreateSupplementPackage(book, changed);
                }
                var metadataLanguage = body && !options.TranslationIncluded ? ValidLanguage(book.SourceLanguage) ?? "und" : targetLanguage;
                var variant = ExportVariant(options, targetLanguage);
                UpdateMetadata(package, book, metadataLanguage, options.Parallel, entries.ContainsKey("META-INF/encryption.xml"), variant);
                if (!options.TranslationIncluded && options.SourceIncluded && (options.Parts & (EpubParts.Glossary | EpubParts.Style)) != 0 &&
                    !targetLanguage.Equals(metadataLanguage, StringComparison.OrdinalIgnoreCase))
                    package.Metadata.Add(new XElement(Dc + "language", targetLanguage));
                if (supplement is not null)
                    AddSupplements(package, entries, changed, book, targetLanguage, options, supplement);
                changed[package.Path] = package.Document;
                using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var output = new ZipArchive(file, ZipArchiveMode.Create);
                using (var mime = output.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
                    mime.Write("application/epub+zip"u8);
                foreach (var entry in body ? source.Entries.AsEnumerable() : [])
                {
                    // A source signature cannot authenticate modified content.
                    if (entry.FullName is "mimetype" or "META-INF/signatures.xml") continue;
                    var copy = output.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                    if (entry.FullName.EndsWith('/')) continue;
                    using var target = copy.Open();
                    if (changed.Remove(entry.FullName, out var xml))
                        WriteXml(xml, target);
                    else
                    {
                        using var originalResource = entry.Open();
                        originalResource.CopyTo(target);
                    }
                }
                foreach (var (path, xml) in changed)
                {
                    using var target = output.CreateEntry(path, CompressionLevel.Optimal).Open();
                    WriteXml(xml, target);
                }
            }
            File.Move(temporary, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static void ValidateLanguage(string language)
    {
        if (!LanguageTag.IsMatch(language) || language.Length > 35)
            throw new ArgumentException("目标语言应使用 BCP 47 代码，例如 zh-Hans 或 en。", nameof(language));
    }

    private static Dictionary<string, ZipArchiveEntry> GetEntries(ZipArchive archive)
    {
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException("EPUB 包含过多资源。");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Contains('\\') || entry.FullName.Contains('\0') ||
                entry.FullName.TrimEnd('/').Split('/').Any(segment => segment is "" or "." or "..") ||
                !entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("EPUB 内含无效或重复的资源路径。");
            if (entry.Length < 0 || entry.Length > MaxExpandedBytes - total)
                throw new InvalidDataException("EPUB 解压后过大。");
            total += entry.Length;
        }
        if (entries.TryGetValue("META-INF/encryption.xml", out var encrypted))
        {
            var algorithms = ReadXml(encrypted).Descendants(Encryption + "EncryptedData")
                .Select(item => (string?)item.Element(Encryption + "EncryptionMethod")?.Attribute("Algorithm"));
            if (algorithms.Any(algorithm => algorithm is not
                ("http://www.idpf.org/2008/embedding" or "http://ns.adobe.com/pdf/enc#RC")))
                throw new InvalidDataException("当前 EPUB 含有无法读取的加密资源。");
        }
        return entries;
    }

    private static PackageInfo ReadPackage(Dictionary<string, ZipArchiveEntry> entries)
    {
        var container = ReadXml(entries.GetValueOrDefault("META-INF/container.xml"));
        var packagePath = container.Descendants(Container + "rootfile")
            .Select(element => (string?)element.Attribute("full-path"))
            .FirstOrDefault(path => path is not null && entries.ContainsKey(path)) ??
            throw new InvalidDataException("EPUB 未指定可读的 OPF 包。");
        var package = ReadXml(entries[packagePath]);
        var root = package.Root ?? throw new InvalidDataException("EPUB 的 OPF 包为空。");
        var ns = root.Name.Namespace;
        var metadata = root.Element(ns + "metadata") ?? throw new InvalidDataException("EPUB 缺少元数据。");
        var spine = root.Element(ns + "spine") ?? throw new InvalidDataException("EPUB 缺少阅读顺序。");
        var manifest = root.Element(ns + "manifest") ?? throw new InvalidDataException("EPUB 缺少资源清单。");
        var items = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var item in manifest.Elements(ns + "item"))
        {
            var id = (string?)item.Attribute("id");
            if (!string.IsNullOrEmpty(id) && !items.TryAdd(id, item))
                throw new InvalidDataException("EPUB 资源清单含有重复标识。");
        }
        return new PackageInfo(packagePath, package, root, metadata, spine, items);
    }

    private static List<BookChapter> ReadChapters(PackageInfo package, Dictionary<string, ZipArchiveEntry> entries,
        IReadOnlyList<NavigationFile> navigationFiles, ParallelImport? parallel, out BookBookmark[] bookmarks)
    {
        var navigation = navigationFiles.SelectMany(file => file.Labels).ToArray();
        var byChapter = navigation.ToLookup(label => label.ChapterId);
        var roles = ReadSectionRoles(package, navigationFiles);
        var bookmarkTargets = new Dictionary<string, string?>(StringComparer.Ordinal);
        var chapters = new List<BookChapter>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in package.Spine.Elements(package.Root.Name.Namespace + "itemref"))
        {
            var id = (string?)item.Attribute("idref");
            var path = ResolveSpineItem(package, id);
            if (path is null || !visited.Add(path)) continue;
            var chapter = ReadXml(entries.GetValueOrDefault(path));
            var paragraphs = parallel is null ? ReadBlocks(chapter, path) : parallel.ReadChapter(chapter, path);
            if (paragraphs.Count == 0) continue;
            var labels = byChapter[path];
            var title = labels.FirstOrDefault()?.Title ?? ReadChapterTitle(chapter) ?? $"第 {chapters.Count + 1} 章";
            var kind = IdentifySection(paragraphs, roles.TryGetValue(path, out var role) ? role : null, title, path);
            chapters.Add(new BookChapter(path, title, paragraphs.Select(block => block.Paragraph).ToArray()) { Kind = kind });
            foreach (var label in labels)
                bookmarkTargets.TryAdd(label.Id, FindBookmarkParagraph(chapter, paragraphs, label.Fragment));
        }
        if (chapters.Count == 0) throw new InvalidDataException("这本 EPUB 没有可提取的 XHTML 正文。");
        bookmarks = navigation.DistinctBy(label => label.Id)
            .Where(label => bookmarkTargets.ContainsKey(label.Id))
            .Select(label => new BookBookmark(label.Id, label.Title, label.ChapterId, bookmarkTargets[label.Id], label.Depth))
            .ToArray();
        return chapters;
    }

    private static string? ResolveSpineItem(PackageInfo package, string? id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (id is not null && seen.Add(id) && package.Items.TryGetValue(id, out var item))
        {
            if ((string?)item.Attribute("media-type") is "application/xhtml+xml" or "text/html")
                return ResolvePath(package.Path, (string?)item.Attribute("href"));
            id = (string?)item.Attribute("fallback");
        }
        return null;
    }

    private static string? ReadChapterTitle(XDocument document)
    {
        var heading = document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName is "h1" or "h2" or "h3" && !string.IsNullOrWhiteSpace(element.Value));
        var title = heading ?? document.Descendants().FirstOrDefault(element =>
            element.Name.LocalName == "title" && !string.IsNullOrWhiteSpace(element.Value));
        return title is null ? null : CollapseSpace(title.Value);
    }

    private static List<ChapterBlock> ReadBlocks(XDocument chapter, string chapterId)
    {
        var blocks = new List<ChapterBlock>();
        var body = chapter.Descendants().FirstOrDefault(node => node.Name.LocalName == "body");
        if (body is not null) Visit(body);
        return blocks;

        void Visit(XElement element)
        {
            var inline = new List<XNode>();
            foreach (var node in element.Nodes())
            {
                if (node is XElement child && !IsProtected(child) && BlockTags.Contains(child.Name.LocalName))
                {
                    Flush();
                    Visit(child);
                }
                else inline.Add(node);
            }
            Flush();

            void Flush()
            {
                var content = inline.SelectMany(EnumerateReadingNodes).ToArray();
                var nodes = content.OfType<XText>().ToArray();
                var first = Array.FindIndex(nodes, text => !string.IsNullOrWhiteSpace(text.Value));
                if (first >= 0)
                {
                    var last = Array.FindLastIndex(nodes, text => !string.IsNullOrWhiteSpace(text.Value));
                    var textNodes = nodes[first..(last + 1)];
                    var textRuns = textNodes.Select(node => node.Value).ToArray();
                    var preserveSpace = element.AncestorsAndSelf().Any(node =>
                        (string?)node.Attribute(XNamespace.Xml + "space") == "preserve" ||
                        Regex.IsMatch((string?)node.Attribute("style") ?? "", @"\bwhite-space\s*:\s*pre(?:-wrap|-line)?\b", RegexOptions.IgnoreCase));
                    var breaks = new Dictionary<int, int>();
                    var textIndex = -first;
                    foreach (var node in content)
                    {
                        if (node is XText) textIndex++;
                        else if (textIndex > 0 && textIndex < textRuns.Length)
                            breaks[textIndex] = breaks.GetValueOrDefault(textIndex) + 1;
                    }
                    var display = new StringBuilder();
                    for (var index = 0; index < textRuns.Length; index++)
                    {
                        if (breaks.TryGetValue(index, out var count)) display.Append('\n', count);
                        display.Append(preserveSpace ? textRuns[index] : Regex.Replace(textRuns[index], @"[ \t\r\n\f]+", " "));
                    }
                    var displayText = preserveSpace ? display.ToString().Trim() :
                        string.Join('\n', display.ToString().Split('\n').Select(line => line.Trim())).Trim();
                    var paragraphId = Hash($"{chapterId}#{blocks.Count}");
                    var paragraph = new BookParagraph(paragraphId, displayText, textRuns, element.Name.LocalName)
                    { HardBreaks = breaks.Count == 0 ? null : breaks, PreserveWhitespace = preserveSpace };
                    blocks.Add(new ChapterBlock(paragraph, element, inline.ToArray(), textNodes));
                }
                inline.Clear();
            }
        }
    }

    private static IEnumerable<XNode> EnumerateReadingNodes(XNode node)
    {
        if (node is XText) yield return node;
        if (node is not XElement element || IsProtected(element)) yield break;
        if (element.Name.LocalName == "br") yield return element;
        foreach (var nested in element.Nodes().SelectMany(EnumerateReadingNodes)) yield return nested;
    }

    private static bool IsProtected(XElement element) =>
        LocallyPreservedTags.Contains(element.Name.LocalName) ||
        (string?)element.Attribute("translate") == "no" ||
        HasToken((string?)element.Attribute(Epub + "type"), "noteref") ||
        HasToken((string?)element.Attribute(Epub + "type"), "pagebreak") ||
        HasToken((string?)element.Attribute("role"), "doc-noteref") ||
        HasToken((string?)element.Attribute("role"), "doc-pagebreak");

    private static Dictionary<string, XDocument> UpdateChapters(PackageInfo package, Dictionary<string, ZipArchiveEntry> entries,
        BookDocument book, string target, IReadOnlyDictionary<string, SavedParagraph> paragraphs, EpubExportOptions options)
    {
        var changed = new Dictionary<string, XDocument>(StringComparer.Ordinal);
        var sourceLanguage = ValidLanguage(book.SourceLanguage) ?? "und";
        foreach (var chapter in book.Chapters)
        {
            var hasDrafts = chapter.Paragraphs.Any(paragraph => paragraphs.ContainsKey(paragraph.Id));
            var translationOnly = options.Contents.HasValue && !options.SourceIncluded && options.TranslationIncluded;
            if (!hasDrafts && book.ImportedTranslationLanguage is null && !translationOnly && !options.LargerPrimary) continue;
            var document = ReadXml(entries[chapter.Id]);
            var changedChapter = false;
            if (book.ImportedTranslationLanguage is { } imported)
            {
                NormalizeParallelChapter(document, chapter.Id, package.Metadata, book.SourceLanguage, imported);
                changedChapter = true;
            }
            var blocks = ReadBlocks(document, chapter.Id);
            var addedPair = false;
            foreach (var block in blocks)
            {
                if (!options.TranslationIncluded) continue;
                if (!paragraphs.TryGetValue(block.Paragraph.Id, out var saved))
                {
                    if (translationOnly)
                    {
                        foreach (var run in block.Runs)
                            if (!run.Ancestors().Any(n => n.Name.LocalName == "nav")) run.Value = "";
                        changedChapter = true;
                    }
                    continue;
                }
                if (saved.Origin == "keep-source") continue;
                if (saved.TextRuns.Count != block.Runs.Length || string.IsNullOrWhiteSpace(saved.Text))
                    throw new InvalidDataException("已保存译文的结构与原书不匹配。");
                var runs = block.Paragraph.SafeRuns(saved);
                if (options.Parallel)
                {
                    AppendBilingual(block, runs, sourceLanguage, target, options.OriginalFirst);
                    addedPair = true;
                }
                else
                {
                    for (var index = 0; index < block.Runs.Length; index++)
                        block.Runs[index].Value = runs[index];
                    if (!block.Container.Elements().Any(element => BlockTags.Contains(element.Name.LocalName)))
                        SetLanguage(block.Container, target);
                }
                changedChapter = true;
            }
            if (addedPair) AddParallelStyles(document, sourceLanguage, target, options);
            if (!options.Parallel && options.LargerPrimary && document.Root is { } root)
            {
                var ns = root.Name.Namespace;
                var head = root.Element(ns + "head");
                if (head is null) root.AddFirst(head = new XElement(ns + "head"));
                head.Add(new XElement(ns + "style", new XAttribute("type", "text/css"), "body { font-size:110%; }"));
                changedChapter = true;
            }
            if (changedChapter) changed[chapter.Id] = document;
        }
        return changed;
    }

    private static void SetLanguage(XElement element, string target)
    {
        var previous = ReadLanguage(element);
        element.SetAttributeValue("lang", target);
        element.SetAttributeValue(XNamespace.Xml + "lang", target);
        if (element.Attribute("dir") is not null && string.Equals(previous, target, StringComparison.OrdinalIgnoreCase))
            return;

        var parts = target.ToLowerInvariant().Split('-');
        var primary = parts[0];
        if (parts.Length > 1 && parts[1].Length == 4 && parts[1].All(char.IsAsciiLetter))
            element.SetAttributeValue("dir", parts[1] is "arab" or "hebr" or "adlm" or "syrc" or "thaa" or "nkoo" or
                "samr" or "mand" or "rohg" ? "rtl" : "ltr");
        else if (primary is not ("und" or "mul" or "zxx"))
            element.SetAttributeValue("dir", primary is "ar" or "fa" or "he" or "ur" or "ps" or "dv" or "yi" or
                "ckb" or "ug" or "sd" ? "rtl" : "ltr");
    }

    private static XElement? MainTitle(XElement metadata)
    {
        var titles = metadata.Elements(Dc + "title").ToArray();
        return titles.FirstOrDefault(title =>
        {
            var id = (string?)title.Attribute("id");
            return id is not null && metadata.Elements().Any(element => element.Name.LocalName == "meta" &&
                (string?)element.Attribute("refines") == $"#{id}" &&
                (string?)element.Attribute("property") == "title-type" && element.Value.Trim() == "main");
        }) ?? titles.FirstOrDefault();
    }

    private static void UpdateMetadata(PackageInfo package, BookDocument book, string target, bool bilingual, bool retainFontKey, string variant = "")
    {
        var metadata = package.Metadata;
        var title = MainTitle(metadata);
        if (title is null)
        {
            title = new XElement(Dc + "title");
            metadata.AddFirst(title);
        }
        else if (title != metadata.Elements(Dc + "title").First())
        {
            title.Remove();
            metadata.AddFirst(title);
        }
        title.Value = $"{book.Title} ({target}{(bilingual ? ", 双语" : "")}{variant})";

        var languages = metadata.Elements(Dc + "language").ToArray();
        var sourceLanguage = ValidLanguage(book.SourceLanguage) ?? "und";
        if (languages.Length == 0) metadata.Add(new XElement(Dc + "language", target));
        else
        {
            languages[0].Value = target;
            foreach (var duplicate in languages.Skip(1)) duplicate.Remove();
        }
        if (bilingual && !string.Equals(target, sourceLanguage, StringComparison.OrdinalIgnoreCase))
            metadata.Add(new XElement(Dc + "language", sourceLanguage));

        var uniqueId = (string?)package.Root.Attribute("unique-identifier");
        var originals = metadata.Elements(Dc + "identifier").ToArray();
        var allIds = package.Root.DescendantsAndSelf().Attributes("id").Select(attribute => attribute.Value)
            .ToHashSet(StringComparer.Ordinal);
        var newId = "verso-edition";
        for (var suffix = 2; allIds.Contains(newId); suffix++) newId = $"verso-edition-{suffix}";
        var stable = SHA256.HashData(Encoding.UTF8.GetBytes($"{book.Id}\0{target.ToLowerInvariant()}\0{bilingual}{variant}"));
        // Set RFC 4122 variant and version 8 for the name-derived SHA-256 identifier.
        stable[6] = (byte)((stable[6] & 0x0f) | 0x80);
        stable[8] = (byte)((stable[8] & 0x3f) | 0x80);
        var editionId = new Guid(stable.AsSpan(0, 16), bigEndian: true);
        metadata.AddFirst(new XElement(Dc + "identifier",
            new XAttribute("id", newId), $"urn:uuid:{editionId:D}"));
        var retained = retainFontKey ? originals.FirstOrDefault(element => (string?)element.Attribute("id") == uniqueId) : null;
        if (retained is null) package.Root.SetAttributeValue("unique-identifier", newId);
        var knownSources = metadata.Elements(Dc + "source").Select(node => node.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var original in originals)
        {
            if (original == retained) continue;
            if (!string.IsNullOrWhiteSpace(original.Value) && knownSources.Add(original.Value))
                metadata.Add(new XElement(Dc + "source", original.Value));
            var originalId = (string?)original.Attribute("id");
            if (originalId is not null)
                metadata.Elements().Where(node => (string?)node.Attribute("refines") == $"#{originalId}").Remove();
            original.Remove();
        }
        metadata.Elements().Where(node =>
            (string?)node.Attribute("name") is "calibre:uuid" or "calibre:application_id").Remove();
        if (((string?)package.Root.Attribute("version"))?.StartsWith("3", StringComparison.Ordinal) == true)
        {
            var modified = metadata.Elements(package.Root.Name.Namespace + "meta").FirstOrDefault(node =>
                (string?)node.Attribute("property") == "dcterms:modified");
            if (modified is null)
            {
                modified = new XElement(package.Root.Name.Namespace + "meta", new XAttribute("property", "dcterms:modified"));
                metadata.Add(modified);
            }
            modified.Value = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
    }

    private static string? ResolvePath(string basePath, string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;
        var relative = href.Split('#', '?')[0];
        if (relative.Length == 0) return basePath;
        if (relative.StartsWith('/') || relative.Contains('\\') || relative.Contains(':')) return null;
        var lastSlash = basePath.LastIndexOf('/');
        var segments = lastSlash < 0 ? new List<string>() : basePath[..lastSlash].Split('/').ToList();
        foreach (var raw in relative.Split('/'))
        {
            var segment = Uri.UnescapeDataString(raw);
            if (segment.IndexOfAny(['\\', '/', '\0']) >= 0) return null;
            if (segment == "..")
            {
                if (segments.Count == 0) return null;
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment is not ("" or ".")) segments.Add(segment);
        }
        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    private static XDocument ReadXml(ZipArchiveEntry? entry)
    {
        if (entry is null || entry.Length > MaxXmlBytes)
            throw new InvalidDataException("EPUB 的 XML 资源缺失或超过大小限制。");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes
        };
        try
        {
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, settings);
            return ReadBoundedDocument(reader);
        }
        catch (XmlException) when (entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                                   entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            // Legacy XHTML commonly relies on named HTML entities in the external DTD.
            // Resolve standard names locally without loading that DTD.
            using var stream = entry.Open();
            using var original = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            var compatible = Regex.Replace(original.ReadToEnd(), @"&[A-Za-z][A-Za-z0-9]+;", match =>
            {
                if (match.Value is "&apos;" or "&quot;" or "&lt;" or "&gt;" or "&amp;") return match.Value;
                var decoded = WebUtility.HtmlDecode(match.Value);
                return decoded == match.Value ? match.Value :
                    string.Concat(decoded.EnumerateRunes().Select(rune => $"&#x{rune.Value:X};"));
            });
            using var reader = XmlReader.Create(new StringReader(compatible), settings);
            return ReadBoundedDocument(reader);
        }
    }

    private static XDocument ReadBoundedDocument(XmlReader reader)
    {
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (document.Root is not { } root) return document;
        const int maxDepth = 128;
        // XDocument's descendant iterator is iterative. Guard subsequent DOM walks.
        if (root.Descendants().Any(element => element.Ancestors().Take(maxDepth + 1).Count() > maxDepth))
            throw new InvalidDataException("EPUB 的 HTML 或元数据嵌套过深。");
        return document;
    }

    private static void WriteXml(XDocument document, Stream output)
    {
        using var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            OmitXmlDeclaration = document.Declaration is null,
            NewLineHandling = NewLineHandling.None
        });
        document.Save(writer);
    }

    private static bool HasToken(string? value, string token) =>
        value?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(token, StringComparer.Ordinal) == true;

    private static string CollapseSpace(string text) => Regex.Replace(text.Trim(), @"\s+", " ");

    private static string CleanFileTitle(string source)
    {
        var title = CollapseSpace(StripTitlePath(source));
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        title = CollapseSpace(string.Concat(title.Select(character =>
            invalid.Contains(character) || char.IsControl(character) ? ' ' : character))).TrimEnd(' ', '.');
        return title.Length == 0 ? "译本" : title;
    }

    private static string StripTitlePath(string title)
    {
        if (!Regex.IsMatch(title, @"^(?:[A-Za-z]:[\\/]|\\\\|file:)", RegexOptions.IgnoreCase)) return title;
        var basename = title.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (title.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            basename = Uri.UnescapeDataString(basename);
        if (basename.EndsWith(".epub", StringComparison.OrdinalIgnoreCase)) basename = basename[..^5];
        return basename.Length == 0 ? "未命名书籍" : basename;
    }

    private static string Hash(string source) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    private sealed record PackageInfo(string Path, XDocument Document, XElement Root, XElement Metadata,
        XElement Spine, Dictionary<string, XElement> Items);
    private sealed record ChapterBlock(BookParagraph Paragraph, XElement Container, XNode[] InlineNodes, XText[] Runs);
}
