using System.Xml.Linq;

namespace Verso.Core;

[Flags]
public enum EpubParts { None = 0, Source = 1, Translation = 2, Glossary = 4, Style = 8 }

public sealed record ExportTerm(string Category, string Source, string Target, string Note = "");
public sealed record EpubSupplement(IReadOnlyList<ExportTerm> Terms, string Voice, string GlossaryTitle = "词汇对照表", string StyleTitle = "文风");

public sealed record EpubExportOptions(
    bool Bilingual = false,
    bool OriginalFirst = true,
    bool SmallerComparison = false,
    bool LighterComparison = false, EpubParts? Contents = null, bool LargerPrimary = false)
{
    public EpubParts Parts => Contents ?? (Bilingual ? EpubParts.Source | EpubParts.Translation : EpubParts.Translation);
    public bool SourceIncluded => Parts.HasFlag(EpubParts.Source);
    public bool TranslationIncluded => Parts.HasFlag(EpubParts.Translation);
    public bool Parallel => SourceIncluded && TranslationIncluded;
}

public static partial class EpubService
{
    private const string ParallelSourceClass = "verso-parallel-source";
    private const string ParallelTranslationClass = "verso-parallel-translation";
    private const string ParallelComparisonClass = "verso-parallel-comparison";
    private const string ParallelPairClass = "verso-parallel-pair";
    private const string ParallelSeparatorClass = "verso-parallel-separator";
    private const string ParallelStyleSignature = "/* Verso parallel edition */";

    private static void AppendBilingual(ChapterBlock block, IReadOnlyList<string> runs, string sourceLanguage,
        string targetLanguage, bool originalFirst)
    {
        var source = ParallelSpan(block, ParallelSourceClass, sourceLanguage, comparison: !originalFirst);
        var translated = ParallelSpan(block, ParallelTranslationClass, targetLanguage, comparison: originalFirst);
        var replacements = block.Runs.Select((node, index) => (Node: node, Text: runs[index]))
            .ToDictionary(item => item.Node, item => item.Text);
        translated.Add(block.InlineNodes.Select(CloneInline));

        var pair = new XElement(block.Container.Name.Namespace + "span", new XAttribute("class", ParallelPairClass),
            originalFirst ? source : translated,
            new XElement(block.Container.Name.Namespace + "br", new XAttribute("class", ParallelSeparatorClass)),
            originalFirst ? translated : source);
        block.InlineNodes[0].AddBeforeSelf(pair);
        foreach (var node in block.InlineNodes)
        {
            node.Remove();
            source.Add(node);
        }
        return;

        XNode? CloneInline(XNode node)
        {
            if (node is XText text) return new XText(replacements.GetValueOrDefault(text, text.Value));
            if (node is not XElement element || IsProtected(element)) return null;
            return new XElement(element.Name,
                element.Attributes().Where(attribute => attribute.Name.LocalName is not ("id" or "lang") &&
                    !(attribute.Name.LocalName == "name" && element.Name.LocalName == "a")).Select(a => new XAttribute(a)),
                element.Nodes().Select(CloneInline));
        }
    }

    private static XElement ParallelSpan(ChapterBlock block, string role, string language, bool comparison)
    {
        var span = new XElement(block.Container.Name.Namespace + "span",
            new XAttribute("class", comparison ? role + " " + ParallelComparisonClass : role));
        SetLanguage(span, language);
        return span;
    }

    private static void AddParallelStyles(XDocument document, string sourceLanguage, string targetLanguage, EpubExportOptions options)
    {
        if (document.Root is not { } root || root.Name.LocalName != "html") return;
        var head = root.Element(root.Name.Namespace + "head");
        if (head is null)
        {
            head = new XElement(root.Name.Namespace + "head");
            root.AddFirst(head);
        }

        var primarySize = options.LargerPrimary ? $".{ParallelPairClass} > span:first-child {{ font-size:1.10em !important; }}" : "";
        var comparisonSize = options.SmallerComparison ? "font-size:0.9em !important;" : "";
        var comparisonColor = options.LighterComparison ? "opacity:0.82 !important;" : "";
        // Embedded CSS and local family fallbacks work offline, including on devices without the first choice.
        var rules = $$"""
            {{ParallelStyleSignature}}
            .{{ParallelPairClass}} { display:block !important; float:none !important; white-space:inherit; }
            .{{ParallelPairClass}} > .{{ParallelSeparatorClass}} { display:none !important; }
            .{{ParallelPairClass}} > .{{ParallelSourceClass}}, .{{ParallelPairClass}} > .{{ParallelTranslationClass}} {
                display:block !important; position:static !important; float:none !important;
                color:inherit !important; font-size:inherit !important; opacity:1 !important;
            }
            {{primarySize}}
            .{{ParallelSourceClass}} { font-family:{{ParallelFontFamily(sourceLanguage)}} !important; }
            .{{ParallelTranslationClass}} { font-family:{{ParallelFontFamily(targetLanguage)}} !important; }
            .{{ParallelSourceClass}} *:not([lang]), .{{ParallelTranslationClass}} * { font-family:inherit !important; }
            .{{ParallelPairClass}} > .{{ParallelComparisonClass}} { margin:0.35em 0 0.65em; {{comparisonSize}}{{comparisonColor}} }
            """;
        head.Add(new XElement(root.Name.Namespace + "style", new XAttribute("type", "text/css"), new XCData(rules)));
    }

    private static string ParallelFontFamily(string language)
    {
        var normalized = language.ToLowerInvariant();
        var components = normalized.Split('-');
        var primary = components[0];
        var prefix = primary switch
        {
            "zh" or "yue" when components.Contains("hant") ||
                !components.Contains("hans") && (primary == "yue" || components.Any(part => part is "tw" or "hk" or "mo")) =>
                "'Source Han Serif TC', 'Noto Serif CJK TC', 'Songti TC', 'PMingLiU'",
            "zh" or "yue" => "'Source Han Serif SC', 'Noto Serif CJK SC', 'Songti SC', 'SimSun'",
            "ja" => "'Source Han Serif JP', 'Noto Serif CJK JP', 'Hiragino Mincho ProN', 'Yu Mincho', 'MS Mincho'",
            "ko" => "'Source Han Serif KR', 'Noto Serif CJK KR', 'AppleMyungjo', 'Batang'",
            "ar" or "fa" or "ur" => "'Noto Naskh Arabic', 'Amiri', 'Traditional Arabic'",
            "he" => "'Noto Serif Hebrew', 'SBL Hebrew', 'David'",
            "ru" or "uk" or "be" or "bg" or "mk" or "sr" when !components.Contains("latn") =>
                "'PT Serif', 'Noto Serif', 'Georgia', 'Times New Roman'",
            "el" => "'Gentium Plus', 'Noto Serif', 'Georgia', 'Times New Roman'",
            "th" => "'Noto Serif Thai', 'Th Sarabun New', 'Leelawadee UI'",
            "hi" or "mr" or "ne" => "'Noto Serif Devanagari', 'Kohinoor Devanagari', 'Nirmala UI'",
            "bn" => "'Noto Serif Bengali', 'Kohinoor Bangla', 'Nirmala UI'",
            "ta" => "'Noto Serif Tamil', 'Tamil MN', 'Nirmala UI'",
            "km" => "'Noto Serif Khmer', 'Khmer MN', 'Khmer UI'",
            "my" => "'Noto Serif Myanmar', 'Myanmar MN', 'Myanmar Text'",
            _ => "'Literata', 'Charis SIL', 'Noto Serif', 'Georgia', 'Times New Roman'"
        };
        return prefix + ", serif";
    }
}
