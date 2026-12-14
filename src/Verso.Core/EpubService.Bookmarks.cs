using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Verso.Core;

public static partial class EpubService
{
    private static IEnumerable<NavigationFile> ReadBookmarkFiles(PackageInfo package,
        Dictionary<string, ZipArchiveEntry> entries, Dictionary<string, XDocument>? changed = null)
    {
        var nav = package.Items.Values.FirstOrDefault(item => HasToken((string?)item.Attribute("properties"), "nav"));
        var ncx = package.Items.GetValueOrDefault((string?)package.Spine.Attribute("toc") ?? "") ??
            package.Items.Values.FirstOrDefault(item => (string?)item.Attribute("media-type") == "application/x-dtbncx+xml");
        foreach (var (item, isNavigation) in new[] { (nav, true), (ncx, false) })
        {
            var path = ResolvePath(package.Path, (string?)item?.Attribute("href"));
            if (path is null || !entries.TryGetValue(path, out var entry)) continue;
            XDocument document;
            try { document = changed?.GetValueOrDefault(path) ?? ReadXml(entry); }
            catch (XmlException) { continue; }
            var labels = new List<NavigationLabel>();
            if (isNavigation)
            {
                var toc = document.Descendants().FirstOrDefault(node =>
                    node.Name.LocalName == "nav" && HasToken((string?)node.Attribute(Epub + "type"), "toc"));
                if (toc is not null)
                    foreach (var link in toc.Descendants().Where(node => node.Name.LocalName == "a"))
                        Add(link, (string?)link.Attribute("href"), Math.Max(0, link.Ancestors().Count(node => node.Name.LocalName == "li") - 1));
            }
            else
            {
                foreach (var point in document.Descendants().Where(node => node.Name.LocalName == "navPoint"))
                {
                    var source = point.Elements().FirstOrDefault(node => node.Name.LocalName == "content");
                    var label = point.Elements().FirstOrDefault(node => node.Name.LocalName == "navLabel")?
                        .Elements().FirstOrDefault(node => node.Name.LocalName == "text");
                    if (label is not null)
                        Add(label, (string?)source?.Attribute("src"), point.Ancestors().Count(node => node.Name.LocalName == "navPoint"));
                }
            }
            yield return new NavigationFile(path, document, labels);

            void Add(XElement label, string? href, int depth)
            {
                // A scheme is external even when it has no slash, such as mailto: or urn:.
                var chapter = ResolvePath(path, href);
                var title = CollapseSpace(label.Value);
                if (chapter is null || title.Length == 0 || label.AncestorsAndSelf().Any(IsProtected)) return;
                var split = href!.IndexOf('#');
                var fragment = split < 0 ? "" : Uri.UnescapeDataString(href[(split + 1)..]);
                labels.Add(new NavigationLabel(Hash($"{chapter}#{fragment}\0{title}"), title, chapter, fragment, depth, label));
            }
        }
    }

    private static string? FindBookmarkParagraph(XDocument chapter, IReadOnlyList<ChapterBlock> blocks, string fragment)
    {
        if (fragment.Length == 0) return blocks.FirstOrDefault()?.Paragraph.Id;
        var anchor = chapter.Descendants().FirstOrDefault(element =>
            ((string?)element.Attribute("id") ?? (string?)element.Attribute(XNamespace.Xml + "id") ??
                (element.Name.LocalName == "a" ? (string?)element.Attribute("name") : null)) == fragment);
        if (anchor is null) return blocks.FirstOrDefault()?.Paragraph.Id;
        return (blocks.FirstOrDefault(block => block.InlineNodes.OfType<XElement>().Any(node =>
                    node == anchor || anchor.Ancestors().Contains(node))) ??
                blocks.FirstOrDefault(block => XNode.CompareDocumentOrder(anchor, block.Runs[0]) <= 0) ??
                blocks.LastOrDefault())?.Paragraph.Id;
    }

    public static string? SavedBookmarkTitle(BookDocument book, BookBookmark bookmark,
        IReadOnlyDictionary<string, SavedParagraph> paragraphs, IReadOnlyDictionary<string, string>? titles = null)
    {
        if (titles?.TryGetValue(bookmark.Id, out var direct) == true && !string.IsNullOrWhiteSpace(direct)) return direct;
        if (bookmark.ParagraphId is not { } id || !paragraphs.TryGetValue(id, out var saved) || saved.Origin == "keep-source")
            return null;
        var paragraph = book.Chapters.FirstOrDefault(chapter => chapter.Id == bookmark.ChapterId)?.Paragraphs
            .FirstOrDefault(paragraph => paragraph.Id == id);
        return paragraph is not null && CollapseSpace(paragraph.Text) == bookmark.Title ? CollapseSpace(paragraph.DisplayDraft(saved)) : null;
    }

    private static void UpdateBookmarks(PackageInfo package, Dictionary<string, ZipArchiveEntry> entries,
        Dictionary<string, XDocument> changed, BookDocument book, IReadOnlyDictionary<string, SavedParagraph> paragraphs,
        IReadOnlyDictionary<string, string>? titles)
    {
        var translated = book.Bookmarks.Select(bookmark => (bookmark.Id, Value: SavedBookmarkTitle(book, bookmark, paragraphs, titles)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .ToDictionary(item => item.Id, item => item.Value!, StringComparer.Ordinal);
        if (translated.Count == 0) return;
        foreach (var file in ReadBookmarkFiles(package, entries))
        {
            var document = changed.GetValueOrDefault(file.Path) ?? file.Document;
            var updated = false;
            foreach (var label in file.Labels)
            {
                if (!translated.TryGetValue(label.Id, out var text)) continue;
                var targets = document == file.Document ? [label.Element] :
                    document.Descendants(label.Element.Name).Where(element =>
                        element.Ancestors().Any(parent => parent.Name.LocalName == "nav" && HasToken((string?)parent.Attribute(Epub + "type"), "toc")) &&
                        (string?)element.Attribute("href") == (string?)label.Element.Attribute("href")).ToArray();
                foreach (var target in targets)
                {
                    var runs = target.DescendantNodes().OfType<XText>().Where(node => !string.IsNullOrWhiteSpace(node.Value) &&
                        !node.Ancestors().Any(IsProtected)).ToArray();
                    if (runs.Length == 0) continue;
                    runs[0].Value = CollapseSpace(XmlConvert.VerifyXmlChars(text));
                    foreach (var run in runs.Skip(1)) run.Value = "";
                    updated = true;
                }
            }
            if (updated) changed[file.Path] = document;
        }
    }

    private sealed record NavigationLabel(string Id, string Title, string ChapterId, string Fragment, int Depth, XElement Element);
    private sealed record NavigationFile(string Path, XDocument Document, List<NavigationLabel> Labels);
}
