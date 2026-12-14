using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private readonly HashSet<FocusLine> dirty = [];
    private readonly HashSet<string> inFlight = [];
    private readonly DispatcherTimer saveDelay = new() { Interval = TimeSpan.FromMilliseconds(800) };
    private bool composing;
    private FocusLine? session;
    private Exception? saveError;

    private string LineStatus(BookParagraph p)
    {
        var s = edition.GetValueOrDefault(p.Id);
        var note = NoteFor(p.Id);
        if (inFlight.Contains(p.Id)) return "◷ " + UiText.Get("处理中");
        var label = note.Error != null ? "失败" : note.Candidate != null ? "有候选" : Facts(p).Missing ? "未翻译" :
            s?.Origin == "keep-source" ? "保留原文" : s?.Reviewed == true ? "已审校" :
            Facts(p).Echo ? "与原文相同" : s?.Origin == "manual" ? "已修改" : "已翻译";
        return (Facts(p).Issue != null ? "! " : s?.Reviewed == true ? "✓ " : "") + UiText.Get(label);
    }

    private sealed class FocusLine : INotifyPropertyChanged
    {
        private readonly MainWindow owner;
        public BookParagraph P { get; }
        public string Language { get; }
        public int Number { get; }
        public string IndexLabel => Number.ToString("00");
        public bool Narrow => owner.narrow;
        public bool Active => owner.paragraph == P;
        public bool Touched { get; set; }
        public bool Marked { get; set; }
        public bool Merged { get; set; }
        public FontWeight Weight => IsBookHeading(P) ? FontWeights.Bold : FontWeights.Normal;
        public double Size => owner.readingSize + (IsBookHeading(P) ? 3 : 0);
        public double TargetHeight => Size * 1.85;
        public string Source => Marked ? P.TranslationSource : P.Text;
        private SavedParagraph? Saved => owner.edition.GetValueOrDefault(P.Id);
        public string Status => owner.dirty.Contains(this) ? UiText.Get("有待保存的修改") : owner.LineStatus(P);
        public string Detail => UiText.Get(owner.Facts(P).Issue ?? Status);
        public Visibility Warning => VisibleIf(owner.Facts(P).Issue != null);
        public string ActionLabel => UiText.Get(owner.NoteFor(P.Id) switch
        {
            { Candidate: not null } => "对比候选", { Error: not null } => "重试",
            _ => Saved == null ? "翻译此段" : "重译此段"
        });
        public bool Available => !owner.inFlight.Contains(P.Id) && !owner.preparingJobs;
        public string ReviewLabel => UiText.Get(Saved?.Origin == "keep-source" ? "取消保留" : Saved?.Reviewed == true ? "取消审校" : "完成审校");
        public bool CanReview => !string.IsNullOrWhiteSpace(Text);
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Notify(string? key = null) => PropertyChanged?.Invoke(this, new(key));
        private string? text;
        public string Text
        {
            get => text ??= Saved is not { } s ? "" : Marked ? MarkedText(P.SafeRuns(s)) : P.DisplayDraft(s);
            set
            {
                if (value == Text) return;
                text = value;
                owner.dirty.Add(this);
                owner.DraftStatus.Text = UiText.Get("有待保存的修改");
                owner.DraftStatus.Visibility = Visibility.Visible;
                owner.saveDelay.Stop();
                if (!owner.composing) owner.saveDelay.Start();
                Notify(nameof(Status)); Notify(nameof(CanReview));
            }
        }
        public FocusLine(MainWindow window, BookParagraph p, int number)
        {
            owner = window; P = p; Number = number; Language = owner.language;
        }
        public void Reload()
        {
            if (owner.dirty.Contains(this) || owner.composing && Active) return;
            text = null;
            Notify();
        }
    }

    private void ActivateLine(FocusLine row)
    {
        if (paragraph == row.P || lines.GetValueOrDefault(row.P.Id) != row) return;
        if (!SaveBeforeMoving()) return;
        var old = paragraph;
        paragraph = row.P;
        if (old != null && lines.TryGetValue(old.Id, out var last)) { last.Touched = false; last.Notify(nameof(FocusLine.Active)); last.Notify(nameof(FocusLine.Touched)); }
        row.Notify(nameof(FocusLine.Active));
        RefreshNavigation(false); RememberPosition();
    }
    private void PairDown(object sender, MouseButtonEventArgs e)
    {
        var line = (FocusLine)((Border)sender).DataContext;
        ActivateLine(line);
        if (paragraph != line.P) e.Handled = true;
    }
    private void DestinationLeave(object sender, MouseEventArgs e)
    {
        if (((Border)sender).DataContext is FocusLine line && line.Touched)
        { line.Touched = false; line.Notify(nameof(FocusLine.Touched)); }
        if (Keyboard.FocusedElement is Button button && button.DataContext == ((Border)sender).DataContext &&
            InputManager.Current.MostRecentInputDevice is MouseDevice) PaperRows.Focus();
    }
    private void TouchLine(object sender, TouchEventArgs e)
    {
        var line = (FocusLine)((Border)sender).DataContext;
        ActivateLine(line); line.Touched = true; line.Notify(nameof(FocusLine.Touched));
    }
    private void EditorEnter(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (((TextBox)sender).DataContext is not FocusLine row) return;
        ActivateLine(row);
        if (row != session) { session = row; row.Merged = false; }
    }
    private void EditorLeave(object sender, KeyboardFocusChangedEventArgs e)
    {
        composing = false;
        session = null;
        if (!SaveBeforeMoving()) return;
        if (displayedFilter != 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (openDialogs == 0 && immersive == null && session == null && paragraph != null && !Facts(paragraph).Matches(displayedFilter))
                    RefreshFocus(true);
            });
    }

    private bool SaveBeforeMoving()
    {
        if (composing) return false;
        saveDelay.Stop();
        if (dirty.Count == 0) return true;
        if (book == null) return false;
        try
        {
            var edits = new List<FocusEdit>();
            foreach (var line in dirty)
            {
                var p = line.P;
                if (line.Language != language || lines.GetValueOrDefault(p.Id) != line) throw new InvalidOperationException("保存位置已变化。");
                string[]? runs = null;
                if (line.Marked && !string.IsNullOrWhiteSpace(line.Text))
                    runs = p.TryStructuredDraft(line.Text) ?? throw new InvalidOperationException("格式分隔标记已发生变化。请修正标记后再保存。");
                edits.Add(new(p, FocusAction.Edit, line.Text, line.Merged, runs));
            }
            var committed = store.FocusChange(book.Id, language, edits);
            foreach (var line in dirty) line.Merged = true;
            dirty.Clear();
            if (saveError != null && Status.Text == UiText.Get("保存失败")) Say("");
            saveError = null;
            RetrySave.Visibility = Visibility.Collapsed;
            DraftStatus.Text = UiText.Get("已保存");
            foreach (var (edit, state) in edits.Zip(committed.After)) UpdateSnapshot(edit.Item, state, false);
            DraftStatus.ToolTip = null;
            RefreshNavigation(false); UpdateCounters();
            return true;
        }
        catch (Exception ex)
        {
            saveError = ex;
            RetrySave.Visibility = DraftStatus.Visibility = Visibility.Visible;
            DraftStatus.Text = UiText.Get("保存失败");
            DraftStatus.ToolTip = ex.Message;
            Say("保存失败"); return false;
        }
    }

    private void UpdateSnapshot(BookParagraph p, FocusSnapshot s, bool reload = true)
    {
        previousEditionView = null;
        activeEdition = activeEdition with { Drafts = s.Current == null ? edition.Remove(p.Id) : edition.SetItem(p.Id, s.Current) };
        if (s.Note == EmptyNote) activeEdition.Notes.Remove(p.Id);
        else activeEdition.Notes[p.Id] = s.Note;
        var stats = activeEdition.ByParagraph[p.Id];
        stats.Count(Facts(p), -1);
        activeEdition.Facts[p.Id] = FocusFacts.Get(p, s.Current, s.Note, book!.SourceLanguage, language);
        stats.Count(Facts(p), 1);
        if (lines.TryGetValue(p.Id, out var line))
        {
            if (reload) { line.Merged = false; line.Reload(); }
            else foreach (var prop in new[] { "Status", "Detail", "Warning", "ActionLabel", "ReviewLabel", "Available" }) line.Notify(prop);
        }
    }
    private bool IsDisplayedEdition(BookDocument source, string target) => source.Id == book?.Id && language.Equals(target, StringComparison.OrdinalIgnoreCase);
    private void RefreshAfterJob(BookDocument source, string target)
    {
        previousEditionView = null;
        if (!IsDisplayedEdition(source, target)) return;
        activeEdition = ReadEditionView(book!, language, store.LatestTranslationRevision());
        foreach (var id in inFlight) if (activeEdition.ByParagraph.TryGetValue(id, out var stats)) stats.Running++;
        if (session == null && immersive == null && dirty.Count == 0) RefreshFocus();
        else
        {
            foreach (var line in lines.Values) if (line != session) line.Reload();
            RefreshNavigation(false); UpdateCounters();
        }
    }
    private void ApplyCommittedDrafts(BookDocument source, string target, IReadOnlyList<SavedParagraph> drafts)
    {
        previousEditionView = null;
        if (!IsDisplayedEdition(source, target)) return;
        var ids = drafts.ToDictionary(x => x.ParagraphId);
        foreach (var p in source.Chapters.SelectMany(c => c.Paragraphs))
            if (ids.TryGetValue(p.Id, out var d)) UpdateSnapshot(p, new(p.Id, d, [], NoteFor(p.Id)));
        RefreshNavigation(false); UpdateCounters();
    }
    private void RetrySaveClick(object sender, RoutedEventArgs e)
    {
        if (!SaveBeforeMoving() && saveError != null) ShowInfo("保存失败", saveError.Message);
    }
    private void StatusDetails(object sender, MouseButtonEventArgs e)
    {
        if (Status.Text.Length != 0) ShowInfo("详细信息", saveError?.Message ?? Status.Text);
    }
    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is ComboBox { IsDropDownOpen: true } || Languages.IsDropDownOpen || Filters.IsDropDownOpen || composing) return;
        if (HandleImmersiveKey(e)) { e.Handled = true; return; }
        if (immersive != null || !WorkbenchPage.IsVisible) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down)
        { e.Handled = true; MoveFocusItem(key == Key.Up ? -1 : 1); }
        else if (key == Key.Escape && multi) { e.Handled = true; ToggleMulti(this, e); }
        else if (Keyboard.Modifiers == ModifierKeys.Control && key == Key.S)
        { e.Handled = true; if (SaveBeforeMoving()) RefreshFocus(); }
        else if (Keyboard.Modifiers == ModifierKeys.Control && key == Key.Enter && paragraph != null && !e.IsRepeat)
        { e.Handled = true; Review(paragraph, true); }
        else if (key == Key.F && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && paragraph is { TextRuns.Count: > 1 }
            && lines.TryGetValue(paragraph.Id, out var row) && SaveBeforeMoving())
        { e.Handled = true; row.Marked = !row.Marked; row.Reload(); }
    }
    private static T? ChildOfType<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (ChildOfType<T>(child) is { } result) return result;
        }
        return null;
    }
    private void ScrollPage(object sender, MouseWheelEventArgs e)
    {
        if (ChildOfType<ScrollViewer>((ListBox)sender) is not { } scroll) return;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta * .8); e.Handled = true;
    }
    private void FontClick(object sender, RoutedEventArgs e)
    {
        if (!SaveBeforeMoving()) return;
        readingSize = Math.Clamp(readingSize + int.Parse((string)((Button)sender).Tag), 14, 28);
        foreach (var line in lines.Values) line.Notify();
        TryAction(() => store.SaveSetting("reading-size", readingSize));
    }
    private void BrandClick(object sender, MouseButtonEventArgs e) => LibraryTab.IsChecked = true;
}
