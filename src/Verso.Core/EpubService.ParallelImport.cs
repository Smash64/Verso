using System.Text;
using System.Xml.Linq;

namespace Verso.Core;

public static partial class EpubService
{
    private enum ParallelFormat { Verso, LegacyVerso, Libyx, Labelled, LanguagePairs }
    private sealed record ParallelPair(XElement Source, XElement Target, ParallelFormat Format);
    private sealed record ParallelText(XElement Element, string? Source, string? Target, ParallelFormat Format);
    private sealed record ParallelEdition(string Source, string Target, string? PreviousSource = null, string? PreviousTarget = null);

    private sealed class ParallelImport(IReadOnlyList<string> metadata, bool collectDrafts)
    {
        private readonly List<(string? Language, ParagraphDraft Draft)> drafts = [];
        private readonly Dictionary<ParallelEdition, int> editions = [];
        private readonly LanguageSample sourceSample = new();
        private readonly LanguageSample targetSample = new();
        private ParallelEdition? resolvedEdition;
        public bool HasVerso { get; private set; }

        public ParallelEdition? GetEdition() => editions.Count == 0 ? null : resolvedEdition ??= IdentifyEdition();

        private ParallelEdition IdentifyEdition()
        {
            var withKnownTarget = editions.Where(entry => entry.Key.Target != "und").ToArray();
            var primary = (withKnownTarget.Length > 0 ? withKnownTarget : editions.ToArray())
                .GroupBy(entry => entry.Key.Target, StringComparer.OrdinalIgnoreCase)
                .MaxBy(group => group.Sum(entry => entry.Value))!;
            // Prefer a declared source language over rows from the same edition with missing markup.
            var known = primary.Where(entry => entry.Key.Source != "und").ToArray();
            var source = known.Length == 0 ? sourceSample.Detect() : known.MaxBy(entry => entry.Value).Key.Source;
            var target = primary.Key == "und" ? targetSample.Detect() : primary.Key;
            // Some exports copy the original language tag onto both passages and declare the translated
            // language in the package metadata. Re-exports can then contain explicitly reversed tags.
            // Correct names only when sustained text in both roles independently corroborates the swap.
            if (known.Length > 0 && source is not null && primary.Key != "und" && target is not null &&
                !SameLanguage(source, target) &&
                sourceSample.Detect(verifyDeclaration: true) is { } sourceEvidence && SameLanguage(sourceEvidence, target) &&
                targetSample.Detect(verifyDeclaration: true) is { } targetEvidence && SameLanguage(targetEvidence, source))
                return new ParallelEdition(target, source, PreviousSource: source, PreviousTarget: target);
            return new ParallelEdition(source ?? "und", target ?? "und");
        }
        public IReadOnlyList<ParagraphDraft> Drafts => GetEdition() is { } edition
            ? drafts.Where(item => item.Language is null || CanShareEdition(item.Language, edition.PreviousTarget ?? edition.Target))
                .Select(item => item.Draft).ToArray()
            : [];

        public List<ChapterBlock> ReadChapter(XDocument chapter, string chapterId)
        {
            var counterparts = SplitParallelChapter(chapter, chapterId, metadata, sourceLanguage: null);
            var blocks = ReadBlocks(chapter, chapterId);
            if (counterparts.Count == 0) return blocks;
            foreach (var block in blocks)
            {
                var matches = block.Runs.Select(run => counterparts.GetValueOrDefault(run)).OfType<ParallelText>().ToArray();
                if (matches.Length != 1) continue;
                var match = matches[0];
                var edition = new ParallelEdition(match.Source ?? "und", match.Target ?? "und");
                editions[edition] = editions.GetValueOrDefault(edition) + 1;
                HasVerso |= match.Format is ParallelFormat.Verso or ParallelFormat.LegacyVerso;
                sourceSample.Add(block.Paragraph.Text);
                if (!targetSample.IsFull) targetSample.Add(match.Element.Value);
                if (collectDrafts && ReadParallelDraft(block.Paragraph, match.Element) is { } draft)
                    drafts.Add((match.Target, draft));
            }
            return blocks;
        }
    }

    private static void NormalizeParallelChapter(XDocument document, string chapterId, XElement metadata,
        string sourceLanguage, string? translationLanguage)
    {
        if (translationLanguage is null) return;
        SplitParallelChapter(document, chapterId, ReadMetadataLanguages(metadata), sourceLanguage);
    }

