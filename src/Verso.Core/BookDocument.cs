using System.Text;
using System.Text.RegularExpressions;

namespace Verso.Core;

public sealed record BookDocument(
    string Id,
    string SourcePath,
    string Title,
    string Author,
    string SourceLanguage,
    IReadOnlyList<BookChapter> Chapters)
{
    public string? OriginalPath { get; init; }
    public IReadOnlyList<BookBookmark> Bookmarks { get; init; } = [];
    public string? ImportedTranslationLanguage { get; init; }
    internal string? PreviousParallelSourceLanguage { get; init; }
    internal string? PreviousParallelTargetLanguage { get; init; }
    internal IReadOnlyList<ParagraphDraft> ImportedTranslations { get; init; } = [];
}

public enum BookSectionKind { Body, Cover, TitlePage, Copyright, Contents, Dedication, Preface, Notes, Appendix, Bibliography }

public sealed record BookChapter(string Id, string Title, IReadOnlyList<BookParagraph> Paragraphs)
{
    public BookSectionKind Kind { get; init; }
}
public sealed record BookBookmark(string Id, string Title, string ChapterId, string? ParagraphId, int Depth);

public sealed record BookParagraph(
    string Id, string Text, IReadOnlyList<string> TextRuns, string? Kind = null)
{
    private static readonly Regex RunMarker = new(@"⟦R(?<id>[0-9]+)⟧", RegexOptions.CultureInvariant);
    private static readonly Regex HtmlSpace = new(@"[ \t\r\n\f]+", RegexOptions.CultureInvariant);
    private static readonly Regex SoftBreak = new(@"[ \t]*(?:\r\n?|\n|\u2028|\u2029)[ \t\r\n\u2028\u2029]*", RegexOptions.CultureInvariant);
    internal IReadOnlyDictionary<int, int>? HardBreaks { get; init; }
    internal bool PreserveWhitespace { get; init; }
    public bool HasMeaningfulLineBreaks => PreserveWhitespace;

    public string TranslationSource
    {
        get
        {
            var source = new StringBuilder();
            for (var index = 0; index < TextRuns.Count; index++)
            {
                if (index != 0) source.Append("⟦R").Append(index).Append('⟧');
                var run = PreserveWhitespace ? TextRuns[index] : HtmlSpace.Replace(TextRuns[index], " ");
                source.Append(RunMarker.Replace(run, match => match.Value.Replace('⟦', '[').Replace('⟧', ']')));
            }
            return source.ToString();
        }
    }

    public string[]? TryStructuredDraft(string formatted)
    {
        var markers = RunMarker.Matches(formatted);
        if (TextRuns.Count == 0 || markers.Count != TextRuns.Count - 1) return null;

        var runs = new string[TextRuns.Count];
        var start = 0;
        for (var index = 0; index < markers.Count; index++)
        {
            var marker = markers[index];
            if (marker.Groups["id"].Value != (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
                return null;
            runs[index] = formatted[start..marker.Index];
            start = marker.Index + marker.Length;
        }
        runs[^1] = formatted[start..];
        return string.IsNullOrWhiteSpace(DraftText(runs)) ? null : runs;
    }

    // A user-approved plain edit keeps structural elements and protected references in place.
    // Text stays in its original inline run whenever the edit retains that run verbatim.
    public string[] CreatePlainDraft(string text) => EditDraft(TextRuns, text);

    public string DisplayDraft(SavedParagraph saved)
    {
        if (saved.Origin == "keep-source") return Text;
        return DraftText(DisplayRuns(SafeRuns(saved)));
    }

    public string[] EditDisplayDraft(SavedParagraph? saved, string edited)
    {
        var current = saved is null ? TextRuns : SafeRuns(saved);
        var display = DisplayRuns(current).Select(NormalizeLineEndings).ToArray();
        var adjusted = EditDraft(display, NormalizeLineEndings(edited));
        if (HardBreaks is null) return adjusted;
        foreach (var (index, count) in HardBreaks)
        {
            if (adjusted[index].StartsWith(new string('\n', count), StringComparison.Ordinal))
                adjusted[index] = adjusted[index][count..];
        }
        return adjusted;
    }

    public IReadOnlyList<string> SafeRuns(SavedParagraph saved)
    {
        var origin = saved.Origin.Split(':', 2)[0];
        return origin is "manual" or "keep-source" or "imported-epub" || PreserveWhitespace ? saved.TextRuns :
            saved.TextRuns.Select(FlattenSoftBreaks).ToArray();
    }

    private IReadOnlyList<string> DisplayRuns(IReadOnlyList<string> runs) =>
        HardBreaks is null ? runs : runs.Select((run, index) =>
            new string('\n', HardBreaks.GetValueOrDefault(index)) + run).ToArray();

    private static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    internal static string FlattenSoftBreaks(string text) => SoftBreak.Replace(text, " ");

    public static string[] EditDraft(IReadOnlyList<string> currentRuns, string editedText)
    {
        if (currentRuns.Count == 0) return [];
        var remaining = editedText;
        var runs = new string[currentRuns.Count];
        var nextRun = 0;
        for (; nextRun < currentRuns.Count - 1; nextRun++)
        {
            var prefix = currentRuns[nextRun];
            if (!remaining.StartsWith(prefix, StringComparison.Ordinal)) break;
            runs[nextRun] = prefix;
            remaining = remaining[prefix.Length..];
        }

        var lastRun = currentRuns.Count - 1;
        for (; lastRun > nextRun; lastRun--)
        {
            var suffix = currentRuns[lastRun];
            if (!remaining.EndsWith(suffix, StringComparison.Ordinal)) break;
            runs[lastRun] = suffix;
            remaining = remaining[..(remaining.Length - suffix.Length)];
        }

        // Prefer a substantial body run over an isolated word such as a linked proper name.
        var destination = nextRun;
        for (var index = nextRun; index <= lastRun; index++)
        {
            runs[index] = "";
            if (currentRuns[index].Length > currentRuns[destination].Length)
                destination = index;
        }
        runs[destination] = remaining;
        return runs;
    }

    public static string DraftText(IEnumerable<string> textRuns) => string.Concat(textRuns);
}

public sealed record ParagraphDraft(string ParagraphId, IReadOnlyList<string> TextRuns);

public sealed record SavedParagraph(
    string ParagraphId, IReadOnlyList<string> TextRuns, bool Reviewed, string Origin, DateTimeOffset SavedAt)
{
    public string Text => BookParagraph.DraftText(TextRuns);
}

public sealed record BookSummary(
    string Id, string SourcePath, string Title, string Author, string SourceLanguage, DateTimeOffset ImportedAt)
{
    public string? OriginalPath { get; init; }
}

public sealed record BookEditionProgress(string BookId, string Language, int Saved, int Total, int NeedsReview,
    DateTimeOffset UpdatedAt);
