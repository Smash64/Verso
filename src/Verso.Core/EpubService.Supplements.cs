using System.IO.Compression;
using System.Xml.Linq;

namespace Verso.Core;

public static partial class EpubService
{
    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";

    private static string ExportVariant(EpubExportOptions options, string target)
    {
        var labels = new List<string>();
        if (options.SourceIncluded && !options.TranslationIncluded) labels.Add("原文");
        var hasSupplement = (options.Parts & (EpubParts.Glossary | EpubParts.Style)) != 0;
        if (hasSupplement && !options.TranslationIncluded) labels.Add(options.SourceIncluded ? $"{target} 附录" : "仅附录");
        if (options.Parts.HasFlag(EpubParts.Glossary)) labels.Add("词汇表");
        if (options.Parts.HasFlag(EpubParts.Style)) labels.Add("文风");
        return labels.Count == 0 ? "" : ", " + string.Join("、", labels);
    }

    public static string SuggestedFileName(BookDocument book, string target, EpubExportOptions options)
    {
        var lang = options.SourceIncluded && !options.TranslationIncluded ? ValidLanguage(book.SourceLanguage) ?? "und" : target;
        var name = SuggestedFileName(book, lang, options.Parallel);
        var variant = ExportVariant(options, target);
        if (variant.Length == 0) return name;
        var suffix = $" ({lang}{(options.Parallel ? ", 双语" : "")}{variant}).epub";
        var title = CleanFileTitle(book.Title);
        var count = Math.Min(title.Length, 160 - suffix.Length);
        if (count < title.Length && char.IsHighSurrogate(title[count - 1])) count--;
        return title[..count].TrimEnd(' ', '.') + suffix;
    }

    private static PackageInfo CreateSupplementPackage(BookDocument book, Dictionary<string, XDocument> changed)
    {
        const string path = "EPUB/package.opf";
        XNamespace opf = "http://www.idpf.org/2007/opf";
        var metadata = new XElement(opf + "metadata", new XAttribute(XNamespace.Xmlns + "dc", Dc),
            new XElement(Dc + "title", book.Title), new XElement(Dc + "creator", book.Author));
        var spine = new XElement(opf + "spine");
        var root = new XElement(opf + "package", new XAttribute("version", "3.0"), metadata, new XElement(opf + "manifest"), spine);
        changed["META-INF/container.xml"] = new XDocument(new XElement(Container + "container", new XAttribute("version", "1.0"),
            new XElement(Container + "rootfiles", new XElement(Container + "rootfile", new XAttribute("full-path", path),
                new XAttribute("media-type", "application/oebps-package+xml")))));
        return new(path, new XDocument(root), root, metadata, spine, new(StringComparer.Ordinal));
    }

    private static void AddSupplements(PackageInfo package, Dictionary<string, ZipArchiveEntry> entries,
        Dictionary<string, XDocument> changed, BookDocument book, string language, EpubExportOptions options, EpubSupplement data)
    {
        var sections = new List<(string Path, string Title)>();
        if (options.Parts.HasFlag(EpubParts.Glossary))
        {
            AddSection("glossary", data.GlossaryTitle, data.Terms.GroupBy(t => t.Category).SelectMany(group =>
                new[] { new XElement(Xhtml + "h2", group.Key), new XElement(Xhtml + "dl", group.Select(term =>
                    new[] { new XElement(Xhtml + "dt", new XAttribute(XNamespace.Xml + "lang", ValidLanguage(book.SourceLanguage) ?? "und"), term.Source),
                        new XElement(Xhtml + "dd", term.Target, string.IsNullOrWhiteSpace(term.Note) ? null :
                            new XElement(Xhtml + "p", term.Note)) })) }));
        }
        if (options.Parts.HasFlag(EpubParts.Style))
            AddSection("style", data.StyleTitle, data.Voice.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => new XElement(Xhtml + "p", line)));
        if (sections.Count == 0) return;

