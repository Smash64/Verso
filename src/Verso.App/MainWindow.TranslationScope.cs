using System.Windows;
using System.Windows.Controls;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private ChapterScope CreateChapterScope(StackPanel panel, BookDocument document, IReadOnlySet<string>? initial)
    {
        var heading = new DockPanel { Margin = new Thickness(0, 8, 0, 5) };
        var details = new Button { Content = UiText.Get("详细信息"), Style = (Style)FindResource("CompactButton") };
        DockPanel.SetDock(details, Dock.Right);
        heading.Children.Add(details);
        heading.Children.Add(new TextBlock { Text = UiText.Get("章节范围"), VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(heading);

        var rows = document.Chapters.Where(ch => ch.Paragraphs.Count > 0)
            .Select((ch, index) => new ScopeChapter(ch, index + 1)).ToArray();
        var defaultRows = rows.Where(row => initial?.Contains(row.Chapter.Id) ?? (row.Chapter.Kind != BookSectionKind.Copyright)).ToArray();
        var tiles = new ListBox
        {
            ItemsSource = rows, SelectionMode = SelectionMode.Multiple, MaxHeight = 140,
            Style = (Style)FindResource("NumberGrid"),
            ItemContainerStyle = (Style)FindResource("ScopeChapterTile"),
            ItemTemplate = (DataTemplate)FindResource("ChapterNumber")
        };
        System.Windows.Automation.AutomationProperties.SetName(tiles, UiText.Get("章节范围"));
        var summary = Note("");
        summary.Margin = new Thickness(2, 4, 0, 0);
        summary.Style = (Style)FindResource("Caption");
        panel.Children.Add(tiles);
        panel.Children.Add(summary);
        tiles.SelectionChanged += (_, _) => UpdateSummary(tiles, summary);
        SetSelection(tiles, defaultRows);
        UpdateSummary(tiles, summary);

        details.Click += (_, _) =>
        {
            var body = new StackPanel();
            body.Children.Add(Note(document.Title));
            var buttons = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            body.Children.Add(buttons);
            var count = Note("");
            body.Children.Add(count);
            var list = new ListBox
            {
                ItemsSource = rows, SelectionMode = SelectionMode.Multiple, MinHeight = 82, MaxHeight = 380,
                ItemTemplate = (DataTemplate)FindResource("ScopeChapterDetails")
            };
            System.Windows.Automation.AutomationProperties.SetName(list, UiText.Get("章节列表"));
            body.Children.Add(list);
            list.SelectionChanged += (_, _) => UpdateSummary(list, count);
            AddAction("翻译全部", list.SelectAll);
            AddAction("跳过全部", list.UnselectAll);
            AddAction("恢复默认选择", () => SetSelection(list, defaultRows));
            SetSelection(list, tiles.SelectedItems.OfType<ScopeChapter>().ToArray());
            UpdateSummary(list, count);
            if (Ask("选择章节", body, "完成", width: 750, owner: Window.GetWindow(panel)) == true)
                SetSelection(tiles, list.SelectedItems.OfType<ScopeChapter>().ToArray());

            void AddAction(string label, Action select)
            {
                var button = new Button { Content = UiText.Get(label), Style = (Style)FindResource("CompactButton") };
                button.Click += (_, _) => select();
                buttons.Children.Add(button);
            }
        };
        return new(() => rows.Where(tiles.SelectedItems.Contains).Select(row => row.Chapter).ToArray(),
            tiles.SelectAll, () => SetSelection(tiles, defaultRows));
    }

    private static void SetSelection(ListBox list, IEnumerable<ScopeChapter> rows)
    {
        list.UnselectAll();
        foreach (var row in rows) list.SelectedItems.Add(row);
    }

    private static void UpdateSummary(ListBox list, TextBlock summary) =>
        summary.Text = UiText.Format("已选 {0} / {1} 章", list.SelectedItems.Count, list.Items.Count);

    private static string SectionLabel(BookSectionKind kind) => UiText.Get(kind switch
    {
        BookSectionKind.Cover => "封面",
        BookSectionKind.TitlePage => "书名页",
        BookSectionKind.Copyright => "版权页",
        BookSectionKind.Contents => "目录",
        BookSectionKind.Dedication => "题献",
        BookSectionKind.Preface => "前言",
        BookSectionKind.Notes => "注释",
        BookSectionKind.Appendix => "附录",
        BookSectionKind.Bibliography => "参考文献",
        _ => "正文"
    });

    private sealed record ChapterScope(Func<BookChapter[]> Read, Action SelectAll, Action Reset);
    private sealed record ScopeChapter(BookChapter Chapter, int Number)
    {
        public string Heading => $"{Number}  {Chapter.Title}";
        public string Detail => $"{SectionLabel(Chapter.Kind)} · {UiText.Format("{0} 段", Chapter.Paragraphs.Count)}";
        public string Preview => $"{TileCaption(Chapter.Title, Number)} · {Detail}";
        public string Excerpt => LimitSample(string.Join(' ', (Chapter.Paragraphs.FirstOrDefault(p => p.Text.Trim() != Chapter.Title.Trim())?.Text
            ?? Chapter.Paragraphs.FirstOrDefault()?.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), 200);
    }
}