    private static string[] ReadMetadataLanguages(XElement metadata) => metadata.Elements(Dc + "language")
        .Select(element => element.Value.Trim()).Where(value => value.Length != 0)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static Dictionary<XText, ParallelText> SplitParallelChapter(XDocument document, string chapterId,
        IReadOnlyList<string> metadata, string? sourceLanguage)
    {
        var counterparts = new Dictionary<XText, ParallelText>();
        var body = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "body");
        if (body is null) return counterparts;
        var languages = metadata.Select(KnownLanguage).OfType<string>().ToArray();
        var hasLanguagePair = languages.Length == 2 && !SameLanguage(languages[0], languages[1]);
        if (sourceLanguage is null && !hasLanguagePair && !body.Descendants().Any(element =>
            element.Attribute("data-role") is not null ||
            ((string?)element.Attribute("class") is { } css &&
             (css.Contains("original", StringComparison.Ordinal) || css.Contains("translation", StringComparison.Ordinal) ||
              css.Contains("parallel-", StringComparison.Ordinal) || css.Contains("bilingual-", StringComparison.Ordinal)))))
            return counterparts;
        var pairs = new List<ParallelPair>();
        var parents = body.DescendantsAndSelf().Where(element => !element.AncestorsAndSelf().Any(IsProtected)).ToArray();
        foreach (var parent in parents)
        {
            var children = parent.Elements().Where(element => !Class(element, ParallelSeparatorClass)).ToArray();
            if (children.Length < 2) continue;
            var guesses = new List<(ParallelPair Pair, int Index, bool SourceFirst)>();
            for (var i = 0; i + 1 < children.Length; i++)
            {
                var left = children[i];
                var right = children[i + 1];
                var leftRole = ParallelRole(left);
                var rightRole = ParallelRole(right);
                var explicitPair = leftRole is not null && rightRole is not null &&
                    leftRole.Value.Format == rightRole.Value.Format && leftRole.Value.Source != rightRole.Value.Source;
                if (!explicitPair && (leftRole is not null || rightRole is not null)) continue;
                if (!explicitPair && !hasLanguagePair) continue;
                if (left.Name != right.Name || IsProtected(left) || IsProtected(right) ||
                    HasNestedBlock(left) || HasNestedBlock(right) ||
                    FirstParallelText(left) is null || FirstParallelText(right) is null) continue;

                if (explicitPair)
                {
                    var (format, originalFirst) = leftRole!.Value;
                    pairs.Add(originalFirst ? new(left, right, format) : new(right, left, format));
                    i++;
                }
                else if (ReadLanguage(left) is { } leftLanguage && ReadLanguage(right) is { } rightLanguage)
                {
                    var sourceFirst = SameLanguage(leftLanguage, languages[0]) && SameLanguage(rightLanguage, languages[1]);
                    var targetFirst = SameLanguage(leftLanguage, languages[1]) && SameLanguage(rightLanguage, languages[0]);
                    if (sourceFirst || targetFirst)
                    {
                        guesses.Add((sourceFirst ? new(left, right, ParallelFormat.LanguagePairs) :
                            new(right, left, ParallelFormat.LanguagePairs), i, sourceFirst));
                        i++;
                    }
                }
            }
            // A foreign quotation or a translated heading can use a different lang attribute in otherwise monolingual prose.
            var grouped = Class(parent, "bilingual") || Class(parent, "parallel") || Class(parent, "bilingual-pair");
            if (grouped && guesses.Count == 1) pairs.Add(guesses[0].Pair);
            else
                for (var i = 0; i < guesses.Count; i++)
                {
                    var guess = guesses[i];
                    var aligned =
                        (i > 0 && guesses[i - 1].Index == guess.Index - 2 && guesses[i - 1].SourceFirst == guess.SourceFirst) ||
                        (i + 1 < guesses.Count && guesses[i + 1].Index == guess.Index + 2 && guesses[i + 1].SourceFirst == guess.SourceFirst);
                    if (aligned && BlockTags.Contains(guess.Pair.Source.Name.LocalName)) pairs.Add(guess.Pair);
                }
        }

