using System.Xml.Linq;

namespace Verso.Core;

public static partial class EpubService
{
    private static Dictionary<string, BookSectionKind> ReadSectionRoles(PackageInfo package, IEnumerable<NavigationFile> navigation)
    {
        var roles = new Dictionary<string, BookSectionKind>(StringComparer.Ordinal);
        foreach (var file in navigation)
        {
            foreach (var nav in file.Document.Descendants().Where(element => element.Name.LocalName == "nav"))
            {
                var type = (string?)nav.Attribute(Epub + "type");
                if (HasToken(type, "toc")) roles.TryAdd(file.Path, BookSectionKind.Contents);
                if (!HasToken(type, "landmarks")) continue;
                foreach (var link in nav.Descendants().Where(element => element.Name.LocalName == "a"))
                    Add(file.Path, (string?)link.Attribute("href"), (string?)link.Attribute(Epub + "type"));
            }
        }
        var guide = package.Root.Element(package.Root.Name.Namespace + "guide");
        if (guide is not null)
            foreach (var entry in guide.Elements())
                Add(package.Path, (string?)entry.Attribute("href"), (string?)entry.Attribute("type"));
        return roles;

        void Add(string from, string? href, string? type)
        {
            // A landmark inside a multi-section file is not a role for the whole file.
            if (href is null || href.Contains('#') || SectionRole(type) is not { } role) return;
            if (ResolvePath(from, href) is { } path) roles.TryAdd(path, role);
        }
    }

    private static BookSectionKind IdentifySection(IReadOnlyList<ChapterBlock> blocks, BookSectionKind? landmark, string title, string path)
    {
        var last = blocks[^1].Runs[^1];
        foreach (var ancestor in blocks[0].Runs[0].Ancestors())
        {
            if (SectionRole((string?)ancestor.Attribute(Epub + "type")) is { } role && last.Ancestors().Contains(ancestor))
                return role;
            if (ancestor.Name.LocalName == "body") break;
        }
        if (landmark is { } known) return known;
        var label = title.ToLowerInvariant().Replace('’', '\'').Trim(' ', ':', '：', '.', '。', '-', '–');
        return label switch
        {
            "cover" or "封面" or "couverture" or "capa" or "copertina" or "portada" or "umschlag" or "表紙" => BookSectionKind.Cover,
            "title page" or "扉页" or "標題頁" or "书名页" or "page de titre" or "página do título" or "folha de rosto" or "portadilla" or "titelseite" or "frontespizio" => BookSectionKind.TitlePage,
            "copyright" or "copyright page" or "版权" or "版权页" or "版權頁" or "droits d'auteur" or "mentions légales" or "direitos autorais" or "colofão" or "impressum" or "derechos de autor" or "奥付" => BookSectionKind.Copyright,
            "contents" or "table of contents" or "目录" or "目錄" or "目次" or "sommaire" or "table des matières" or "índice" or "sumário" or "inhaltsverzeichnis" or "indice" => BookSectionKind.Contents,
            "dedication" or "献辞" or "题献" or "dédicace" or "dedicatória" or "dedicatoria" or "widmung" or "dedica" => BookSectionKind.Dedication,
            "preface" or "foreword" or "前言" or "序言" or "préface" or "avant-propos" or "prefácio" or "prólogo" or "vorwort" or "prefazione" => BookSectionKind.Preface,
            "notes" or "endnotes" or "footnotes" or "注释" or "注釋" or "notas" or "note" or "anmerkungen" => BookSectionKind.Notes,
            "appendix" or "appendices" or "附录" or "附錄" or "annexes" or "annexe" or "apêndice" or "anexo" or "anhang" or "appendice" => BookSectionKind.Appendix,
            "bibliography" or "参考文献" or "參考文獻" or "bibliographie" or "bibliografia" or "bibliografía" or "literaturverzeichnis" => BookSectionKind.Bibliography,
            _ => SectionRole(Path.GetFileNameWithoutExtension(path)) ?? BookSectionKind.Body
        };
    }

    private static BookSectionKind? SectionRole(string? types)
    {
        foreach (var type in (types ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var role = type switch
            {
                "cover" => BookSectionKind.Cover,
                "title-page" or "titlepage" => BookSectionKind.TitlePage,
                "copyright" or "copyright-page" or "colophon" => BookSectionKind.Copyright,
                "toc" => BookSectionKind.Contents,
                "dedication" => BookSectionKind.Dedication,
                "preface" or "foreword" => BookSectionKind.Preface,
                "notes" or "rearnotes" or "endnotes" or "footnotes" => BookSectionKind.Notes,
                "appendix" => BookSectionKind.Appendix,
                "bibliography" => BookSectionKind.Bibliography,
                _ => (BookSectionKind?)null
            };
            if (role.HasValue) return role;
        }
        return null;
    }
}
