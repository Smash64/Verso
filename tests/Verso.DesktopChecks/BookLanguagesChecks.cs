using System.IO;
using System.Windows.Controls;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckBilingualLanguageSelections(string root, LocalStore store, BookDocument source)
    {
        var paragraph = source.Chapters[0].Paragraphs[0];
        var regional = ExportComparison("en-AU", "First chapter");
        var other = ExportComparison("nl", "Eerste hoofdstuk");
        var window = new MainWindow();
        window.Show();
        Pump();
        Call(typeof(MainWindow), window, "OpenDocument", store.OpenBook(regional.Id), null!);
        var languages = Get<ComboBox>(window, "Languages");
        Require((string)languages.SelectedValue == "en-AU" && SelectedLabel(languages) == "英语" &&
            Get<TextBlock>(window,"SourceHeading").Text=="原文 · 法语" &&
            Get<TextBlock>(window,"TargetHeading").Text=="译文 · 英语" &&
            WorkText(window).Text == "First chapter",
            "regional target retains its saved key and selects the matching language in the workbench");
        Call(typeof(MainWindow), window, "OpenDocument", store.OpenBook(other.Id), null!);
        Require((string)languages.SelectedValue == "nl" && SelectedLabel(languages) == "其他语种" &&
            WorkText(window).Text == "Eerste hoofdstuk", "an unsupported language opens in the Other edition");
        languages.SelectedValue = "zh-Hans";
        Require(WorkText(window).Text == "", "another language keeps its own edition");
        languages.SelectedValue = "nl";
        Require(WorkText(window).Text == "Eerste hoofdstuk" &&
            store.ReadEdition(other.Id, "nl").Values.Single().Text == "Eerste hoofdstuk",
            "returning to Other retrieves the imported translation without remapping its exact code");
        window.Close();

        BookDocument ExportComparison(string target, string text)
        {
            var path = Path.Combine(root, $"language-{target}.epub");
            var draft = new SavedParagraph(paragraph.Id, paragraph.CreatePlainDraft(text), true, "manual", DateTimeOffset.UtcNow);
            EpubService.Export(source, target, path, new Dictionary<string, SavedParagraph> { [paragraph.Id] = draft },
                new EpubExportOptions(Bilingual: true, OriginalFirst: false));
            return store.ImportBook(path);
        }

        static string SelectedLabel(ComboBox box) =>
            (string)box.SelectedItem.GetType().GetProperty("Label")!.GetValue(box.SelectedItem)!;
    }
}
