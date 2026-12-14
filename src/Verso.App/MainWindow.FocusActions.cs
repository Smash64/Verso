using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private BookParagraph[] Targets(BookParagraph? single = null)
    {
        if (single != null) return [single];
        if (book == null || chapter == null) return [];
        if (!multi) return byParagraph ? paragraph == null ? [] : [paragraph] : chapter.Paragraphs.ToArray();
        return byParagraph ? chapter.Paragraphs.Where(p => selection.Contains(p.Id)).ToArray()
            : book.Chapters.Where(c => selection.Contains(c.Id)).SelectMany(c => c.Paragraphs).ToArray();
    }
    private string DescribeRange(BookParagraph[] scope)
    {
        var hidden = scope.Count(p => !lines.ContainsKey(p.Id));
        var names = byParagraph ? string.Join("、", chapter!.Paragraphs.Select((p, i) => (p, i)).Where(x => multi ? selection.Contains(x.p.Id) : x.p == paragraph).Select(x => x.i + 1)) :
            string.Join("、", book!.Chapters.Where(c => multi ? selection.Contains(c.Id) : c == chapter).Select(c => $"{chapterNumbers[c.Id]} {c.Title}"));
        return UiText.Get(byParagraph ? "段落" : "完整章节") + "  " + names + "\n" + UiText.Format("共 {0} 段，其中 {1} 段未在正文显示。", scope.Length, hidden);
    }
    private int GroupFor(BookParagraph p)
    {
        var s = edition.GetValueOrDefault(p.Id);
        return s == null ? 0 : s.Origin == "keep-source" ? 3 : s.Reviewed ? 2 : 1;
    }

    private BookParagraph[]? ConfirmBatch(BookParagraph[] all, BookParagraph[] eligible)
    {
        var panel = new StackPanel();
        panel.Children.Add(Note(DescribeRange(all)));
        panel.Children.Add(Note(UiText.Format("跳过已有候选 {0} 段，排队或处理中 {1} 段。", all.Count(p => NoteFor(p.Id).Candidate != null),
            all.Length - eligible.Length - all.Count(p => NoteFor(p.Id).Candidate != null))));
        string[] labels = ["翻译空白段落并重试失败项", "为已有译文生成候选（含手改稿）", "为已审校译文生成候选", "为保留原文的段落生成候选"];
        var groups = eligible.GroupBy(GroupFor).OrderBy(g => g.Key).ToArray();
        var checks = groups.Select(g => Check(panel, $"{UiText.Get(labels[g.Key])}  ·  {g.Count()}", g.Key == (groups.Any(x => x.Key == 0) ? 0 : 1))).ToArray();
        BookParagraph[] Selected()
        {
            var enabled = groups.Where((g, i) => checks[i].IsChecked == true).Select(g => g.Key).ToHashSet();
            return eligible.Where(p => enabled.Contains(GroupFor(p))).ToArray();
        }
        return Ask("确认翻译范围", panel, "开始", setup: b =>
        {
            void Update()
            {
                var count = Selected().Length;
                b.IsEnabled = count > 0; b.Content = UiText.Format("开始 · {0} 段", count);
            }
            foreach (var cb in checks) cb.Click += (_, _) => Update();
            Update();
        }) == true ? Selected() : null;
    }
    private async void TranslateFocus(object sender, RoutedEventArgs e)
    {
        if (book == null || preparingJobs || !SaveBeforeMoving()) return;
        var one = (sender as Button)?.DataContext as FocusLine;
        var all = Targets(one?.P);
        if (all.Length == 0) return;
        var direct = one != null || byParagraph && !multi;
        var document = book; var target = language;
        var released = false;
        SetPreparingJobs(true);
        try
        {
            if (direct && NoteFor(all[0].Id).Candidate is { } candidate) { Compare(all[0], candidate); return; }
            var reserved = jobs.Where(j => !j.MaterialsOnly && j.BookId == document.Id && j.Language.Equals(target, StringComparison.OrdinalIgnoreCase)
                && (IsQueued(j) || IsRunning(j))).SelectMany(j => j.Paragraphs).ToHashSet();
            var eligible = all.Where(p => !reserved.Contains(p.Id) && NoteFor(p.Id).Candidate == null).ToArray();
            if (eligible.Length == 0) { Say("所选范围已有候选或已在队列中。"); return; }
            if (!direct && (multi || all.Length != eligible.Length || all.Any(p => edition.ContainsKey(p.Id)) || displayedFilter != 0))
                eligible = ConfirmBatch(all, eligible) ?? [];
            if (eligible.Length == 0) return;
            var current = CaptureCurrent();
            var ids = eligible.Select(p => p.Id).ToHashSet();
            var chapters = document.Chapters.Where(c => c.Paragraphs.Any(p => ids.Contains(p.Id))).Select(c => c.Id).ToArray();
            if (!direct && !multi && displayedFilter == 0 && edition.Count == 0 && eligible.Length == all.Length)
            {
                await ConfigureBatchAsync([document], target, chapters);
                return;
            }
            var versions = eligible.Where(p => edition.ContainsKey(p.Id) || NoteFor(p.Id).Stamp != null)
                .ToDictionary(p => p.Id, p => LocalStore.FocusVersion(edition.GetValueOrDefault(p.Id), NoteFor(p.Id)));
            var redo = ids.Where(edition.ContainsKey).ToArray();
            if (!NeedModel(current) || await AuthorizeJobRouteAsync(current) is not { } choice) return;
            var task = new VerseJob(Guid.NewGuid().ToString("N"), document.Id, document.Title, target, choice,
                eligible.Select(p => p.Id).ToArray(), chapters, "等待", 0, DateTimeOffset.Now, "")
            { Focus = true, Submitted = versions, Rework = redo, ThreeStyles = direct && redo.Length == 1 };
            var retry = direct && queuePaused && activeWork == null && immersive == null && IsDisplayedEdition(document, target)
                && NoteFor(all[0].Id).Error != null;
            SubmitJobs([task]);
            if (retry)
            {
                // A manual retry must not release other paused books.
                released = true;
                SetPreparingJobs(false);
                await RunBatchAsync([task]);
            }
        }
        catch (Exception ex) { Report(ex); }
        finally { if (!released) SetPreparingJobs(false); }
    }

    private void KeepParagraphClick(object sender, RoutedEventArgs e)
    {
        if (book == null || sender is not Button { DataContext: FocusLine { Available: true } line }) return;
        var p = line.P;
        if (!SaveBeforeMoving()) return;
        if (edition.GetValueOrDefault(p.Id)?.Origin == "keep-source") { Say("已保留原文"); return; }
        CommitEdits([new FocusEdit(p, FocusAction.Keep, Expected: VersionOf(p))], "已保留原文");
    }

    private void KeepFocus(object sender, RoutedEventArgs e)
    {
        if (book == null || !SaveBeforeMoving()) return;
        var all = Targets();
        var targets = all.Where(p => edition.GetValueOrDefault(p.Id)?.Origin != "keep-source").ToArray();
        if (targets.Length == 0) { Say("已保留原文"); return; }
        var drafts = targets.Count(p => edition.ContainsKey(p.Id));
        var candidates = targets.Count(p => NoteFor(p.Id).Candidate != null);
        var edits = targets.Select(p => new FocusEdit(p, FocusAction.Keep, Expected: VersionOf(p))).ToArray();
        if ((!byParagraph || all.Length > 1 || drafts + candidates > 0 || multi) &&
            Ask("保留原文", Note(DescribeRange(all) + "\n\n" + UiText.Format("将保留 {0} 段原文，归档 {1} 段已有稿，移除 {2} 个候选。8 秒内可撤销。", targets.Length, drafts, candidates)), "保留原文") != true) return;
        CommitEdits(edits, "已保留原文");
    }
    private string VersionOf(BookParagraph p) => LocalStore.FocusVersion(edition.GetValueOrDefault(p.Id), NoteFor(p.Id)) ?? "";
    private void ReviewClick(object sender, RoutedEventArgs e) => Review(((FocusLine)((Button)sender).DataContext).P, false);
    private void Review(BookParagraph p, bool advance)
    {
        if (book == null || chapter == null || !SaveBeforeMoving()) return;
        TryAction(() =>
        {
            var s = store.FocusRead(book.Id, language, p.Id);
            if (s.Current == null) { Say("请先填写译文。"); return; }
            var reopen = s.Current.Reviewed && !advance;
            if (!s.Current.Reviewed && (s.History.Count > 0 || s.Note.Candidate != null) &&
                Ask("完成审校", Note(UiText.Format("保留当前译文，自动清空本段 {0} 条历史译文，并移除未采用的候选。可在 8 秒内撤销。", s.History.Count)), "完成审校") != true) return;
            var next = advance ? chapter.Paragraphs.SkipWhile(x => x != p).Skip(1).FirstOrDefault(x => Facts(x).Matches(displayedFilter)) : null;
            if (!advance || !s.Current.Reviewed)
                if (!CommitEdits([new(p, reopen ? FocusAction.Reopen : FocusAction.Review, Expected: LocalStore.FocusVersion(s.Current, s.Note))],
                    reopen ? null : "已完成审校")) return;
            if (next != null) { paragraph = next; RefreshFocus(true); }
            else if (advance) Say("本章已处理完");
        });
    }
    private bool CommitEdits(FocusEdit[] edits, string? undoLabel = null)
    {
        if (book == null) return false;
        return TryAction(() =>
        {
            var token = store.FocusChange(book.Id, language, edits);
            var items = edits.ToDictionary(edit => edit.Item.Id, edit => edit.Item);
            if (undoLabel != null) OfferUndo(token, UndoNotices, undoLabel, items);
            ApplySnapshots(token.After, items);
        });
    }
    private void ApplySnapshots(List<FocusSnapshot> snapshots, Dictionary<string, BookParagraph> items)
    {
        foreach (var state in snapshots) UpdateSnapshot(items[state.Id], state);
        RefreshFocus();
        DraftStatus.Text = UiText.Get("已保存");
    }
    private void OfferUndo(FocusUndo token, Panel host, string label, Dictionary<string, BookParagraph> items, Action? redraw = null)
    {
        var undo = new Button { Content = UiText.Get(label) + "    " + UiText.Get("撤销"), Style = (Style)FindResource("Primary"), Margin = new Thickness(3) };
        host.Children.Add(undo);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, token.Deadline - Environment.TickCount64)) };
        void Remove() { timer.Stop(); host.Children.Remove(undo); }
        timer.Tick += (_, _) => Remove(); timer.Start();
        undo.Click += (_, _) => TryAction(() =>
        {
            if (!SaveBeforeMoving()) return;
            if (book?.Id != token.Book || !language.Equals(token.Language, StringComparison.OrdinalIgnoreCase)) { Say("请返回原书及对应语言后撤销。"); return; }
            if (!store.FocusUndoChange(token)) { Say("已超时或稿件已变化，未覆盖后续编辑。"); return; }
            Remove();
            ApplySnapshots(token.Before, items);
            redraw?.Invoke();
        });
    }

    private (Grid Grid, DockPanel Right) TwoPanes(BookParagraph p, string rightLabel)
    {
        var grid = new Grid();
        var vertical = Math.Min(1140, SystemParameters.WorkArea.Width * .94) < 760;
        grid.ColumnDefinitions.Add(new());
        grid.RowDefinitions.Add(new());
        if (vertical) grid.RowDefinitions.Add(new()); else grid.ColumnDefinitions.Add(new());
        DockPanel Pane(string title, int n)
        {
            var pane = new DockPanel { Margin = new Thickness(12, 4, 12, 4) };
            var header = Note(UiText.Get(title)); header.FontWeight = FontWeights.SemiBold;
            header.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            DockPanel.SetDock(header, Dock.Top); pane.Children.Add(header);
            if (vertical) Grid.SetRow(pane, n); else Grid.SetColumn(pane, n);
            grid.Children.Add(pane); return pane;
        }
        var left = Pane("当前译文", 0);
        left.Children.Add(ComparisonText(edition.TryGetValue(p.Id, out var s) ? p.DisplayDraft(s) : UiText.Get("暂无译文")));
        return (grid, Pane(rightLabel, 1));
    }
    private TextBox ComparisonText(string text) => new()
    {
        Text = text,
        FontSize = readingSize,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        IsReadOnly = true,
        VerticalContentAlignment = VerticalAlignment.Top,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(3, 4, 10, 4),
        FontFamily = new FontFamily("Georgia, SimSun, Microsoft YaHei UI")
    };
    private void Compare(BookParagraph p, TranslationCandidate candidate)
    {
        var (grid, right) = TwoPanes(p, "候选译文");
        var version = VersionOf(p);
        var options = new[] { candidate.Text }.Concat(candidate.Alternatives ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
        if (options.Length == 0) return;
        var preview = ComparisonText("");
        preview.IsReadOnly = false;
        var selector = new ComboBox
        {
            ItemsSource = options.Select((_, i) => candidate.AlternativeStyles?.ElementAtOrDefault(i) switch
        {
            "faithful" => UiText.Get("忠实原文"),
            "natural" => UiText.Get("自然流畅"),
            "literary" => UiText.Get("文学表达"),
            _ => UiText.Format("版本 {0}", i + 1)
        }).ToArray(),
            Visibility = VisibleIf(options.Length > 1)
        };
        string original = "";
        selector.SelectionChanged += (_, _) =>
        {
            var text = options[selector.SelectedIndex];
            preview.Text = selectedText(text);
            original = preview.Text;
        };
        string selectedText(string text) => p.TryStructuredDraft(text) is { } runs ?
            p.DisplayDraft(new(p.Id, runs, false, "candidate", DateTimeOffset.UtcNow)) : TranslationEngine.RemoveBoundaries(text);
        selector.SelectedIndex = 0;
        DockPanel.SetDock(selector, Dock.Top); right.Children.Add(selector);
        if (candidate.Issue != null || !candidate.IsComplete || !candidate.FormatValid)
        {
            var warning = Note(UiText.Get(candidate.Issue ?? "请核对候选的完整性及格式。"));
            DockPanel.SetDock(warning, Dock.Top); right.Children.Add(warning);
        }
        right.Children.Add(preview);
        var discard = false;
        if (Ask(UiText.Format("第 {0} 段 · 对比候选", lines[p.Id].Number), grid, "采用候选", () => !string.IsNullOrWhiteSpace(preview.Text),
            secondaryText: "放弃候选", secondary: () => discard = true, wide: true) == true)
            CommitEdits([new(p, FocusAction.Adopt, preview.Text, Runs: preview.Text == original ? p.TryStructuredDraft(options[selector.SelectedIndex]) : null, Expected: version)]);
        else if (discard) CommitEdits([new(p, FocusAction.Discard, Expected: version)]);
    }

    private void HistoryClick(object sender, RoutedEventArgs e)
    {
        if (book == null || !SaveBeforeMoving()) return;
        var row = (FocusLine)((Button)sender).DataContext;
        TryAction(() => ShowHistory(row.P, row.Number));
    }
    private void ShowHistory(BookParagraph p, int number)
    {
        if (book == null) return;
        var (grid, right) = TwoPanes(p, "历史版本");
        var undo = new WrapPanel();
        DockPanel.SetDock(undo, Dock.Bottom); right.Children.Add(undo);
        var entries = new StackPanel();
        var scroll = new ScrollViewer { Content = entries, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        right.Children.Add(scroll);
        void Draw()
        {
            var offset = scroll.VerticalOffset;
            entries.Children.Clear();
            var history = store.FocusRead(book.Id, language, p.Id).History;
            if (history.Count == 0) entries.Children.Add(Note(UiText.Get("暂无历史译文")));
            foreach (var item in history)
            {
                var id = item.SavedAt.ToString("O");
                var bar = new DockPanel { Margin = new Thickness(0, 6, 6, 8) };
                var remove = new Button { Content = "×", Foreground = Brushes.Firebrick, FontSize = 19, Padding = new Thickness(9, 0, 9, 0), ToolTip = UiText.Get("删除此版本") };
                AutomationProperties.SetName(remove, UiText.Get("删除此版本"));
                remove.Click += (_, _) => TryAction(() =>
                {
                    var token = store.FocusChange(book.Id, language, [new(p, FocusAction.Delete, id)]);
                    OfferUndo(token, undo, "已删除", new() { [p.Id] = p }, Draw);
                    UpdateSnapshot(p, token.After.Single()); Draw();
                });
                var restore = new Button { Content = UiText.Get("恢复"), Style = (Style)FindResource("Primary") };
                restore.Click += (_, _) => { if (CommitEdits([new(p, FocusAction.Restore, id)])) Window.GetWindow(grid)?.Close(); };
                foreach (var btn in new[] { remove, restore }) { DockPanel.SetDock(btn, Dock.Right); bar.Children.Add(btn); }
                bar.Children.Add(Note($"{item.SavedAt.ToLocalTime():g} · {OriginLabel(item.Origin)}"));
                entries.Children.Add(bar);
                var text = ComparisonText(p.DisplayDraft(item));
                text.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                text.Margin = new Thickness(0, 0, 0, 18);
                entries.Children.Add(text);
            }
            scroll.ScrollToVerticalOffset(offset);
        }
        Draw();
        Ask(UiText.Format("第 {0} 段 · 历史译文", number), grid, "关闭", canCancel: false, wide: true);
    }
}
