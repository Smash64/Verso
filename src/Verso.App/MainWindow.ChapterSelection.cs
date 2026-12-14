using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private bool byParagraph, multi, tiles, narrow, sidebar = true;
    private readonly HashSet<string> selection = new();
    private string? anchor;
    private Point? scopeDrag;
    private readonly List<NavEntry> visible = [];
    private readonly Dictionary<string, FocusLine> lines = [];
    private readonly Dictionary<string, int> chapterNumbers = [];
    private int displayedFilter;
    private int readingSize = 18;
    private static Visibility VisibleIf(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
    private static readonly FocusNote EmptyNote = new();
    private FocusNote NoteFor(string id) => activeEdition.Notes.GetValueOrDefault(id) ?? EmptyNote;
    private sealed class ChapterStats
    {
        public int[] Counts { get; } = new int[5];
        public int Running { get; set; }
        public void Count(FocusFacts facts, int delta)
        {
            for (int index = 0; index < Counts.Length; index++)
                if (facts.Matches(index)) Counts[index] += delta;
        }
    }

    private void BeginParagraphs(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (activeEdition.ByParagraph.TryGetValue(id, out var stats) && inFlight.Add(id)) stats.Running++;
    }

    private void ClearRunning()
    {
        inFlight.Clear();
        foreach (var stats in activeEdition.Chapters.Values) stats.Running = 0;
    }
    private FocusFacts Facts(BookParagraph p) => activeEdition.Facts[p.Id];
    private sealed record NavEntry(string Id, string Number, string Title, string Detail, bool Current, bool Checked, bool Tiles, Visibility Mark)
    {
        public string Preview => $"{Number}  {Title} · {Detail}";
    }

    private EditionView ReadEditionView(BookDocument document, string target, long revision)
    {
        var drafts = store.ReadEdition(document.Id, target).ToImmutableDictionary();
        var notes = store.FocusNotes(document.Id, target);
        foreach (var job in jobs.Where(j => j.BookId == document.Id && j.Language.Equals(target, StringComparison.OrdinalIgnoreCase)
            && !j.MaterialsOnly && !j.Focus && j.State != "完成"))
        {
            var legacy = store.ReadSetting<Dictionary<string, TranslationCandidate>>("job-candidates:" + job.Id);
            if (legacy != null)
                foreach (var (id, candidate) in legacy)
                    if (!drafts.ContainsKey(id) && notes.TryAdd(id, new(candidate)))
                        store.PreserveCandidate(document.Id, target, candidate);
        }
        var view = new EditionView(target, revision, drafts, notes, new());
        foreach (var ch in document.Chapters)
        {
            var stats = new ChapterStats();
            view.Chapters.Add(ch.Id, stats);
            foreach (var p in ch.Paragraphs)
            {
                var facts = FocusFacts.Get(p, drafts.GetValueOrDefault(p.Id), notes.GetValueOrDefault(p.Id) ?? EmptyNote, document.SourceLanguage, target);
                view.Facts.Add(p.Id, facts);
                view.ByParagraph.Add(p.Id, stats);
                stats.Count(facts, 1);
            }
        }
        return view;
    }

    private void InitializeFocus()
    {
        tiles = store.ReadSetting<bool>("focus-tiles");
        if (store.ReadSetting<int>("reading-size") is >= 14 and <= 28 and var size) readingSize = size;
        saveDelay.Tick += (_, _) => SaveBeforeMoving();
        PaperRows.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler((_, e) =>
        {
            if (e.OriginalSource is TextBox { IsReadOnly: false }) { composing = true; saveDelay.Stop(); }
        }), true);
        PaperRows.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler((_, _) =>
        {
            composing = false;
            if (dirty.Count > 0) saveDelay.Start();
        }), true);
        UpdateViewButtons();
        RefreshFocus();
    }

    private void StartFocus(string? chapterId, string? paragraphId)
    {
        ClearRunning();
        if (book != null && jobs.FirstOrDefault(j => IsRunning(j) && j.BookId == book.Id && !j.MaterialsOnly &&
            j.Language.Equals(language, StringComparison.OrdinalIgnoreCase)) is { } running)
        {
            var redo = running.Rework.ToHashSet();
            redo.ExceptWith(running.Processed);
            BeginParagraphs(running.Paragraphs.Where(id => !edition.ContainsKey(id) || redo.Contains(id)));
        }
        chapterNumbers.Clear();
        if (book != null)
            for (var i = 0; i < book.Chapters.Count; i++) chapterNumbers[book.Chapters[i].Id] = i + 1;
        chapter = book?.Chapters.FirstOrDefault(c => c.Id == chapterId) ?? book?.Chapters.FirstOrDefault();
        paragraph = chapter?.Paragraphs.FirstOrDefault(p => p.Id == paragraphId);
        dirty.Clear(); session = null; composing = false;
        ResetSelection();
        NavSearch.Clear();
        DraftStatus.Text = UiText.Get("已保存");
        RetrySave.Visibility = Visibility.Collapsed;
        RefreshFocus(true);
    }

    private void RefreshFocus(bool reveal = false, bool first = false)
    {
        if (PaperRows == null || composing || dirty.Count != 0) return;
        var items = chapter?.Paragraphs ?? [];
        var matches = items.Where(p => Facts(p).Matches(displayedFilter)).ToList();
        if (first) paragraph = matches.FirstOrDefault();
        else if (paragraph == null || !matches.Contains(paragraph))
        {
            var index = items.ToList().FindIndex(p => p.Id == paragraph?.Id);
            paragraph = items.Skip(index + 1).FirstOrDefault(p => Facts(p).Matches(displayedFilter)) ?? matches.LastOrDefault();
        }
        var shown = byParagraph ? matches.Where(p => p == paragraph).ToList() : matches;
        if (lines.Count != shown.Count || shown.Any(p => !lines.TryGetValue(p.Id, out var row) || row.P != p || row.Language != language))
        {
            lines.Clear();
            var number = 0;
            foreach (var p in items)
            {
                number++;
                if (Facts(p).Matches(displayedFilter) && (!byParagraph || p == paragraph)) lines[p.Id] = new(this, p, number);
            }
            PaperRows.ItemsSource = lines.Values.ToList();
            reveal = true;
        }
        else foreach (var line in lines.Values) line.Reload();
        EmptyPaper.Visibility = VisibleIf(lines.Count == 0);
        EmptyTitle.Text = UiText.Get(book == null ? "请先从书库打开一本书" : "当前范围无匹配段落");
        ResetFilter.Visibility = VisibleIf(displayedFilter != 0);
        ReadOpen.IsEnabled = ExportButton.IsEnabled = book != null;
        RefreshNavigation();
        UpdateCounters();
        if (reveal && paragraph != null && lines.TryGetValue(paragraph.Id, out var focus)) PaperRows.ScrollIntoView(focus);
        RememberPosition();
    }

    private void RememberPosition()
    {
        if (book == null || chapter == null) return;
        var cursor = new ReadingCursor(language, chapter.Id, paragraph?.Id);
        if (cursor != persistedCursor && TryAction(() => store.SaveSetting("cursor:" + book.Id, cursor))) persistedCursor = cursor;
    }

    private void UpdateCounters()
    {
        var counts = chapter == null ? null : activeEdition.Chapters[chapter.Id].Counts;
        for (int i = 0; i < Filters.Items.Count; i++)
        {
            if (Counters.Children.Count == i)
            {
                var index = i;
                var button = new Button
                {
                    Style = (Style)FindResource("CompactButton"),
                    FontSize = 12,
                    Padding = new Thickness(5, 1, 5, 1),
                    BorderThickness = new Thickness(0)
                };
                button.Click += (_, _) => Filters.SelectedIndex = index;
                Counters.Children.Add(button);
            }
            var b = (Button)Counters.Children[i];
            var label = ((ComboBoxItem)Filters.Items[i]).Content;
            var next = $"{label} {counts?[i] ?? 0}";
            if (!Equals(b.Content, next)) b.Content = next;
            if (b.Tag is bool selected && selected == (i == displayedFilter)) continue;
            b.Tag = i == displayedFilter;
            b.SetResourceReference(BackgroundProperty, i == displayedFilter ? "Selection" : "Paper");
            b.SetResourceReference(ForegroundProperty, i == displayedFilter ? "Accent" : "Muted");
        }
    }

    private void RefreshNavigation(bool reveal = true)
    {
        if (DirectoryRows == null) return;
        var q = NavSearch.Text.Trim();
        SearchHint.Text = UiText.Get(byParagraph ? "搜索段落" : "搜索章节");
        SearchHint.Visibility = VisibleIf(q.Length == 0);
        NavTitle.Text = UiText.Get(byParagraph ? "段落" : "章节");
        visible.Clear();
        void Add(string id, int n, string title, string detail, bool current)
        {
            if (q.Length > 0 && !n.ToString("00").Contains(q) && !title.Contains(q, StringComparison.CurrentCultureIgnoreCase)) return;
            visible.Add(new(id, n.ToString("00"), title, detail, current, selection.Contains(id), tiles, VisibleIf(multi)));
        }
        if (!byParagraph && book != null)
            foreach (var ch in book.Chapters)
            {
                var stats = activeEdition.Chapters[ch.Id];
                var total = stats.Counts[0];
                var done = total - stats.Counts[1];
                var symbol = stats.Running > 0 ? "◷ " :
                    stats.Counts[3] > 0 ? "! " : done == total && total > 0 ? "✓ " : "";
                Add(ch.Id, chapterNumbers[ch.Id], ch.Title, $"{symbol}{done}/{total}", ch == chapter);
            }
        else if (chapter != null)
            for (int i = 0; i < chapter.Paragraphs.Count; i++)
            {
                var p = chapter.Paragraphs[i];
                if (Facts(p).Matches(displayedFilter)) Add(p.Id, i + 1, p.Text, LineStatus(p), p == paragraph);
            }
        var scroll = ChildOfType<ScrollViewer>(DirectoryRows);
        var offset = scroll?.VerticalOffset ?? 0;
        if (DirectoryRows.ItemsSource is not NavEntry[] currentItems || !visible.SequenceEqual(currentItems))
            DirectoryRows.ItemsSource = visible.ToArray();
        if (!reveal) scroll?.ScrollToVerticalOffset(offset);
        if (reveal && visible.Find(x => x.Current) is { } current) DirectoryRows.ScrollIntoView(current);
        NavEmpty.Visibility = VisibleIf(visible.Count == 0);
        MultiTools.Visibility = VisibleIf(multi);
        MultiLabel.Visibility = multi ? Visibility.Hidden : Visibility.Visible;
        MultiBack.Visibility = VisibleIf(multi);
        var action = UiText.Get(multi ? "退出多选" : "多选");
        Multi.ToolTip = action;
        System.Windows.Automation.AutomationProperties.SetName(Multi, action);
        MultiCount.Text = UiText.Format("已选 {0}", selection.Count);
        UpdateChapterCommands();
    }

    private void UpdateChapterCommands()
    {
        if (TranslateSelectionButton == null) return;
        var index = chapter?.Paragraphs.ToList().FindIndex(x => x == paragraph) ?? -1;
        var n = chapter == null ? 0 : chapterNumbers.GetValueOrDefault(chapter.Id);
        ScopeLabel.Text = multi ? selection.Count == 0 ? UiText.Get("请选择范围") :
            UiText.Format(byParagraph ? "已选 {0} 段" : "已选 {0} 章", selection.Count) :
            chapter == null ? "" : byParagraph && index >= 0 ? UiText.Format("第 {0} 章 · 第 {1} 段", n, index + 1) : UiText.Format("第 {0} 章", n);
        TranslateSelectionButton.ToolTip = UiText.Get(byParagraph ? "翻译所选段落或当前段落" : "翻译所选章节或当前页面（本章）");
        KeepButton.ToolTip = UiText.Get(byParagraph ? "保留所选段落或当前段落的原文" : "保留所选章节或本章的原文");
        var any = multi ? selection.Count > 0 : byParagraph ? paragraph != null : chapter?.Paragraphs.Count > 0;
        TranslateSelectionButton.IsEnabled = !preparingJobs && any;
        KeepButton.IsEnabled = any;
        Previous.Content = UiText.Get(byParagraph ? "‹ 上一段" : "‹ 上一章");
        Next.Content = UiText.Get(byParagraph ? "下一段 ›" : "下一章 ›");
        Previous.IsEnabled = byParagraph ? index > 0 && chapter!.Paragraphs.Take(index).Any(p => Facts(p).Matches(displayedFilter)) : n > 1;
        Next.IsEnabled = byParagraph ? index >= 0 && chapter!.Paragraphs.Skip(index + 1).Any(p => Facts(p).Matches(displayedFilter)) : n < book?.Chapters.Count;
    }

    private void ResetSelection() { multi = false; selection.Clear(); anchor = null; }
    private void ToggleMulti(object sender, RoutedEventArgs e)
    {
        if (!SaveBeforeMoving()) return;
        if (multi) ResetSelection(); else multi = true;
        RefreshNavigation(false);
    }
    private void SelectNav(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is "All") selection.UnionWith(visible.Select(x => x.Id));
        else selection.Clear();
        anchor = null;
        RefreshNavigation(false);
    }
    private void ChooseItem(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is NavEntry entry)
            ChooseEntry(entry, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }
    private void ChooseEntry(NavEntry entry, bool range)
    {
        if (!SaveBeforeMoving()) return;
        if (multi)
        {
            var start = visible.FindIndex(x => x.Id == anchor);
            var end = visible.IndexOf(entry);
            if (range && start >= 0 && end >= 0)
                selection.UnionWith(visible.Skip(Math.Min(start, end)).Take(Math.Abs(start - end) + 1).Select(x => x.Id));
            else if (!selection.Add(entry.Id)) selection.Remove(entry.Id);
            anchor = entry.Id;
            RefreshNavigation(false);
            return;
        }
        if (byParagraph) paragraph = chapter!.Paragraphs.First(x => x.Id == entry.Id);
        else { chapter = book!.Chapters.First(x => x.Id == entry.Id); paragraph = null; }
        RefreshFocus(true);
        if (narrow) { sidebar = false; SidebarLayout(); }
    }

    private void ScopeDown(object sender, MouseButtonEventArgs e)
    {
        scopeDrag = e.GetPosition((Grid)sender); ((Grid)sender).CaptureMouse(); e.Handled = true;
    }
    private void ScopeUp(object sender, MouseButtonEventArgs e)
    {
        if (scopeDrag is not { } start) return;
        scopeDrag = null;
        var x = e.GetPosition((Grid)sender).X;
        ((Grid)sender).ReleaseMouseCapture();
        e.Handled = true;
        ChangeScope(Math.Abs(x - start.X) > 22 ? x > start.X : x >= 72);
    }
    private void ScopeClick(object sender, RoutedEventArgs e) => ChangeScope(sender == ParagraphSwitch);
    private void ChangeScope(bool value)
    {
        if (byParagraph == value || !SaveBeforeMoving()) return;
        byParagraph = value;
        ResetSelection(); NavSearch.Clear();
        ChapterSwitch.SetResourceReference(ForegroundProperty, value ? "Accent" : "PrimaryInk");
        ParagraphSwitch.SetResourceReference(ForegroundProperty, value ? "PrimaryInk" : "Accent");
        ScopeSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(value ? 70 : 0, TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 170 : 0)));
        RefreshFocus(true);
    }
    private void UpdateViewButtons()
    {
        DirectoryRows.ItemsPanel = (ItemsPanelTemplate)WorkbenchPage.FindResource(tiles ? "TilePanel" : "ListPanel");
        DirectoryView.Content = tiles ? "\uE8FD" : "\uE80A";
        var target = UiText.Get(tiles ? "列表" : "网格");
        DirectoryView.ToolTip = target;
        System.Windows.Automation.AutomationProperties.SetName(DirectoryView, target);
    }
    private void SetDirectory(object sender, RoutedEventArgs e)
    {
        tiles = !tiles; UpdateViewButtons(); RefreshNavigation();
        TryAction(() => store.SaveSetting("focus-tiles", tiles));
    }
    private void SearchChanged(object sender, TextChangedEventArgs e) => RefreshNavigation(false);
    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || PaperRows == null) return;
        if (!SaveBeforeMoving()) { updating = true; Filters.SelectedIndex = displayedFilter; updating = false; return; }
        displayedFilter = Filters.SelectedIndex;
        RefreshFocus(true, true);
    }
    private void ResetClick(object sender, RoutedEventArgs e) => Filters.SelectedIndex = 0;
    private void MoveClick(object sender, RoutedEventArgs e) => MoveFocusItem(int.Parse((string)((Button)sender).Tag));
    private void MoveFocusItem(int delta)
    {
        if (book == null || chapter == null || !SaveBeforeMoving()) return;
        if (byParagraph)
        {
            var rows = chapter.Paragraphs.Where(p => Facts(p).Matches(displayedFilter)).ToList();
            if (rows.ElementAtOrDefault(rows.FindIndex(p => p == paragraph) + delta) is not { } next) { Say("本章已处理完"); return; }
            paragraph = next;
        }
        else
        {
            if (book.Chapters.ElementAtOrDefault(chapterNumbers[chapter.Id] - 1 + delta) is not { } next) return;
            chapter = next; paragraph = null;
        }
        RefreshFocus(true);
    }
    private void ToggleDirectory(object sender, RoutedEventArgs e) { sidebar = !sidebar; SidebarLayout(); }
    private void SidebarLayout()
    {
        ChapterSidebar.Width = ActualWidth < 1100 ? 240 : 275;
        Grid.SetColumnSpan(ChapterSidebar, narrow ? 2 : 1);
        ChapterColumn.Width = new GridLength(!narrow && sidebar ? ChapterSidebar.Width : 0);
        ChapterSidebar.Visibility = VisibleIf(sidebar);
    }
    private void PositionGrip(double y)
    {
        if (PaperDivider.Template.FindName("Grip", PaperDivider) is FrameworkElement grip)
        {
            if (grip.RenderTransform is not TranslateTransform { IsFrozen: false } offset)
                grip.RenderTransform = offset = new TranslateTransform();
            offset.Y =
                Math.Clamp(y - grip.Height / 2, 0, Math.Max(0, PaperDivider.ActualHeight - grip.Height));
        }
    }

    private void FadeGrip(bool show)
    {
        if (PaperDivider.Template.FindName("Grip", PaperDivider) is not FrameworkElement grip) return;
        var duration = SystemParameters.ClientAreaAnimation ? (show ? 125 : 185) : 0;
        grip.BeginAnimation(OpacityProperty, new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void DividerEnter(object sender, MouseEventArgs e)
    {
        PositionGrip(e.GetPosition(PaperDivider).Y);
        FadeGrip(true);
    }

    private void DividerMove(object sender, MouseEventArgs e) => PositionGrip(e.GetPosition(PaperDivider).Y);

    private void DividerLeave(object sender, MouseEventArgs e)
    {
        if (!PaperDivider.IsDragging) FadeGrip(false);
    }

    private void DividerReleased(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        FadeGrip(PaperDivider.IsMouseOver);

    private void HandleSize(object sender, SizeChangedEventArgs e)
    {
        if (ChapterSidebar == null || switchingImmersive || immersive != null) return;
        if (narrow != (ActualWidth < 800))
        {
            narrow = ActualWidth < 800; sidebar = !narrow;
            foreach (var line in lines.Values) line.Notify(nameof(FocusLine.Narrow));
        }
        SidebarLayout();
        PaperDivider.Visibility = VisibleIf(!narrow);
        KeyHint.Visibility = VisibleIf(ActualWidth > 1080 && WorkbenchPage.IsVisible);
        ScopeLabel.Width = ActualWidth < 760 ? 74 : 89;
        Filters.Width = ActualWidth < 760 ? 108 : 124;
        TranslateSelectionButton.Padding = KeepButton.Padding = new Thickness(ActualWidth < 760 ? 6 : 12, 4, ActualWidth < 760 ? 6 : 12, 4);
        DraftStatus.Visibility = VisibleIf(ActualWidth > 980 || RetrySave.IsVisible || dirty.Count > 0);
    }
}