        var navigation = ReadBookmarkFiles(package, entries, changed).ToList();
        var epub3 = ((string?)package.Root.Attribute("version"))?.StartsWith("3", StringComparison.Ordinal) == true;
        if (epub3 && !navigation.Any(n => n.Document.Root?.Name.LocalName == "html"))
        {
            foreach (var item in package.Items.Values.Where(item => HasToken((string?)item.Attribute("properties"), "nav")))
                item.SetAttributeValue("properties", string.Join(" ", ((string)item.Attribute("properties")!).Split(' ').Where(s => s != "nav")));
            var (path, id) = AddResource("contents", "xhtml", "application/xhtml+xml");
            package.Items[id].SetAttributeValue("properties", "nav");
            var list = new XElement(Xhtml + "ol");
            var doc = Html(book.Title, language, new XElement(Xhtml + "nav", new XAttribute(Epub + "type", "toc"), list));
            if (options.SourceIncluded || options.TranslationIncluded)
                foreach (var chapter in book.Chapters) list.Add(NavLink(path, chapter.Id, chapter.Title));
            navigation.Add(new(path, doc, []));
        }
        if (!epub3 && !navigation.Any(n => n.Document.Root?.Name.LocalName == "ncx"))
        {
            var (path, id) = AddResource("contents", "ncx", "application/x-dtbncx+xml");
            package.Spine.SetAttributeValue("toc", id);
            XNamespace ncx = "http://www.daisy.org/z3986/2005/ncx/";
            var map = new XElement(ncx + "navMap");
            var uid = package.Metadata.Elements(Dc + "identifier").FirstOrDefault(item =>
                (string?)item.Attribute("id") == (string?)package.Root.Attribute("unique-identifier"))?.Value ?? "";
            var doc = new XDocument(new XElement(ncx + "ncx", new XAttribute("version", "2005-1"),
                new XElement(ncx + "head", new XElement(ncx + "meta", new XAttribute("name", "dtb:uid"), new XAttribute("content", uid))),
                new XElement(ncx + "docTitle", new XElement(ncx + "text", book.Title)), map));
            foreach (var chapter in book.Chapters) AddPoint(map, path, chapter.Id, chapter.Title);
            navigation.Add(new(path, doc, []));
        }
        foreach (var file in navigation)
        {
            if (file.Document.Root?.Name.LocalName == "html")
            {
                var toc = file.Document.Descendants().First(n => n.Name.LocalName == "nav" && HasToken((string?)n.Attribute(Epub + "type"), "toc"));
                var list = toc.Elements().FirstOrDefault(n => n.Name.LocalName == "ol");
                if (list is null) toc.Add(list = new XElement(toc.Name.Namespace + "ol"));
                foreach (var section in sections) list.Add(NavLink(file.Path, section.Path, section.Title));
            }
            else if (file.Document.Descendants().FirstOrDefault(n => n.Name.LocalName == "navMap") is { } map)
                foreach (var section in sections) AddPoint(map, file.Path, section.Path, section.Title);
            changed[file.Path] = file.Document;
        }

        void AddSection(string key, string title, IEnumerable<XElement> content)
        {
            var (path, id) = AddResource(key, "xhtml", "application/xhtml+xml");
            changed[path] = Html(title, language, new XElement(Xhtml + "h1", title), content);
            package.Spine.Add(new XElement(package.Root.Name.Namespace + "itemref", new XAttribute("idref", id)));
            sections.Add((path, title));
        }

        (string Path, string Id) AddResource(string key, string extension, string type)
        {
            var ns = package.Root.Name.Namespace;
            for (var i = 1; ; i++)
            {
                var id = "verso-" + key + (i == 1 ? "" : "-" + i);
                var href = id + "." + extension;
                var path = ResolvePath(package.Path, href)!;
                if (package.Root.DescendantsAndSelf().Any(n => (string?)n.Attribute("id") == id) || entries.ContainsKey(path) || changed.ContainsKey(path)) continue;
                var item = new XElement(ns + "item", new XAttribute("id", id), new XAttribute("href", href), new XAttribute("media-type", type));
                package.Root.Element(ns + "manifest")!.Add(item);
                package.Items.Add(id, item);
                return (path, id);
            }
        }
    }

    private static XDocument Html(string title, string language, params object[] content) => new(new XElement(Xhtml + "html",
        new XAttribute(XNamespace.Xml + "lang", language), new XAttribute(XNamespace.Xmlns + "epub", Epub),
        new XElement(Xhtml + "head", new XElement(Xhtml + "title", title)), new XElement(Xhtml + "body", content)));

    private static string RelativeLink(string from, string to)
    {
        static Uri ArchiveUri(string path) => new("https://epub.invalid/" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString)));
        return ArchiveUri(from).MakeRelativeUri(ArchiveUri(to)).ToString();
    }

    private static XElement NavLink(string from, string to, string title) => new(Xhtml + "li",
        new XElement(Xhtml + "a", new XAttribute("href", RelativeLink(from, to)), title));

    private static void AddPoint(XElement map, string from, string to, string title)
    {
        var ns = map.Name.Namespace;
        var order = map.Descendants().Attributes("playOrder").Select(a => int.TryParse(a.Value, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        var id = $"verso-point-{order}";
        while (map.Descendants().Any(n => (string?)n.Attribute("id") == id)) id += "-a";
        map.Add(new XElement(ns + "navPoint", new XAttribute("id", id), new XAttribute("playOrder", order),
            new XElement(ns + "navLabel", new XElement(ns + "text", title)), new XElement(ns + "content", new XAttribute("src", RelativeLink(from, to)))));
    }
}