        var consumed = new HashSet<XElement>();
        foreach (var pair in pairs)
        {
            if (pair.Source.Ancestors().Any(consumed.Contains) || pair.Target.Ancestors().Any(consumed.Contains)) continue;
            var anchor = FirstParallelText(pair.Source)!;
            var source = ReadLanguage(pair.Source);
            var target = ReadLanguage(pair.Target);
            if (pair.Format == ParallelFormat.Libyx)
            {
                target ??= languages.FirstOrDefault();
                if (source is not null && target is not null && SameLanguage(source, target)) source = null;
                source ??= languages.FirstOrDefault(language => target is not null && !SameLanguage(language, target));
                if (source is null && target is not null && ReadLanguage(document.Root) is { } documentLanguage &&
                    !SameLanguage(documentLanguage, target)) source = documentLanguage;
            }
            else
            {
                source ??= languages.FirstOrDefault(language => target is null || !SameLanguage(language, target));
                target ??= languages.FirstOrDefault(language => source is null || !SameLanguage(language, source));
            }
            counterparts[anchor] = new ParallelText(pair.Target, source, target, pair.Format);
            consumed.Add(pair.Source);
            consumed.Add(pair.Target);
            pair.Target.Remove();
            RetainParallelAnchors(pair.Source, pair.Target);
            if (pair.Format == ParallelFormat.Verso)
            {
                var wrapper = pair.Source.Parent is { } parent && Class(parent, ParallelPairClass) ? parent : null;
                // Moving nodes restores the original inline run list and keeps its anchors.
                var content = pair.Source.Nodes().ToArray();
                pair.Source.RemoveNodes();
                var originalLocation = wrapper ?? pair.Source;
                var anchors = new[] { wrapper, pair.Source }.OfType<XElement>()
                    .SelectMany(element => element.Attributes().Where(attribute => attribute.Name == "id" || attribute.Name == XNamespace.Xml + "id"))
                    .DistinctBy(attribute => attribute.Value).Select(attribute => new XElement(pair.Source.Name, new XAttribute(attribute)));
                originalLocation.ReplaceWith(anchors, content);
            }
            else if (pair.Format == ParallelFormat.Libyx)
                RemoveClass(pair.Source, "libyx-original");
        }

