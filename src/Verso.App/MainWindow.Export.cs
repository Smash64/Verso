using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private EpubExportOptions? ChooseExportOptions(BookDocument source, string target, IReadOnlyDictionary<string, SavedParagraph> saved)
    {
        var panel = new StackPanel();
        var missing = source.Chapters.Sum(ch => ch.Paragraphs.Count(p => !saved.ContainsKey(p.Id)));
        if (missing > 0) panel.Children.Add(Note(UiText.Format("未翻译 {0} 段，导出时保留原文。候选不参与导出。", missing)));
        var previous = store.ReadSetting<EpubExportOptions>("epub-export-options")
            ?? new EpubExportOptions(Bilingual: store.ReadSetting<bool>("export-bilingual"));
        var sheet = ReadMaterial(source, target);
        var hasTranslation = saved.Count > 0 || ReadBookmarkTitles(source, target).Count > 0;
        panel.Children.Add(Note(UiText.Get("包含在 EPUB 中的内容")));
        var parts = new WrapPanel();
        panel.Children.Add(parts);
        var original = Check(parts, "主文（原文）", previous.SourceIncluded || !hasTranslation);
        var translation = Check(parts, "译文", previous.TranslationIncluded && hasTranslation);
        translation.IsEnabled = hasTranslation;
        var glossary = Check(parts, "词汇对照表", previous.Parts.HasFlag(EpubParts.Glossary) && Entries(sheet).Any(e => !e.Archived));
        glossary.IsEnabled = Entries(sheet).Any(e => !e.Archived);
        var style = Check(parts, "文风", previous.Parts.HasFlag(EpubParts.Style) && !string.IsNullOrWhiteSpace(sheet.VoiceProfile));
        style.IsEnabled = !string.IsNullOrWhiteSpace(sheet.VoiceProfile);
        var primary = FormCombo(panel, "主文（每段先显示）", new[]
        {
            UiText.Format("原文 · {0}", LanguageName(source.SourceLanguage)),
            UiText.Format("译文 · {0}", LanguageName(target))
        });
        primary.SelectedIndex = previous.OriginalFirst ? 0 : 1;
        var larger = Check(panel, "主文字体偏大", previous.LargerPrimary);
        var hint = Note(UiText.Get("词汇对照表和文风各有一个书末书签。"));
        panel.Children.Add(hint);
        var sample = source.Chapters.SelectMany(ch => ch.Paragraphs).FirstOrDefault(p => saved.ContainsKey(p.Id));
        var leading = Note("");
        var following = Note("");
        var preview = new StackPanel();
        System.Windows.Automation.AutomationProperties.SetName(preview, UiText.Get("段落顺序预览"));
        foreach (var line in new[] { leading, following })
        {
            line.MaxHeight = 58;
            line.TextTrimming = TextTrimming.CharacterEllipsis;
            preview.Children.Add(line);
        }
        panel.Children.Add(preview);
        void Update()
        {
            var both = original.IsChecked == true && translation.IsChecked == true;
            primary.IsEnabled = both;
            larger.IsEnabled = original.IsChecked == true || translation.IsChecked == true;
            preview.Visibility = larger.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            var first = both ? primary.SelectedIndex == 0 : original.IsChecked == true;
            var left = sample?.Text ?? UiText.Get("原文段落");
            var right = sample is null ? UiText.Get("译文段落") : sample.DisplayDraft(saved[sample.Id]);
            leading.Text = UiText.Format("主文 · {0}", first ? left : right);
            leading.FontSize = FontSize * (larger.IsChecked == true ? 1.1 : 1);
            following.Text = UiText.Format("对照文 · {0}", first ? right : left);
            following.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var check in new[] { original, translation, larger })
        { check.Checked += (_, _) => Update(); check.Unchecked += (_, _) => Update(); }
        primary.SelectionChanged += (_, _) => Update();
        Update();
        var included = EpubParts.None;
        if (Ask("导出 EPUB", panel, "选择保存位置", () =>
        {
            included = (original.IsChecked == true ? EpubParts.Source : 0) | (translation.IsChecked == true ? EpubParts.Translation : 0) |
                (glossary.IsChecked == true ? EpubParts.Glossary : 0) | (style.IsChecked == true ? EpubParts.Style : 0);
            if (included != EpubParts.None) return true;
            hint.Text = UiText.Get("请至少选择一项导出内容。");
            return false;
        }) != true) return null;
        return new EpubExportOptions(original.IsChecked == true && translation.IsChecked == true, primary.SelectedIndex == 0,
            Contents: included, LargerPrimary: larger.IsChecked == true);
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (book is null || !SaveBeforeMoving()) return;
        var source = book;
        var target = language;
        try
        {
            var bookmarkTitles = ReadBookmarkTitles(source, target);
            var saved = activeWork is null ? edition : store.ReadEdition(source.Id, target);
            var options = ChooseExportOptions(source, target, saved);
            if (options is null) return;
            var dialog = new SaveFileDialog
            {
                Filter = "EPUB 书籍 (*.epub)|*.epub", DefaultExt = ".epub", AddExtension = true, OverwritePrompt = true,
                FileName = EpubService.SuggestedFileName(source, target, options)
            };
            if (dialog.ShowDialog(this) != true) return;
            Say("正在构建 EPUB…");
            var sheet = ReadMaterial(source, target);
            var supplement = new EpubSupplement(Entries(sheet).Where(e => !e.Archived).Select(entry =>
                new ExportTerm(entry.GroupLabel, entry.Source, entry.RenderingText, entry.Note)).ToArray(), sheet.VoiceProfile,
                UiText.Get("词汇对照表"), UiText.Get("文风"));
            await Task.Run(() => EpubService.Export(source, target, dialog.FileName, saved, options, bookmarkTitles, supplement));
            TryAction(() => store.SaveSetting("epub-export-options", options));
            Say(UiText.Format("EPUB 已导出到 {0}", dialog.FileName));
        }
        catch (Exception ex) { Report(ex); }
    }
}
