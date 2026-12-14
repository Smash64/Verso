namespace Verso.App;

public partial class MainWindow
{
    private IReadOnlyList<string> savedEditionLanguages = [];
    private string? parallelEditionLanguage;
    private static readonly LanguageChoice[] LanguageList =
    [
        new("zh-Hans", "简体中文"), new("zh-Hant", "繁體中文"), new("en", "英语"),
        new("fr", "法语"), new("de", "德语"), new("it", "意大利语"),
        new("es", "西班牙语"), new("pt", "葡萄牙语"), new("ja", "日语"),
        new("ko", "韩语"), new("ru", "俄语"), new("ar", "阿拉伯语")
    ];

    private sealed record LanguageChoice(string Code, string Label);

    private LanguageChoice[] BuildLanguageChoices()
    {
        var stored = savedEditionLanguages.Append(language).Append(parallelEditionLanguage).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var grouped = stored.ToLookup(WorkbenchLanguage);
        var choices = new List<LanguageChoice>();
        foreach (var baseChoice in LanguageList)
        {
            var variants = grouped[baseChoice.Code].Where(code => !code.Equals(baseChoice.Code, StringComparison.OrdinalIgnoreCase)).ToArray();
            var label = UiText.Get(baseChoice.Label);
            var showBase = variants.Length == 0 || grouped[baseChoice.Code].Contains(baseChoice.Code, StringComparer.OrdinalIgnoreCase);
            if (showBase) choices.Add(baseChoice with { Label = label });
            choices.AddRange(variants.Select(code => new LanguageChoice(code, showBase || variants.Length > 1 ? $"{label} · {code}" : label)));
        }

        var other = grouped[null];
        var comparison = parallelEditionLanguage is { } imported && WorkbenchLanguage(imported) is null
            ? imported : other.FirstOrDefault() ?? "und";
        choices.Add(new LanguageChoice(comparison, UiText.Get("其他语种")));
        choices.AddRange(other.Where(code => !code.Equals(comparison, StringComparison.OrdinalIgnoreCase))
            .Select(code => new LanguageChoice(code, LanguageLabelWithCode(code))));
        return choices.ToArray();
    }

    private void SetLanguageControl()
    {
        var wasUpdating = updating;
        updating = true;
        try
        {
            var choices = BuildLanguageChoices();
            if (Languages.ItemsSource is not LanguageChoice[] current || !current.SequenceEqual(choices))
                Languages.ItemsSource = choices;
            Languages.SelectedValue = choices.First(item => item.Code.Equals(language, StringComparison.OrdinalIgnoreCase)).Code;
            var source = book is null ? UiText.Get("原文") : UiText.Format("原文 · {0}", LanguageName(book.SourceLanguage));
            var target = book is null ? UiText.Get("译文") : UiText.Format("译文 · {0}", LanguageName(language));
            SourceHeading.Text = source;
            TargetHeading.Text = target;
        }
        finally { updating = wasUpdating; }
    }

    private static string? WorkbenchLanguage(string code)
    {
        var tags = code.ToLowerInvariant().Split('-');
        var root = tags[0] switch
        {
            "chi" or "zho" or "cmn" => "zh",
            "eng" => "en",
            "fre" or "fra" => "fr",
            "ger" or "deu" => "de",
            "ita" => "it",
            "spa" => "es",
            "por" => "pt",
            "jpn" => "ja",
            "kor" => "ko",
            "rus" => "ru",
            "ara" => "ar",
            _ => tags[0]
        };
        if (root is "zh" or "yue")
        {
            if (tags.Contains("hans")) return "zh-Hans";
            if (tags.Contains("hant") || root == "yue" || tags.Any(part => part is "hk" or "tw" or "mo"))
                return "zh-Hant";
            return "zh-Hans";
        }
        return LanguageList.Any(item => item.Code == root) ? root : null;
    }

    private static string LanguageName(string code) => WorkbenchLanguage(code) is { } group && LanguageList.FirstOrDefault(item => item.Code == group) is { } item
        ? UiText.Get(item.Label)
        : code.Equals("und", StringComparison.OrdinalIgnoreCase) ? UiText.Get("其他语种") : LanguageLabelWithCode(code);

    private static string LanguageLabelWithCode(string code) => UiText.Format("其他语种（{0}）", code);
}
