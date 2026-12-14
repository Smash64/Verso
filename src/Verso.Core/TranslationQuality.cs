using System.Text;
using System.Text.RegularExpressions;

namespace Verso.Core;

public enum ParagraphStatus { Missing, Echo, FormatMismatch, WrongLanguage, Okay, Intentional }

public static class TranslationDiagnostics
{
    private const string Echo = "Translate the prose into the target language; the prior response copied the source.";
    private const string Script = "Use the requested target language; the prior prose had no letters in its script.";
    private const string Omission = "Translate the entire passage; the prior response reduced a long passage to a few letters.";

    // Heuristics trigger one repair or a human review. Short names, dates and same-language copies
    // are common in real books and should not trigger an additional request on their own.
    internal static string? ProseConcern(string source, string candidate, TranslationOptions options)
    {
        if (source.Length < 30) return null;
        var visible = TranslationEngine.RemoveBoundaries(candidate);
        var targetLetters = 0;
        foreach (var rune in visible.EnumerateRunes())
            if (Rune.IsLetter(rune)) targetLetters++;
        if (targetLetters <= 4 && source.Length >= 250)
        {
            var letters = 0;
            foreach (var rune in TranslationEngine.RemoveBoundaries(source).EnumerateRunes())
                if (Rune.IsLetter(rune) && ++letters >= 220) return Omission;
        }
        if (targetLetters < 30) return null;
        var sameLanguage = string.Equals(options.SourceLanguage.Split('-')[0], options.TargetLanguage.Split('-')[0], StringComparison.OrdinalIgnoreCase);
        if (sameLanguage) return null;
        if (HasWrongScript(visible, options.TargetLanguage, strict: true)) return Script;
        if (targetLetters < 48 || string.Equals(options.SourceLanguage, "und", StringComparison.OrdinalIgnoreCase)) return null;
        var normalized = TranslationEngine.NormalizeVisibleText(source);
        if (normalized.Count(char.IsWhiteSpace) >= 6 &&
            string.Equals(normalized, TranslationEngine.NormalizeVisibleText(candidate), StringComparison.OrdinalIgnoreCase))
            return Echo;
        return null;
    }

    internal static string? DescribeConcern(string reason) => reason switch
    {
        Echo => "候选译文与整段原文相同，请核对后采用。",
        Script => "候选译文可能使用了错误的目标语言，请核对后采用。",
        Omission => "较长的原文只返回了几个字，可能有漏译，请核对后采用。",
        _ when reason.StartsWith(PreferredNameIndex.Correction, StringComparison.Ordinal) =>
            "候选译文与词汇表中指定的名称不一致，请核对 " + reason[PreferredNameIndex.Correction.Length..],
        _ => null
    };

    public static ParagraphStatus Check(TranslationUnit unit, TranslationOptions? options = null)
    {
        if (unit.KeepSource) return ParagraphStatus.Intentional;
        var current = TranslationEngine.NormalizeVisibleText(unit.Current ?? "");
        if (current.Length == 0) return ParagraphStatus.Missing;
        var source = TranslationEngine.NormalizeVisibleText(unit.Source);
        if (string.Equals(source, current, StringComparison.OrdinalIgnoreCase)) return ParagraphStatus.Echo;
        if (!TranslationEngine.HasSameBoundaries(unit.Source, unit.Current!)) return ParagraphStatus.FormatMismatch;
        return options != null && HasWrongScript(current, options.TargetLanguage) ? ParagraphStatus.WrongLanguage : ParagraphStatus.Okay;
    }

    internal static bool HasWrongScript(string text, string targetLanguage, bool strict = false)
    {
        var language = targetLanguage.Split('-')[0].ToLowerInvariant();
        if (language is not ("zh" or "ja" or "ko" or "ar" or "fa" or "ur" or "ru" or "uk" or "bg"))
            return false;
        var letters = 0;
        var matches = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune)) continue;
            letters++;
            var value = rune.Value;
            var match = language switch
            {
                "zh" => IsHan(value),
                "ja" => IsHan(value) || value is >= 0x3040 and <= 0x30FF,
                "ko" => value is >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xAC00 and <= 0xD7AF,
                "ar" or "fa" or "ur" => value is >= 0x0600 and <= 0x06FF or >= 0x0750 and <= 0x077F or >= 0x08A0 and <= 0x08FF,
                "ru" or "uk" or "bg" => value is >= 0x0400 and <= 0x052F,
                _ => true
            };
            if (match) matches++;
        }
        return letters >= (strict ? 55 : 30) && (strict ? matches == 0 : matches * 4 < letters);
    }

    internal static bool IsHan(int value) => value is >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF;
}

// Only enforce explicit, unambiguous Chinese name forms. Inflected terms, notes and
// alternative renderings remain prompt guidance. Index once per run, then look up words in each passage.
internal sealed partial class PreferredNameIndex(Dictionary<string, List<KeyValuePair<string, string>>> byStart)
{
    internal const string Correction = "Use the specified Chinese name: ";

    [GeneratedRegex(@"[\p{L}\p{M}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    public static PreferredNameIndex? Create(TranslationOptions options)
    {
        if (options.PreferredNames is not { Count: > 0 } terms ||
            !options.TargetLanguage.Split('-')[0].Equals("zh", StringComparison.OrdinalIgnoreCase)) return null;
        var index = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);
        foreach (var (raw, translation) in terms)
        {
            var source = raw.Trim();
            var target = translation.Trim();
            if (source.Length < 2 || !char.IsUpper(source[0]) || !char.IsLetter(source[^1])) continue;
            var han = 0;
            foreach (var rune in target.EnumerateRunes())
            {
                if (TranslationDiagnostics.IsHan(rune.Value)) han++;
                else if (rune.Value is not (0x00B7 or 0x30FB)) { han = 0; break; }
            }
            if (han < 2) continue;
            var start = Word().Match(source).Value;
            if (!index.TryGetValue(start, out var entries)) index[start] = entries = [];
            entries.Add(new(source, target));
        }
        foreach (var entries in index.Values) entries.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
        return index.Count == 0 ? null : new(index);
    }

    public string? Check(string source, string candidate)
    {
        var visible = TranslationEngine.RemoveBoundaries(source);
        var translation = TranslationEngine.RemoveBoundaries(candidate);
        int consumed = 0;
        List<string>? missing = null;
        foreach (Match word in Word().Matches(visible))
        {
            if (word.Index < consumed || word.Index > 0 && char.IsLetterOrDigit(visible[word.Index - 1]) ||
                !byStart.TryGetValue(word.Value, out var possible)) continue;
            foreach (var name in possible)
            {
                var end = word.Index + name.Key.Length;
                if (!visible.AsSpan(word.Index).StartsWith(name.Key, StringComparison.Ordinal) ||
                    end < visible.Length && char.IsLetterOrDigit(visible[end])) continue;
                consumed = end;
                if (!translation.Contains(name.Value, StringComparison.Ordinal))
                {
                    var rendering = name.Key + " → " + name.Value;
                    missing ??= [];
                    if (!missing.Contains(rendering)) missing.Add(rendering);
                    if (missing.Count == 4) return Correction + string.Join("; ", missing);
                }
                break;
            }
        }
        return missing == null ? null : Correction + string.Join("; ", missing);
    }
}