        // Older Verso editions placed a single translation span after the source inline run(s).
        if (body.Descendants().Any(element => Class(element, "verso-parallel-translation")))
        {
            foreach (var block in ReadBlocks(document, chapterId))
            {
                var marker = block.InlineNodes.OfType<XElement>().FirstOrDefault(element => Class(element, "verso-parallel-translation"));
                if (marker is null) continue;
                var anchor = block.InlineNodes.TakeWhile(node => node != marker).SelectMany(EnumerateReadingNodes).OfType<XText>()
                    .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text.Value));
                if (anchor is null) continue;
                var target = ReadLanguage(marker) ?? languages.FirstOrDefault();
                var source = ReadLanguage(block.Container) ?? languages.FirstOrDefault(language => target is null || !SameLanguage(language, target)) ?? target;
                counterparts[anchor] = new ParallelText(marker, source, target, ParallelFormat.LegacyVerso);
                marker.Remove();
            }
        }

        if (sourceLanguage is not null)
        {
            foreach (var style in document.Descendants().Where(element =>
                (element.Name.LocalName == "style" && element.Value.TrimStart().StartsWith(ParallelStyleSignature, StringComparison.Ordinal)) ||
                (element.Name.LocalName == "link" &&
                 ((string?)element.Attribute("href"))?.EndsWith("/libyx-bilingual.css", StringComparison.OrdinalIgnoreCase) == true) ||
                (element.Name.LocalName == "link" && (string?)element.Attribute("href") == "libyx-bilingual.css")).ToArray())
                style.Remove();
            foreach (var leftover in body.Descendants().Where(element => Class(element, "libyx-original")).ToArray())
                RemoveClass(leftover, "libyx-original");
            if (counterparts.Count > 0 && document.Root is { } root)
            {
                SetLanguage(root, sourceLanguage);
                SetLanguage(body, sourceLanguage);
            }
        }
        return counterparts;
    }

    private static bool HasNestedBlock(XElement element) => element.Descendants().Any(child => BlockTags.Contains(child.Name.LocalName));
    private static XText? FirstParallelText(XElement element) => EnumerateReadingNodes(element)
        .OfType<XText>().FirstOrDefault(text => !string.IsNullOrWhiteSpace(text.Value));

    private static bool Class(XElement element, string token) => HasToken((string?)element.Attribute("class"), token);

    private static void RemoveClass(XElement element, string token)
    {
        var remaining = ((string?)element.Attribute("class") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(value => value != token).ToArray();
        element.SetAttributeValue("class", remaining.Length == 0 ? null : string.Join(' ', remaining));
    }

    private static (ParallelFormat Format, bool Source)? ParallelRole(XElement element)
    {
        if (Class(element, "verso-parallel-source")) return (ParallelFormat.Verso, true);
        if (Class(element, "verso-parallel-translation")) return (ParallelFormat.Verso, false);
        if (Class(element, "libyx-original"))
            return (string?)element.Attribute("data-epyx-untranslated") == "true" ? null : (ParallelFormat.Libyx, true);
        if (Class(element, "libyx-translation")) return (ParallelFormat.Libyx, false);
        if (Class(element, "bilingual-source") || Class(element, "parallel-source") || Class(element, "original") ||
            (string?)element.Attribute("data-role") is "source" or "original")
            return (ParallelFormat.Labelled, true);
        if (Class(element, "bilingual-translation") || Class(element, "parallel-translation") || Class(element, "translation") ||
            (string?)element.Attribute("data-role") is "target" or "translation")
            return (ParallelFormat.Labelled, false);
        return null;
    }

    private static string? ReadLanguage(XElement? element) =>
        KnownLanguage((string?)element?.Attribute(XNamespace.Xml + "lang")) ?? KnownLanguage((string?)element?.Attribute("lang"));

    private static string? KnownLanguage(string? tag) => ValidLanguage(tag) is { } code && code is not ("und" or "mul" or "zxx") ? code : null;

    private static string? ValidLanguage(string? value)
    {
        if (value is null) return null;
        var code = value.Trim();
        if (code.Length > 35 || !LanguageTag.IsMatch(code)) return null;
        return string.Join('-', code.Split('-').Select((part, index) => index == 0 ? part.ToLowerInvariant() :
            part.Length == 2 ? part.ToUpperInvariant() : part.Length == 4 ? char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant() :
            part.ToLowerInvariant()));
    }

    private static bool SameLanguage(string a, string b) => a.Split('-')[0].Equals(b.Split('-')[0], StringComparison.OrdinalIgnoreCase);

    private static bool CanShareEdition(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
        (!a.Contains('-') || !b.Contains('-')) && SameLanguage(a, b);

    private static void RetainParallelAnchors(XElement source, XElement target)
    {
        var xmlId = XNamespace.Xml + "id";
        var kept = source.DescendantsAndSelf().SelectMany(element => element.Attributes().Where(attr => attr.Name == "id" || attr.Name == xmlId))
            .Select(attr => attr.Value).ToHashSet(StringComparer.Ordinal);
        var anchor = target.Attribute("id") ?? target.Attribute(xmlId);
        if (anchor is not null && !source.Attributes().Any(attr => attr.Name == "id" || attr.Name == xmlId) && kept.Add(anchor.Value))
            source.SetAttributeValue(anchor.Name, anchor.Value);
        foreach (var attribute in target.DescendantsAndSelf()
                     .SelectMany(element => element.Attributes().Where(attr => attr.Name == "id" || attr.Name == xmlId)))
            if (kept.Add(attribute.Value))
                source.AddFirst(new XElement(source.Name.Namespace + "span", new XAttribute(attribute)));
    }

    private static ParagraphDraft? ReadParallelDraft(BookParagraph source, XElement target)
    {
        var content = EnumerateReadingNodes(target).ToArray();
        var nodes = content.OfType<XText>().ToArray();
        var first = Array.FindIndex(nodes, node => !string.IsNullOrWhiteSpace(node.Value));
        if (first < 0) return null;
        var last = Array.FindLastIndex(nodes, node => !string.IsNullOrWhiteSpace(node.Value));
        var index = -first;
        var breaks = new Dictionary<int, int>();
        foreach (var node in content)
        {
            if (node is XText) index++;
            else if (index > 0 && index <= last - first) breaks[index] = breaks.GetValueOrDefault(index) + 1;
        }
        var matchesBreaks = breaks.Count == (source.HardBreaks?.Count ?? 0) &&
            breaks.All(entry => source.HardBreaks?.GetValueOrDefault(entry.Key) == entry.Value);
        if (last - first + 1 == source.TextRuns.Count && matchesBreaks)
            return new(source.Id, nodes[first..(last + 1)].Select(node => ReadingRun(node.Value)).ToArray());

        var display = new StringBuilder();
        foreach (var node in content)
            if (node is XText text) display.Append(ReadingRun(text.Value)); else display.Append('\n');
        return new(source.Id, source.EditDisplayDraft(null, display.ToString().Trim()));

        string ReadingRun(string text) => source.PreserveWhitespace ? text : BookParagraph.FlattenSoftBreaks(text);
    }
}
