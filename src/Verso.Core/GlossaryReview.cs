using System.Globalization;
using System.Text;

namespace Verso.Core;

public sealed record TermChange(string Source, string Previous, string Preferred);

/// <summary>Finds literal names and terms, including overlapping names, in reading order.</summary>
public sealed class TermIndex
{
    private sealed class Node
    {
        internal readonly Dictionary<char, int> Next = [];
        internal readonly List<string> Matches = [];
        internal int Failure;
    }
    private readonly List<Node> nodes = [new()];

    public TermIndex(IEnumerable<string> terms)
    {
        foreach (var term in terms.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var at = 0;
            foreach (var c in term)
            {
                var key = char.ToUpperInvariant(c);
                if (!nodes[at].Next.TryGetValue(key, out var next))
                {
                    next = nodes.Count;
                    nodes[at].Next.Add(key, next);
                    nodes.Add(new());
                }
                at = next;
            }
            nodes[at].Matches.Add(term);
        }
        var queue = new Queue<int>(nodes[0].Next.Values);
        while (queue.TryDequeue(out var at))
            foreach (var (key, next) in nodes[at].Next)
            {
                var fallback = nodes[at].Failure;
                while (fallback != 0 && !nodes[fallback].Next.ContainsKey(key)) fallback = nodes[fallback].Failure;
                var link = nodes[fallback].Next.GetValueOrDefault(key);
                nodes[next].Failure = link;
                nodes[next].Matches.AddRange(nodes[link].Matches);
                queue.Enqueue(next);
            }
    }

    public IEnumerable<(int Start, string Term)> Find(string text) => Find(text, wholeWords: true);

    internal IEnumerable<(int Start, string Term)> Find(string text, bool wholeWords)
    {
        var at = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var key = char.ToUpperInvariant(text[i]);
            while (at != 0 && !nodes[at].Next.ContainsKey(key)) at = nodes[at].Failure;
            at = nodes[at].Next.GetValueOrDefault(key);
            foreach (var term in nodes[at].Matches)
            {
                var start = i + 1 - term.Length;
                if (!wholeWords || (start == 0 || !Alphabetic(text[start]) || !Alphabetic(text[start - 1])) &&
                    (i + 1 == text.Length || !Alphabetic(text[i]) || !Alphabetic(text[i + 1])))
                    yield return (start, term);
            }
        }
    }

    public Dictionary<string, int> Count(IEnumerable<BookChapter> chapters)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (nodes.Count == 1) return counts;
        foreach (var paragraph in chapters.SelectMany(ch => ch.Paragraphs))
            foreach (var (_, term) in Find(paragraph.Text)) counts[term] = counts.GetValueOrDefault(term) + 1;
        return counts;
    }

    private static bool Alphabetic(char c) =>
        !(c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af' or >= '\uf900' and <= '\ufaff') &&
        (char.IsLetterOrDigit(c) || c == '_' || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark);
}

public sealed class GlossaryRevision
{
    private readonly TermIndex sources;
    private readonly TermIndex spellings;
    private readonly ILookup<string, TermChange> changes;

    private readonly bool strict;
    public GlossaryRevision(IEnumerable<TermChange> proposed, bool strict = false)
    {
        this.strict = strict;
        var rules = proposed.Where(r => r.Source.Length > 0 && r.Previous.Length > 0 && r.Preferred.Length > 0).Distinct().ToArray();
        changes = rules.ToLookup(r => r.Previous, StringComparer.OrdinalIgnoreCase);
        sources = new(rules.Select(r => r.Source));
        spellings = new(rules.SelectMany(r => new[] { r.Previous, r.Preferred }));
    }

    private IReadOnlySet<string>? included;
    public GlossaryRevision RestrictTo(IReadOnlySet<string> ids)
    {
        var copy = (GlossaryRevision)MemberwiseClone();
        copy.included = ids;
        return copy;
    }
    public SavedParagraph? Apply(BookParagraph paragraph, SavedParagraph saved)
    {
        if (included != null && !included.Contains(paragraph.Id)) return null;
        if (saved.Origin == "keep-source") return null;
        var present = sources.Find(paragraph.Text).Select(hit => hit.Term).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (present.Count == 0) return null;
        var runs = paragraph.SafeRuns(saved).ToArray();
        var offsets = new int[runs.Length + 1];
        for (var i = 0; i < runs.Length; i++) offsets[i + 1] = offsets[i] + runs[i].Length;
        var edits = new List<(int Start, int Length, string Value)>();
        var consumed = 0;
        var text = string.Concat(runs);
        foreach (var (start, term) in spellings.Find(text).OrderBy(hit => hit.Start).ThenByDescending(hit => hit.Term.Length))
        {
            if (start < consumed) continue;
            var end = start + term.Length;
            if (paragraph.HardBreaks?.Keys.Any(i => offsets[i] > start && offsets[i] < end) == true) continue;
            var replacement = changes[term].Where(rule => present.Contains(rule.Source)).Select(rule => rule.Preferred).Distinct().ToArray();
            if (replacement.Length > 1) { if (strict) consumed = end; continue; }
            // A longer canonical spelling shields names nested inside it.
            consumed = end;
            if (replacement.Length == 1 && !text.AsSpan(start, term.Length).SequenceEqual(replacement[0]))
                edits.Add((start, term.Length, replacement[0]));
        }
        if (edits.Count == 0) return null;
        for (var n = edits.Count - 1; n >= 0; n--)
        {
            var edit = edits[n];
            var end = edit.Start + edit.Length;
            for (var i = 0; i < runs.Length; i++)
            {
                var left = Math.Max(edit.Start, offsets[i]);
                var right = Math.Min(end, offsets[i + 1]);
                if (left >= right) continue;
                runs[i] = runs[i].Remove(left - offsets[i], right - left).Insert(left - offsets[i], left == edit.Start ? edit.Value : "");
            }
        }
        return saved with { TextRuns = runs, Origin = "manual:glossary", SavedAt = DateTimeOffset.UtcNow };
    }
}
