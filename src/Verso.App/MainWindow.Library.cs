using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private readonly Dictionary<string, Task<ImageSource?>> libraryCovers = new(StringComparer.Ordinal);
    private readonly LinkedList<string> recentCovers = new();
    private readonly SemaphoreSlim coverWorkers = new(2);
    private List<LibraryItem> libraryItems = [];
    private bool refreshingLibrary;
    private bool libraryMultiSelect;
    private string? detailBeforeMultiSelect;
    private static readonly string[] LibraryStatuses = ["全部", "待翻译", "进行中", "待核对", "已完成", "部分已翻译", "等待", "已暂停", "待重试"];

    private void RefreshBooks()
    {
        var editions = store.ListEditionProgress().ToLookup(item => item.BookId);
        var byBook = jobs.Where(job => !job.MaterialsOnly).ToLookup(item => item.BookId);
        libraryItems = store.ListBooks().Select(summary =>
        {
            var progress = editions[summary.Id].OrderByDescending(item => item.UpdatedAt).ToArray();
            var history = byBook[summary.Id].OrderByDescending(item => item.Started).ToArray();
            var recent = progress.FirstOrDefault();
            var modified = recent?.UpdatedAt ?? summary.ImportedAt;
            return new LibraryItem(summary, modified, LibraryState(progress, history), progress, history);
        }).OrderByDescending(item => item.Modified).ToList();
        RefreshLibraryLabels();
    }

    private static string LibraryState(BookEditionProgress[] editions, VerseJob[] history)
    {
        if (history.Any(job => job.State == "进行中")) return "进行中";
        var recent = editions.FirstOrDefault();
        var job = history.FirstOrDefault(item => recent is null || item.Started >= recent.UpdatedAt ||
            item.Language.Equals(recent.Language, StringComparison.OrdinalIgnoreCase));
        if (job?.State is "已暂停" or "待重试" or "等待" or "待核对")
        {
            var edition = editions.FirstOrDefault(e => e.Language.Equals(job.Language, StringComparison.OrdinalIgnoreCase));
            if (edition is null || edition.Saved < edition.Total) return job.State;
        }
        if (recent is null) return "待翻译";
        if (recent.NeedsReview > 0) return "待核对";
        return recent.Saved == recent.Total ? "已完成" : "部分已翻译";
    }

    private void RefreshLibraryLabels()
    {
        var previous = LibraryFilter.SelectedIndex;
        refreshingLibrary = true;
        try
        {
            LibraryFilter.ItemsSource = LibraryStatuses.Select(status =>
                new LibraryFilterChoice(status, $"{UiText.Get(status)} {libraryItems.Count(item => status == "全部" || item.State == status)}")).ToArray();
            LibraryFilter.SelectedIndex = Math.Max(0, previous);
        }
        finally { refreshingLibrary = false; }
        ApplyLibraryFilter();
    }

    private void LibraryFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!updating && !refreshingLibrary && Books is not null) ApplyLibraryFilter();
    }

    private void ApplyLibraryFilter()
    {
        var retained = Books.SelectedItems.OfType<LibraryItem>().Select(item => item.Id).ToHashSet();
        var filter = (LibraryFilter.SelectedItem as LibraryFilterChoice)?.State ?? "全部";
        var query = LibrarySearch.Text.Trim();
        var filtered = libraryItems.Where(item =>
            (filter == "全部" || item.State == filter) &&
            (item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             item.Book.Author.Contains(query, StringComparison.CurrentCultureIgnoreCase))).ToList();
        var view = new ListCollectionView(filtered);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LibraryItem.Month)));
        refreshingLibrary = true;
        try
        {
            Books.ItemsSource = view;
            if (libraryMultiSelect)
            {
                foreach (var item in filtered.Where(item => retained.Contains(item.Id))) Books.SelectedItems.Add(item);
            }
            else Books.SelectedItem = filtered.FirstOrDefault(item => retained.Contains(item.Id)) ?? filtered.FirstOrDefault();
        }
        finally { refreshingLibrary = false; }
        LibraryEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LibraryEmptyText.Text = UiText.Get(libraryItems.Count == 0 ? "导入 EPUB 开始翻译" : "没有符合当前筛选的图书");
        UpdateLibrarySelectionActions();
        ShowLibraryDetails();
    }

    private void LibrarySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingLibrary || LibraryDetails is null) return;
        UpdateLibrarySelectionActions();
        ShowLibraryDetails();
    }

    private void LibraryMultiSelectClick(object sender, RoutedEventArgs e) => SetLibraryMultiSelect(!libraryMultiSelect);

    private void SetLibraryMultiSelect(bool enabled)
    {
        if (libraryMultiSelect == enabled) return;
        var previouslySelected = Books.SelectedItem as LibraryItem;
        if (enabled) detailBeforeMultiSelect = previouslySelected?.Id;
        libraryMultiSelect = enabled;
        refreshingLibrary = true;
        try
        {
            if (Books.SelectionMode == SelectionMode.Single) Books.SelectedIndex = -1;
            else Books.SelectedItems.Clear();
            Books.SelectionMode = enabled ? SelectionMode.Multiple : SelectionMode.Single;
            if (!enabled)
            {
                var visible = Books.Items.OfType<LibraryItem>();
                Books.SelectedItem = previouslySelected ??
                    visible.FirstOrDefault(item => item.Id == detailBeforeMultiSelect) ??
                    visible.FirstOrDefault();
                detailBeforeMultiSelect = null;
            }
        }
        finally { refreshingLibrary = false; }
        LibrarySelectButton.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        LibrarySelectionActions.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        LibraryDetailsColumn.MinWidth = enabled ? 0 : 228;
        LibraryDetailsColumn.Width = enabled ? new GridLength(0) : new GridLength(.44, GridUnitType.Star);
        LibraryDetailsGap.Width = new GridLength(enabled ? 0 : 12);
        UpdateLibrarySelectionActions();
        ShowLibraryDetails();
    }

    private void UpdateLibrarySelectionActions()
    {
        if (LibraryDeleteButton is null || Books is null) return;
        var count = Books.SelectedItems.Count;
        LibrarySelectedCount.Text = UiText.Format("已选 {0} 本", count);
        LibraryDeleteButton.IsEnabled = libraryMultiSelect && count > 0 && activeWork is null && !preparingJobs;
        LibraryTranslateButton.IsEnabled = count > 0 && !preparingJobs;
    }

    private void LibraryRowDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!libraryMultiSelect) OpenSelectedBook(sender, e);
    }

    private void LibraryKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!libraryMultiSelect) { BookKey(sender, e); return; }
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            SetLibraryMultiSelect(false);
            LibrarySelectButton.Focus();
        }
    }

    private void DeleteBooksClick(object sender, RoutedEventArgs e)
    {
        if (!libraryMultiSelect || activeWork is not null || preparingJobs) return;
        var selected = Books.SelectedItems.OfType<LibraryItem>().ToArray();
        if (selected.Length == 0) return;
        var ids = selected.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var targets = string.Join("\n", selected.Select(row => row.Title));
        if (Ask("删除所选书籍", Note(UiText.Format(
                "从 Verso 书库删除所选 {0} 本书及其本地译文、词汇表和任务。原始 EPUB 和导出文件将保留。\n\n{1}",
                selected.Length, targets)), "删除书籍") != true) return;
        if (activeWork is not null || preparingJobs || (book is { } open && ids.Contains(open.Id) && !SaveBeforeMoving())) return;
        TryAction(() =>
        {
            var deletion = store.DeleteLibraryBooks(ids);
            previousEditionView = null;
            activeEdition = activeEdition with { Revision = -1 };
            jobs.RemoveAll(job => ids.Contains(job.BookId));
            foreach (var id in ids)
            {
                libraryCovers.Remove(id);
                recentCovers.Remove(id);
            }
            if (book is { } document && ids.Contains(document.Id)) ClearDeletedBook();
            RefreshJobs();
            RefreshBooks();
            Say(deletion.RetainedCopies > 0
                ? UiText.Format("已删除 {0} 本书。{1} 份工作区副本因占用或路径异常而保留。", deletion.Removed, deletion.RetainedCopies)
                : UiText.Format("已删除 {0} 本书。", deletion.Removed));
        });
    }

    private void ClearDeletedBook()
    {

        updating = true;
        book = null;
        chapter = null;
        persistedCursor = null;
        previousEditionView = null;
        activeEdition = new("", -1, edition.Clear(), new(), new());
        savedEditionLanguages = [];
        parallelEditionLanguage = null;
        language = "zh-Hans";
        SetLanguageControl();
        BookHeading.Text = UiText.Get("工作台");
        StartFocus(null,null);
        LoadMaterials();
    }

    private async void ShowLibraryDetails()
    {
        var selected = Books.SelectedItem as LibraryItem;
        LibraryDetails.Visibility = selected is null || libraryMultiSelect ? Visibility.Collapsed : Visibility.Visible;
        if (selected is null || libraryMultiSelect) { DetailCover.Source = null; return; }
        DetailCover.Source = null;
        DetailTitle.Text = selected.Title;
        DetailAuthor.Text = selected.Book.Author;
        DetailState.Text = selected.StatusLabel;
        DetailEditions.ItemsSource = selected.Editions.Select(edition =>
        {
            var recent = selected.History.FirstOrDefault(job => job.Language.Equals(edition.Language, StringComparison.OrdinalIgnoreCase));
            return new EditionCard($"{LanguageName(edition.Language)}   ·   {UiText.Format("{0}/{1} 段", edition.Saved, edition.Total)}",
                string.Join("   ·   ", new[] { recent?.Choice.Model, $"{edition.UpdatedAt.ToLocalTime():yyyy/MM/dd}" }
                    .Where(text => !string.IsNullOrWhiteSpace(text))));
        }).ToArray();
        var bitmap = await CoverFor(selected).ConfigureAwait(false);
        if (Dispatcher.HasShutdownStarted) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (!libraryMultiSelect && ReferenceEquals(Books.SelectedItem, selected)) DetailCover.Source = bitmap;
        });
    }

    private async void LibraryCoverLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image || image.DataContext is not LibraryItem item) return;
        image.Source = null;
        var bitmap = await CoverFor(item).ConfigureAwait(false);
        if (Dispatcher.HasShutdownStarted) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(image.DataContext, item)) image.Source = bitmap;
        });
    }

    private void LibraryCoverContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Image { IsLoaded: true })
            LibraryCoverLoaded(sender, new RoutedEventArgs());
    }

    private Task<ImageSource?> CoverFor(LibraryItem item)
    {
        // All cache access is on the dispatcher. Workers only decode frozen images.
        recentCovers.Remove(item.Id);
        recentCovers.AddFirst(item.Id);
        if (libraryCovers.TryGetValue(item.Id, out var pending)) return pending;
        if (recentCovers.Count > 48)
        {
            libraryCovers.Remove(recentCovers.Last!.Value);
            recentCovers.RemoveLast();
        }
        return libraryCovers[item.Id] = Task.Run<ImageSource?>(async () =>
        {
            await coverWorkers.WaitAsync().ConfigureAwait(false);
            try
            {
                var data = EpubService.ReadCover(item.Book.SourcePath);
                if (data is null) return null;
                using var stream = new MemoryStream(data, writable: false);
                var thumbnail = new BitmapImage();
                thumbnail.BeginInit();
                thumbnail.CacheOption = BitmapCacheOption.OnLoad;
                thumbnail.DecodePixelWidth = 180;
                thumbnail.StreamSource = stream;
                thumbnail.EndInit();
                thumbnail.Freeze();
                return thumbnail;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or
                ArgumentException or FormatException or System.Xml.XmlException or System.Runtime.InteropServices.COMException)
            {
                return null;
            }
            finally { coverWorkers.Release(); }
        });
    }

    private void RevealBookClick(object sender, RoutedEventArgs e)
    {
        if (Books.SelectedItem is not LibraryItem selected) return;
        TryAction(() =>
        {
            var source = selected.Book;
            var path = source.OriginalPath is { } original && File.Exists(original) ? original : source.SourcePath;
            var explorer = new ProcessStartInfo("explorer.exe");
            explorer.ArgumentList.Add("/select," + path);
            Process.Start(explorer);
        });
    }

    private void LibraryGlossaryClick(object sender, RoutedEventArgs e)
    {
        if (Books.SelectedItem is not LibraryItem item || !SaveBeforeMoving()) return;
        TryAction(() =>
        {
            var document = store.OpenBook(item.Id);
            OpenDocument(document);
            MaterialsTab.IsChecked = true;
        });
    }

    private sealed record LibraryFilterChoice(string State, string Label);
    private sealed record EditionCard(string Title, string Detail);
    private sealed record LibraryItem(BookSummary Book, DateTimeOffset Modified, string State,
        BookEditionProgress[] Editions, VerseJob[] History)
    {
        public string Id => Book.Id;
        public string Title => Book.Title;
        public string StatusLabel => UiText.Get(State);
        public string Month => Modified.ToLocalTime().ToString(UiText.Get("yyyy 年 MM 月"), UiText.Culture);
        public string Detail => string.Join("   ·   ", new[] { Book.Author,
            Editions.Length == 0 ? LanguageName(Book.SourceLanguage) : $"{LanguageName(Book.SourceLanguage)} → {LanguageName(Editions[0].Language)}",
            Modified.ToLocalTime().ToString("yyyy/MM/dd") }.Where(text => !string.IsNullOrWhiteSpace(text)));
        public string Progress => Editions.FirstOrDefault() is { } latest ? UiText.Format("{0}/{1} 段", latest.Saved, latest.Total) : "";
    }
}
