using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private sealed record ReaderPreferences(int Size = 21, int Layout = 0, bool Night = false, bool Single = false, bool Paged = false, bool Spread = false);
    private ReaderPreferences readPrefs = new();
    private readonly DispatcherTimer readTick = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(20) };
    private readonly DispatcherTimer panelTimer = new() { Interval = TimeSpan.FromMilliseconds(240) };
    private bool configuring, paused;
    private int readChapter, readGeneration;
    private long holdUntil, lastTick;
    private double travel;
    private Point pressPoint;
    private List<PageLine> pages = [];
    private sealed class PageLine(MainWindow host, int index, BookParagraph p, bool first)
    {
        public BookParagraph Item => p;
        public int Chapter => index;
        public string Title => host.book!.Chapters[index].Title;
        public Visibility Header => VisibleIf(first);
        public double Size => host.readPrefs.Size;
        public double TitleSize => Size * 1.28;
        public double Height => Size * 1.95;
        private bool Pair => host.readPrefs.Layout == 0;
        public Visibility Dual => VisibleIf(Pair);
        private bool Wide => Pair && host.ActualWidth >= 760;
        public int Column => Wide ? 2 : 0;
        public int Row => Wide ? 0 : 1;
        public GridLength Gap => new(Wide ? host.ActualWidth * .05 : 0);
        public GridLength Second => Wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        public double Max => Size * (Wide ? 72 : 36);
        public Thickness Spacing => new(host.ActualWidth * .06, first ? host.ActualHeight * .10 : 0, host.ActualWidth * .06, Size * 1.25);
        public string Left => host.readPrefs.Layout == 1 && Right.Length > 0 ? Right : p.Text;
        public string Right => host.edition.TryGetValue(p.Id, out var s) ? p.DisplayDraft(s) : "";
    }

    private void StartReading()
    {
        keyboardPanel = false;
        holdUntil = 0;
        Workspace.IsEnabled = false; Workspace.Visibility = Visibility.Hidden;
        ReadLayer.Visibility = Visibility.Visible;
        readChapter = chapter == null ? 0 : chapterNumbers[chapter.Id] - 1;
        configuring = true;
        readPrefs = store.ReadSetting<ReaderPreferences>("focus-reader") ?? new();
        readPrefs = readPrefs with { Size = Math.Clamp(readPrefs.Size, 15, 34), Layout = Math.Clamp(readPrefs.Layout, 0, 2) };
        FlowMode.ItemsSource = new[] { "连续滚动", "逐章滚动", "自动滚动", "翻页模式" }.Select(UiText.Get);
        ReadingLayout.ItemsSource = new[] { "双语对照", "仅译文", "仅原文" }.Select(UiText.Get);
        ReadSpeed.ItemsSource = new[] { "慢", "中", "快" }.Select(UiText.Get);
        FlowMode.SelectedIndex = readPrefs.Paged ? 3 : readPrefs.Single ? 1 : 0;
        ReadingLayout.SelectedIndex = readPrefs.Layout;
        ReadSpeed.SelectedIndex = 1; AutoTools.Visibility = Visibility.Collapsed;
        TocBook.Text = book!.Title;
        ReadLinks.ItemsSource = book.Chapters.Select((c, i) => $"{i + 1:00}    {c.Title}").ToArray();
        ApplyNight();
        readTick.Tick += ScrollTick; panelTimer.Tick += PanelTimeout;
        configuring = false;
        RefreshPages(paragraph?.Id, 0);
        ReadingSurface.Focus();
    }
    private void StopReading()
    {
        readGeneration++;
        readTick.Stop(); panelTimer.Stop();
        readTick.Tick -= ScrollTick; panelTimer.Tick -= PanelTimeout;
        ReadLayer.Visibility = ReadingBar.Visibility = ReadToc.Visibility = Visibility.Collapsed;
        ClearPagination();
        Pages.ItemsSource = null; pages.Clear();
        Workspace.Width = Workspace.Height = double.NaN;
        Workspace.IsEnabled = true; Workspace.Visibility = Visibility.Visible;
        if (dirty.Count == 0 && !composing && displayedFilter != 0) RefreshFocus();
    }
    private void ApplyNight()
    {
        var night = readPrefs.Night;
        void ColorKey(string key, string day, string dark) => ReadLayer.Resources[key] = BrushOf(night ? dark : day);
        ColorKey("ReadPaper", "#FCFBF7", "#191B20"); ColorKey("Paper", "#FFFEF9", "#22252B");
        ColorKey("Ink", "#302E2B", "#DCDAD3"); ColorKey("Line", "#E7E2D9", "#393C44");
        ColorKey("Muted", "#716B64", "#ACAEB7"); ColorKey("Selection", "#F0ECE4", "#313440");
        ColorKey("ChoiceHover", "#EEEAE5", "#393C44"); ColorKey("Accent", "#6847A3", "#CBB7FC");
        NightButton.Content = night ? "\uE706" : "\uE708";
        NightButton.ToolTip = UiText.Get(night ? "切换浅色" : "切换深色");
        AutomationProperties.SetName(NightButton, (string)NightButton.ToolTip);
    }
    private void SaveReadPrefs() => TryAction(() => store.SaveSetting("focus-reader", readPrefs));
    private void NightClick(object sender, RoutedEventArgs e)
    {
        readPrefs = readPrefs with { Night = !readPrefs.Night }; ApplyNight(); SaveReadPrefs();
    }

    private void RefreshPages(string? id, double ratio)
    {
        if (book == null || immersive == null) return;
        ReadSize.Text = readPrefs.Size.ToString();
        ReadToc.Width = Math.Min(318, ActualWidth * .85);
        UpdateSpreadButton();
        var generation = ++readGeneration;
        Pages.Visibility = VisibleIf(!readPrefs.Paged);
        PagedView.Visibility = VisibleIf(readPrefs.Paged);
        if (readPrefs.Paged)
        {
            if (id != null && pages.FirstOrDefault(line => line.Item.Id == id) is { } anchor)
                readChapter = anchor.Chapter;
            Pages.ItemsSource = null;
            pages.Clear();
            MarkChapter(readChapter);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (generation == readGeneration && immersive != null) Paginate(id, ratio);
            });
            return;
        }
        ClearPagination();
        pages = book.Chapters.SelectMany((c, i) => readPrefs.Single && i != readChapter ?
            Enumerable.Empty<PageLine>() : c.Paragraphs.Select((p, j) => new PageLine(this, i, p, j == 0))).ToList();
        var line = pages.FirstOrDefault(x => x.Item.Id == id) ?? pages.FirstOrDefault(x => x.Chapter == readChapter);
        Pages.ItemsSource = pages;
        MarkChapter(readChapter);
        if (line == null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (generation != readGeneration || immersive == null) return;
            Pages.ScrollIntoView(line); Pages.UpdateLayout();
            if (Pages.ItemContainerGenerator.ContainerFromItem(line) is FrameworkElement element && ChildOfType<ScrollViewer>(Pages) is { } sc)
            {
                var top = element.TranslatePoint(new Point(), Pages).Y;
                sc.ScrollToVerticalOffset(Math.Max(0, sc.VerticalOffset + top + ratio * element.ActualHeight - (line.Header == Visibility.Visible && ratio == 0 ? 0 : 74)));
            }
        });
    }
    private (string? Id, double Ratio) PageAnchor()
    {
        if (PagedView.Visibility == Visibility.Visible) return PrintedAnchor();
        var panel = ChildOfType<VirtualizingStackPanel>(Pages);
        if (panel != null)
            foreach (var el in panel.Children.OfType<ListBoxItem>())
            {
                if (el.DataContext is not PageLine row) continue;
                var y = el.TranslatePoint(new Point(), Pages).Y;
                if (y + el.ActualHeight > 74) return (row.Item.Id, Math.Clamp((74 - y) / Math.Max(1, el.ActualHeight), 0, 1));
            }
        return (null, 0);
    }
    private void MarkChapter(int chapterIndex)
    {
        configuring = true;
        readChapter = chapterIndex; ReadLinks.SelectedIndex = chapterIndex;
        configuring = false;
    }
    private void PageScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (immersive == null || configuring || readPrefs.Paged || e.VerticalChange == 0 || readPrefs.Single) return;
        var panel = ChildOfType<VirtualizingStackPanel>(Pages);
        if (panel == null) return;
        foreach (var el in panel.Children.OfType<ListBoxItem>())
        {
            var y = el.TranslatePoint(new Point(), Pages).Y;
            if (y + el.ActualHeight <= Pages.ActualHeight * .28 || el.DataContext is not PageLine row) continue;
            if (readChapter != row.Chapter) MarkChapter(row.Chapter);
            break;
        }
    }
    private void ReaderSized(object sender, SizeChangedEventArgs e)
    {
        if (immersive == null || switchingImmersive || !ReadLayer.IsVisible || !readPrefs.Paged && pages.Count == 0) return;
        if (e.PreviousSize.Width == 0) return;
        var pos = PageAnchor(); RefreshPages(pos.Id, pos.Ratio);
    }
    private void FlowMenuClosed(object sender, EventArgs e)
    {
        if (!keyboardPanel && immersive != null) ReadingSurface.Focus();
    }

    private void ReadSettingsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (immersive == null || configuring) return;
        var pos = PageAnchor();
        readPrefs = readPrefs with { Paged = FlowMode.SelectedIndex == 3, Single = FlowMode.SelectedIndex == 1, Layout = ReadingLayout.SelectedIndex };
        if (sender == FlowMode)
        {
            readTick.Stop();
            AutoTools.Visibility = VisibleIf(FlowMode.SelectedIndex == 2);
            if (FlowMode.SelectedIndex == 2)
            {
                travel = 0; PauseAuto(false);
            }
        }
        SaveReadPrefs(); RefreshPages(pos.Id, pos.Ratio);
    }
    private void ReadFont(object sender, RoutedEventArgs e)
    {
        var pos = PageAnchor();
        readPrefs = readPrefs with { Size = Math.Clamp(readPrefs.Size + int.Parse((string)((Button)sender).Tag), 15, 34) };
        SaveReadPrefs(); RefreshPages(pos.Id, pos.Ratio);
    }
    private void PauseReadClick(object sender, RoutedEventArgs e) => PauseAuto(!paused);
    private void PauseAuto(bool value)
    {
        paused = value; PauseRead.Content = UiText.Get(value ? "继续" : "暂停");
        if (value) readTick.Stop();
        else if (FlowMode.SelectedIndex == 2) { lastTick = Environment.TickCount64; readTick.Start(); }
    }
    private void ScrollTick(object? sender, EventArgs e)
    {
        var now = Environment.TickCount64;
        var dt = Math.Min(60, now - lastTick); lastTick = now;
        if (paused || now < holdUntil || !IsActive || ReadingBar.IsVisible || ReadToc.IsVisible ||
            Mouse.LeftButton == MouseButtonState.Pressed || Keyboard.FocusedElement is TextBox { SelectionLength: > 0 }) return;
        if (ChildOfType<ScrollViewer>(Pages) is not { } sc) return;
        if (sc.ScrollableHeight - sc.VerticalOffset < .5) { PauseAuto(true); return; }
        travel += dt * (ReadSpeed.SelectedIndex switch { 0 => 14, 2 => 46, _ => 28 }) / 1000d;
        if (travel >= 1) { sc.ScrollToVerticalOffset(sc.VerticalOffset + Math.Floor(travel)); travel %= 1; }
    }

    private void ShowPanel(Border? which, bool focus = false)
    {
        panelTimer.Stop();
        if (which != null && which.IsVisible && !focus) return;
        if (ReadingBar.IsKeyboardFocusWithin || ReadToc.IsKeyboardFocusWithin) ReadingSurface.Focus();
        ReadingBar.Visibility = VisibleIf(which == ReadingBar);
        ReadToc.Visibility = VisibleIf(which == ReadToc);
        if (which == ReadToc && ReadLinks.SelectedItem != null) ReadLinks.ScrollIntoView(ReadLinks.SelectedItem);
        if (which != null && SystemParameters.ClientAreaAnimation)
        {
            var shift = new TranslateTransform(); which.RenderTransform = shift;
            shift.BeginAnimation(which == ReadingBar ? TranslateTransform.YProperty : TranslateTransform.XProperty,
                new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(160)));
        }
        if (!focus) return;
        if (which == ReadToc) ReadLinks.Focus(); else OpenToc.Focus();
    }
    private bool HasMenu => FlowMode.IsDropDownOpen || ReadingLayout.IsDropDownOpen || ReadSpeed.IsDropDownOpen;
    private void PanelTimeout(object? sender, EventArgs e)
    {
        if (HasMenu || Keyboard.Modifiers != ModifierKeys.None || Mouse.LeftButton == MouseButtonState.Pressed ||
            ReadingBar.IsMouseOver || ReadToc.IsMouseOver || keyboardPanel && (ReadingBar.IsKeyboardFocusWithin || ReadToc.IsKeyboardFocusWithin)) return;
        ShowPanel(null);
    }
    private bool keyboardPanel;
    private void ReaderPointer(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed || HasMenu || e.StylusDevice != null) return;
        var pos = e.GetPosition(ReadLayer);
        if (ReadToc.IsVisible && pos.X <= ReadToc.ActualWidth + 6 || ReadingBar.IsVisible && pos.Y <= ReadingBar.ActualHeight + 6)
        { panelTimer.Stop(); return; }
        if (keyboardPanel && (ReadingBar.IsKeyboardFocusWithin || ReadToc.IsKeyboardFocusWithin)) return;
        if (pos.Y <= 12) ShowPanel(ReadingBar);
        else if (pos.X <= 12) ShowPanel(ReadToc);
        else if ((ReadToc.IsVisible || ReadingBar.IsVisible) && !panelTimer.IsEnabled)
        { panelTimer.Interval = TimeSpan.FromMilliseconds(240); panelTimer.Start(); }
    }
    private void ReaderWheel(object sender, MouseWheelEventArgs e)
    {
        holdUntil = Environment.TickCount64 + 1600;
        if (PagedView.IsMouseOver && readPrefs.Paged)
        {
            e.Handled = true;
            if (Environment.TickCount64 >= wheelReady)
            {
                wheelReady = Environment.TickCount64 + 210;
                ShowPanel(null);
                TurnPage(e.Delta < 0 ? 1 : -1);
            }
            return;
        }
        if (!Pages.IsMouseOver) return;
        ShowPanel(null); ScrollPage(Pages, e);
    }
    private void ReadDown(object sender, MouseButtonEventArgs e) { pressPoint = e.GetPosition(ReadLayer); keyboardPanel = false; }
    private void ReadUp(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(ReadLayer);
        if ((pos - pressPoint).Length > 4 || e.ClickCount > 1 || Keyboard.FocusedElement is TextBox { SelectionLength: > 0 }) return;
        if (ReadToc.IsVisible || ReadingBar.IsVisible) { ShowPanel(null); return; }
        if (pos.X < 44) ShowPanel(ReadToc);
        else if (readPrefs.Paged && pos.X < ReadLayer.ActualWidth * .24) TurnPage(-1);
        else if (readPrefs.Paged && pos.X > ReadLayer.ActualWidth * .76) TurnPage(1);
        else { ShowPanel(ReadingBar); panelTimer.Interval = TimeSpan.FromSeconds(3.5); panelTimer.Start(); }
    }
    private void ReaderTocClick(object sender, RoutedEventArgs e) => ShowPanel(ReadToc);
    private void TocUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element && ItemsControl.ContainerFromElement(ReadLinks, element) is ListBoxItem item)
            GoRead(ReadLinks.ItemContainerGenerator.IndexFromContainer(item));
    }
    private void TocKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; GoRead(ReadLinks.SelectedIndex); }
    }
    private void GoRead(int index)
    {
        if (book == null || index < 0 || index >= book.Chapters.Count) return;
        readChapter = index;
        ShowPanel(null); RefreshPages(null, 0); ReadingSurface.Focus(); holdUntil = Environment.TickCount64 + 700;
    }
    private bool ReaderKey(KeyEventArgs e)
    {
        if (HasMenu) return false;
        switch (e.Key)
        {
            case Key.Escape: LeaveImmersive(); return true;
            case Key.Tab:
                keyboardPanel = true;
                if (!ReadingBar.IsVisible && !ReadToc.IsVisible) { ShowPanel(ReadingBar, true); return true; }
                return false;
            case Key.C when Keyboard.Modifiers == ModifierKeys.None: keyboardPanel = true; ShowPanel(ReadToc, true); return true;
            case Key.B when Keyboard.Modifiers == ModifierKeys.Control: ShowPanel(ReadToc.IsVisible ? null : ReadToc); return true;
        }
        if (ReadingBar.IsKeyboardFocusWithin || ReadToc.IsKeyboardFocusWithin || Keyboard.Modifiers != ModifierKeys.None) return false;
        switch (e.Key)
        {
            case Key.Left or Key.PageUp or Key.Up when readPrefs.Paged: TurnPage(-1); return true;
            case Key.Right or Key.PageDown or Key.Down or Key.Space when readPrefs.Paged: TurnPage(1); return true;
            case Key.Left: GoRead(readChapter - 1); return true;
            case Key.Right: GoRead(readChapter + 1); return true;
            case Key.Space when FlowMode.SelectedIndex == 2: PauseAuto(!paused); return true;
        }
        return false;
    }
}
