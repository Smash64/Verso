using System.Text;

namespace Verso.Core;

public static partial class TranslationEngine
{
    internal sealed class PromptGlossary
    {
        private readonly string original;
        private readonly (string Line, string? Term)[] lines = [];
        private readonly TermIndex? index;
        private readonly string[] supplementary = [];

        public PromptGlossary(string glossary, bool buildIndex = false)
        {
            original = glossary;
            if (glossary.Length <= 2_000) return;
            lines = glossary.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(raw =>
            {
                var line = raw.Trim();
                var separator = line.IndexOfAny(['→', '\t']);
                if (separator <= 0) return (line, (string?)null);
                var term = line[..separator].Trim();
                if (term.StartsWith('[') && term.IndexOf(']') is > 0 and < 10)
                    term = term[(term.IndexOf(']') + 1)..].TrimStart();
                return (line, term);
            }).ToArray();
            if (!buildIndex) return;
            var terms = lines.Select(row => row.Term).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // OrdinalIgnoreCase also folds certain supplementary letters as whole Unicode scalars.
            supplementary = terms.Where(term => term.Any(char.IsSurrogate)).ToArray();
            index = new TermIndex(terms.Where(term => !term.Any(char.IsSurrogate)));
        }

        public string For(IReadOnlyList<Fragment> batch)
        {
            if (original.Length <= 2_000) return original;
            var source = string.Join("\n", batch.Select(part => RemoveBoundaries(part.Source)));
            HashSet<string>? matches = null;
            if (index != null)
            {
                matches = new(StringComparer.OrdinalIgnoreCase);
                foreach (var (start, term) in index.Find(source, wholeWords: false))
                    if (source.AsSpan(start, term.Length).Equals(term, StringComparison.OrdinalIgnoreCase))
                        matches.Add(term);
                foreach (var term in supplementary)
                    if (source.Contains(term, StringComparison.OrdinalIgnoreCase)) matches.Add(term);
            }
            var selected = new StringBuilder();
            foreach (var (line, term) in lines)
            {
                if (term is null)
                {
                    if (selected.Length + line.Length > 1_000) continue;
                }
                else if (term.Length == 0 || !(matches?.Contains(term) ?? source.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
                if (selected.Length + line.Length <= 8_000) selected.AppendLine(line);
            }
            return selected.ToString().Trim();
        }
    }
}
