using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Markup;

namespace Verso.App;

internal static class UiText
{
    private static readonly Dictionary<string, UiString> bindings = new(StringComparer.Ordinal);
    private static IReadOnlyDictionary<string, string> catalog = new Dictionary<string, string>();
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> catalogs = new(StringComparer.Ordinal);
    internal static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("zh-Hans");
    internal static string Current => Culture.Name;

    internal static string Get(string source) => catalog.GetValueOrDefault(source, source);

    internal static string Format(string source, params object?[] arguments) =>
        string.Format(Culture, Get(source), arguments);

    internal static bool Select(string? language)
    {
        var code = language is "en" or "fr" ? language : "zh-Hans";
        if (Current == code) return false;
        if (!catalogs.TryGetValue(code, out var bundle))
            catalogs[code] = bundle = ReadCatalog(code);
        catalog = bundle;
        Culture = CultureInfo.GetCultureInfo(code);
        foreach (var value in bindings.Values.ToArray()) value.Refresh();
        return true;
    }

    internal static UiString For(string source)
    {
        if (!bindings.TryGetValue(source, out var value)) bindings[source] = value = new(source);
        return value;
    }

    private static Dictionary<string, string> ReadCatalog(string code)
    {
        var english = code == "fr" ? ReadCatalog("en") : new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream($"Verso.App.Locale.{code}.tsv");
        if (stream is null) return english;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var separator = line.IndexOf('\t');
            if (separator > 0) english[Unescape(line[..separator])] = Unescape(line[(separator + 1)..]);
        }
        return english;

        static string Unescape(string text) => text.Replace(@"\n", "\n", StringComparison.Ordinal)
            .Replace(@"\t", "\t", StringComparison.Ordinal);
    }

    internal sealed class UiString(string source) : INotifyPropertyChanged
    {
        public string Value => Get(source);
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Refresh() => PropertyChanged?.Invoke(this, new(nameof(Value)));
    }
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class LocalizedTextExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding(nameof(UiText.UiString.Value)) { Source = UiText.For(key), Mode = BindingMode.OneWay }.ProvideValue(serviceProvider);
}
