using System.Windows;
using System.Windows.Controls;
using System.Xml;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private Dictionary<string, string> ReadBookmarkTitles(BookDocument document, string target) =>
        store.ReadSetting<Dictionary<string, string>>(BookmarkKey(document, target)) ?? new(StringComparer.Ordinal);

    private static string BookmarkKey(BookDocument document, string target) =>
        $"bookmarks:{document.Id}:{target.ToLowerInvariant()}";

    private async void BookmarksClick(object sender, RoutedEventArgs e)
    {
        if (book is null || !SaveBeforeMoving()) return;
        var document = book;
        var target = language;
        if (document.Bookmarks.Count == 0)
        { Say("这本 EPUB 没有可跳转的目录书签。"); return; }

        try
        {
            var titles = ReadBookmarkTitles(document, target);
            var items = document.Bookmarks.Select(mark =>
            {
                var translated = EpubService.SavedBookmarkTitle(document, mark, edition, titles);
                var indent = new string('\u2002', Math.Min(mark.Depth, 6));
                return new BookmarkRow(mark, translated, indent + (translated is null || translated == mark.Title
                    ? mark.Title : $"{translated}  ·  {mark.Title}"));
            }).ToArray();
            var list = new ListBox { ItemsSource = items, DisplayMemberPath = nameof(BookmarkRow.Label), SelectedIndex = 0,
                MinHeight = 120, MaxHeight = 390 };
            var shouldTranslate = false;
            var pending = items.Where(item => item.Translation is null).Select(item => item.Bookmark).ToArray();
            if (Ask("书签与目录", list, "跳转到所选", () => list.SelectedItem is BookmarkRow, width: 700,
                secondaryText: pending.Length > 0 ? UiText.Format("翻译未翻译书签（{0}）", pending.Length) : null,
                secondary: () => shouldTranslate = true) == true && list.SelectedItem is BookmarkRow selected)
            {
                Filters.SelectedIndex = 0;
                StartFocus(selected.Bookmark.ChapterId, selected.Bookmark.ParagraphId);
                return;
            }
            if (!shouldTranslate) return;
            var choice = CaptureCurrent();
            if (!NeedModel(choice)) return;
            var units = pending.Select(mark => new TranslationUnit(mark.Id, mark.Title)).ToArray();
            var options = Options(document, target);
            if (activeWork != null) { Say("已有请求进行中。可到任务页暂停。"); return; }
            var description = UiText.Get("目录中尚无译文的书签标题和本书术语与文风设置");
            if (Ask("翻译", Note(UiText.Format("将向 {0} · {1} 发送{2}。", FindService(choice.Service).Label, choice.Model, description)), "开始") != true) return;
            if (BeginWork() is not { } work) return;
            var written = 0;
            var persisted = 0;
            try
            {
                var result = await TranslationEngine.RunAsync(units, options, TranslationOperation.Translate, BindModel(choice),
                    progress: _ =>
                    {
                        if (written == persisted) return;
                        store.SaveSetting(BookmarkKey(document, target), titles);
                        persisted = written;
                    }, cancellationToken: work.Token, onCandidate: candidate =>
                    {
                        if (!candidate.IsComplete || !candidate.FormatValid || candidate.Issue is not null || string.IsNullOrWhiteSpace(candidate.Text)) return;
                        try { XmlConvert.VerifyXmlChars(candidate.Text); }
                        catch (XmlException) { return; }
                        titles[candidate.Id] = candidate.Text.Trim();
                        written++;
                    }, retainCandidates: false);
                Say($"已保存 {written}/{pending.Length} 条书签译文 · {UsageText(result.Usage, result.Requests)}");
            }
            catch (OperationCanceledException) when (work.IsCancellationRequested) { Say($"书签翻译已暂停，已保存 {written} 条。"); }
            finally { EndWork(work); }
        }
        catch (Exception ex) { Report(ex); }
    }

    private sealed record BookmarkRow(BookBookmark Bookmark, string? Translation, string Label);
}
