namespace Verso.Core;

public enum ReadingDemand { Simple, Prose, Complex, Verse, Repair, Glossary, Terminology, Voice, Conflict }

public static class EffortPolicy
{
    public const string Quality = "auto-quality";
    public const string Balanced = "auto-balanced";
    public const string Speed = "auto-speed";
    public static bool Automatic(string? mode) => mode is Speed or Balanced or Quality;
    private static readonly string[] Scale = ["none","minimal","low","medium","high","xhigh","max"];

    // Only emit an effort the selected model accepts. A fixed selection always wins.
    public static string? Select(string? mode, IReadOnlyList<string> supported, ReadingDemand demand)
    {
        if (!Automatic(mode)) return mode != null && supported.Contains(mode) ? mode : null;
        var rank = demand switch
        {
            ReadingDemand.Simple or ReadingDemand.Glossary => 2,
            ReadingDemand.Terminology => mode == Speed ? 2 : 3,
            ReadingDemand.Prose => mode == Quality ? 3 : 2,
            ReadingDemand.Complex or ReadingDemand.Voice => mode == Quality ? 4 : 3,
            ReadingDemand.Verse or ReadingDemand.Conflict => mode == Speed ? 3 : 4,
            ReadingDemand.Repair => mode == Quality ? 5 : mode == Balanced ? 4 : 3,
            _ => 3
        };
        return Scale.Where(supported.Contains).OrderBy(x => Math.Abs(Array.IndexOf(Scale,x)-rank))
            .ThenByDescending(x => Array.IndexOf(Scale,x)).FirstOrDefault();
    }

    internal static ReadingDemand Classify(IReadOnlyList<TranslationEngine.Fragment> parts, string? glossary)
    {
        if (parts.All(p=>p.FrontMatter)) return ReadingDemand.Simple;
        bool brief = true, complex = false, quoted = false;
        int chars = 0;
        foreach (var part in parts)
        {
            if (part.PreserveWhitespace && part.Source.Contains('\n')) return ReadingDemand.Verse;
            var length = 0;
            var clauses = 0;
            chars += part.Source.Length;
            brief &= part.Source.Length <= 85 && part.Total == 1;
            complex |= part.Total > 1;
            foreach (var ch in part.Source)
            {
                if (ch is '.' or '?' or '!' or '。' or '！' or '？') { length = clauses = 0; continue; }
                if (ch is ',' or ';' or ':' or '，' or '；' or '(' or '（' or '—') clauses++;
                if (ch is '«' or '“' or '"' or '‘' or '—') quoted = true;
                length += ch >= 0x2e80 ? 2 : 1;
                if (length >= 280 || length >= 130 && clauses >= 4) complex = true;
            }
        }
        var terms = string.IsNullOrEmpty(glossary) ? 0 : 1 + glossary.Count(c => c == '\n');
        if (complex || terms >= 4 && terms * 200 >= chars) return ReadingDemand.Complex;
        return brief && !quoted && terms < 2 ? ReadingDemand.Simple : ReadingDemand.Prose;
    }
}
