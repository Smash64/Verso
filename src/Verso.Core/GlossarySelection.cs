using System.Text.RegularExpressions;

namespace Verso.Core;

// One multi-pattern scan over the original text, independent of the model's frequency estimates.
public static partial class GlossarySelection
{
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "il","ils","elle","elles","je","tu","nous","vous","ce","ces","ça","cette","celui","celle",
        "le","la","les","des","une","un","et","ou","dans","de","du","sur","pour","mais","que","qui",
        "the","this","that","those","these","it","he","she","you","we","they","and","of","in","to",
        "ibid","ibidem","idem","op. cit","cf","p","pp","page","chapitre","chapter","vol","fig","etc",
        "ele","ela","eles","elas","os","as","um","uma","der","die","das","und","他","她","他们","我们","这个","那个","但是","所以"
    };

    [GeneratedRegex(@"^(?:[IVXLCDM]{2,}|[\d\W_]+|(?:chapitre|chapter|vol|page|pp?)\.?\s*\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    public static bool Meaningful(string raw)
    {
        var s = raw.Trim(' ', '.', ',', ':', ';', '(', ')', '[', ']', '“', '”', '«', '»');
        return s.Length is >= 2 and <= 150 && s.Any(char.IsLetter) && !s.Any(char.IsControl) &&
            !s.Contains("://") && !s.Contains('@') && !Noise.Contains(s) && !Marker().IsMatch(s);
    }

    public static HashSet<string> Choose(IEnumerable<PreparedEntry> candidates, IReadOnlyList<BookChapter> chapters, CancellationToken token)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var rows = candidates.Where(e => Meaningful(e.Source)).DistinctBy(e => e.Source, cmp).ToArray();
        var index = new TermIndex(rows.Select(e => e.Source));
        var counts = new Dictionary<string,(int Hits,int Chapters,int Last)>(cmp);
        long chars = 0;
        for (int i = 0; i < chapters.Count; i++)
        foreach (var p in chapters[i].Paragraphs)
        {
            token.ThrowIfCancellationRequested();
            chars += p.Text.Length;
            foreach (var hit in index.Find(p.Text))
            {
                var n = counts.GetValueOrDefault(hit.Term);
                counts[hit.Term] = (n.Hits + 1, n.Chapters + (n.Hits == 0 || n.Last != i ? 1 : 0), i);
            }
        }

        // Reserve independent budgets so hundreds of citations cannot displace specialist vocabulary.
        var selected = new HashSet<string>(cmp);
        var budget = (int)Math.Clamp(chars / 1800, 36, 600);
        foreach (var group in rows.GroupBy(e => e.Category))
        {
            var quota = group.Key switch { "名称" => budget * 4 / 10, "短语" => budget / 10, _ => budget / 2 };
            var ranked = group.Select(e =>
            {
                var n = counts.GetValueOrDefault(e.Source);
                var important = e.Essential && e.Note.Length > 0 && e.Category != "短语";
                var evidence = e.Observed?.Any(a => a != e.Target) == true;
                var repeated = n.Hits >= (e.Category == "短语" ? 3 : 2) && (n.Chapters >= 2 || n.Hits >= 3 || chapters.Count == 1);
                var eligible = n.Hits > 0 && (important || evidence || repeated || chars < 8000 && e.Category != "短语");
                var score = 5 * Math.Min(n.Chapters, 12) + 4 * Math.Log2(1 + n.Hits) +
                    (important ? 24 : 0) + (evidence ? 16 : 0) + (e.Source.Contains(' ') ? 2 : 0);
                return (e.Source, eligible, score);
            }).Where(v => v.eligible).OrderByDescending(v => v.score).ThenBy(v => v.Source, cmp);
            foreach (var item in ranked.Take(quota)) selected.Add(item.Source);
        }
        return selected;
    }
}
