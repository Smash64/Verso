using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void FocusDesktop(string root, string data)
    {
        var file = Path.Combine(root, "letters.epub");
        WriteSpeedBook(file, "letters", 12, 8, false);
        string[] headings = ["The last crossing", "Letters from the shore", "The old bridge", "A map of the river", "Postcards", "Across the marsh", "Low water", "Before the rain", "In the orchard", "An answer", "The night ferry", "Home"];
        string[] english = [
            "At dusk the last ferry drew away from the steps. The river was so still that, for a moment, the houses on the opposite bank seemed to be moving instead.",
            "I had brought your letter with me. Its blue envelope had faded at the edges, and there was a little sand in the fold.",
            "“Will you be coming back tonight?” the boatman asked.",
            "I told him I did not know. Beyond the mill the first lamps were coming on, one after another, marking out the bend of a road I had almost forgotten.",
            "In the small hours the wind changed. Through the open window came the scent of wet grass and the slow, uneven sound of the bell across the water.",
            "There was a pencilled note in the margin of the map.",
            "I read it again in the morning light, while the harbour was still quiet.",
            "São Luís, café &amp; marché — 1928."];
        string[] chinese = [
            "黄昏时分，末班渡船驶离了石阶。河面平静得出奇，有那么一刻，倒像是对岸的房子在缓缓移动。",
            "我随身带着你的信。蓝信封的边缘已经褪色，折缝里还藏着几粒沙。",
            "“今晚还回来吗？”船夫问。",
            "我说我也不知道。磨坊那边，灯一盏接一盏地亮了起来，勾勒出一条我几乎已经忘却的路的弧线。",
            "后半夜，风转了向。敞开的窗外飘来湿漉漉的青草气息，隔水传来缓慢而断续的钟声。",
            "地图的边缘有一行铅笔字。","清晨，港口还静悄悄的，我借着晨光又读了一遍。","圣路易斯，咖啡馆与集市，1928 年。"];
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            for (int i = 0; i < headings.Length; i++)
            {
                var name = $"c{i + 1}.xhtml";
                archive.GetEntry(name)!.Delete();
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write($"<html xmlns='http://www.w3.org/1999/xhtml'><head><title>{headings[i]}</title></head><body>" +
                    string.Concat(english.Select(s => $"<p>{s}</p>")) + "</body></html>");
            }
        }
        var output = Path.GetFullPath(Path.Combine("artifacts", "Focus-checks"));
        Directory.CreateDirectory(output);
        var store = new LocalStore(data);
        var book = store.ImportBook(file);
        var first = book.Chapters[0].Paragraphs;
        const string lang = "zh-Hans";
        foreach (var ch in book.Chapters)
            for (int i = 0; i < (ch == book.Chapters[0] ? 6 : 8); i++)
            {
                var p = ch.Paragraphs[i];
                if (ch == book.Chapters[0] && i == 0)
                    foreach (var text in new[] { "天色暗了下来。", string.Concat(Enumerable.Repeat(chinese[0] + chinese[1] + chinese[3], 12)) })
                        store.SaveParagraph(book.Id, lang, new(p.Id, [text], false, "manual", DateTimeOffset.Now));
                store.SaveParagraph(book.Id, lang, new(p.Id, [ch == book.Chapters[0] && i == 5 ? p.Text : chinese[i]], i == 1, "machine:fixture", DateTimeOffset.Now));
            }
        store.SaveSetting("preferences", new { SelectedService = "siwc", Profiles = new { siwc = new { Model = "gpt-6.2-astra", Endpoint = "", Executable = "" } } });
        var w = new MainWindow { Width = 1366, Height = 768 };
        w.Show();
        void Run(string method, params object[] values) { Call(typeof(MainWindow), w, method, values); Pump(); }
        void Click(Button button) { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump(); }
        void Press(string name) => Click(Get<Button>(w, name));
        void Modal(Action<Window> action, Action show)
        {
            bool seen = false;
            var tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
            tick.Tick += (_, _) =>
            {
                var modal = Application.Current.Windows.OfType<Window>().FirstOrDefault(x => x.Owner == w && x.IsVisible);
                if (modal == null) return;
                tick.Stop(); seen = true; modal.UpdateLayout(); action(modal);
                if (modal.IsVisible) modal.Close();
            };
            try { tick.Start(); show(); } finally { tick.Stop(); }
            Pump(); Require(seen, "expected confirmation or comparison");
        }
        void Shot(string name) => Screenshot(w, Path.Combine(output, name + ".png"));
        var paper = Get<ListBox>(w, "PaperRows");
        var nav = Get<ListBox>(w, "DirectoryRows");
        var filter = Get<ComboBox>(w, "Filters");
        var undo = Get<StackPanel>(w, "UndoNotices");
        FocusSnapshot State(int i) => store.FocusRead(book.Id, lang, first[i].Id);
        void CheckCounts()
        {
            var facts = first.Select((p, i) =>
            {
                var snapshot = State(i);
                return FocusFacts.Get(p, snapshot.Current, snapshot.Note, book.SourceLanguage, lang);
            }).ToArray();
            var buttons = Get<StackPanel>(w, "Counters").Children.OfType<Button>().ToArray();
            Require(buttons.Length == 5 && buttons.Select((b, i) =>
                b.Content.ToString()!.EndsWith(" " + facts.Count(f => f.Matches(i)))).All(ok => ok),
                "incremental counters diverged from committed data");
        }
        void Open() => Run("OpenDocument", book, lang);
        void Choose(int index, bool shift = false) => Run("ChooseEntry", nav.Items[index], shift);
        void Refresh() => Run("RefreshAfterJob", book, lang);
        void Candidate(int i)
        {
            store.FocusResults(book.Id, lang, [new(first[i], new(first[i].Id, "黄昏，最后一班渡船离开石阶。河水静得出奇，一时间，竟像是对岸的屋舍在缓缓移去。", true, true), null, null, true)]);
            Refresh();
        }
        Open();
        Require(paper.Items.Count == 8 && nav.Items.Count == 12, "mixed chapter and sidebar");
        Require(Get<StackPanel>(w,"GlobalTabs").IsVisible && Get<Button>(w,"ModelChip").IsVisible &&
            Get<ComboBox>(w,"Languages").IsVisible, "workbench navigation and inline choices");
        Require(WorkText(w, true).FontSize == WorkText(w).FontSize, "paired font sizes");
        Press("ModelChip");
        var effort = Get<Slider>(w,"EffortChoice");
        Require(effort.IsEnabled && effort.Maximum == 4, "model effort choices");
        var auto = Get<ComboBox>(w,"EffortMode");
        Require(effort.Value == 0 && auto.SelectedIndex == 0 && auto.IsVisible, "adaptive quality by default");
        WaitForTask(Task.Delay(200)); Pump();
        var automatic = Get<Popup>(w,"ModelPanel").Child;
        CaptureElement(automatic, automatic.RenderSize, Path.Combine(output,"automatic.png"));
        auto.SelectedIndex = 1;
        Require(store.ReadSetting<string>("effort:siwc:gpt-6.2-astra") == "auto-balanced", "balanced policy persisted");
        effort.Value = 2; Pump();
        Require(store.ReadSetting<string>("effort:siwc:gpt-6.2-astra") == "medium", "effort persisted");
        var card = Get<Popup>(w,"ModelPanel").Child;
        WaitForTask(Task.Delay(200)); Pump();
        CaptureElement(card, card.RenderSize, Path.Combine(output,"effort.png"));
        Get<Popup>(w,"ModelPanel").IsOpen = false; Pump();
        Shot("workbench");
        var sizeBefore = WorkText(w).FontSize;
        Click(FindButton(w, "A＋"));
        Require(WorkText(w).FontSize > sizeBefore && WorkText(w).FontSize == WorkText(w,true).FontSize, "zoom both columns");
        Click(FindButton(w, "A−"));
        var headers = Get<Grid>(w, "ColumnHeaders");
        var width = WorkText(w, true).ActualWidth;
        var grip = Get<GridSplitter>(w, "PaperDivider");
        Require(grip.ActualHeight >= paper.ActualHeight, "full-height splitter");
        var ornament = (FrameworkElement)grip.Template.FindName("Grip", grip);
        Run("PositionGrip", grip.ActualHeight * .44);
        Run("FadeGrip", true);
        WaitForTask(Task.Delay(220)); Pump();
        Require(ornament.Opacity > .95 && ornament.ActualHeight < 80, "short hover grip");
        Shot("divider");
        Run("FadeGrip", false);
        WaitForTask(Task.Delay(250)); Pump();
        Require(ornament.Opacity < .05, "divider fades away");
        grip.RaiseEvent(new DragStartedEventArgs(0,0){RoutedEvent=Thumb.DragStartedEvent});
        grip.RaiseEvent(new DragDeltaEventArgs(90,0){RoutedEvent=Thumb.DragDeltaEvent});
        Pump();
        grip.RaiseEvent(new DragCompletedEventArgs(90,0,false){RoutedEvent=Thumb.DragCompletedEvent});
        Require(WorkText(w, true).ActualWidth > width + 50, "live column adjustment");
        headers.ColumnDefinitions[0].Width = new GridLength(44, GridUnitType.Star);
        headers.ColumnDefinitions[1].Width = new GridLength(56, GridUnitType.Star); Pump();
        var originalTitle = Get<TextBlock>(w, "BookHeading").Text;
        Get<TextBlock>(w, "BookHeading").Text = string.Concat(Enumerable.Repeat(originalTitle + "   ", 16));
        foreach (var (px, py) in new[] { (1366, 768), (1920, 1080) })
            foreach (double scale in new[] { 1.25, 1.5 })
            {
                w.Width = px / scale; w.Height = py / scale; Pump();
                var space = Get<Grid>(w, "Workspace");
                var size = new Size(px / scale, py / scale);
                space.Measure(size); space.Arrange(new Rect(size)); space.UpdateLayout();
                foreach (var key in new[] { "TranslateSelectionButton", "KeepButton", "ReadOpen", "ExportButton", "Next" })
                {
                    var ctl = Get<Button>(w, key);
                    var pt = ctl.TranslatePoint(new Point(), space);
                    Require(ctl.IsVisible && pt.X >= 0 && pt.X + ctl.ActualWidth <= size.Width + 1 && pt.Y + ctl.ActualHeight <= size.Height, "controls fit " + key);
                }
                var raster = new System.Windows.Media.Imaging.RenderTargetBitmap(px, py, 96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
                raster.Render(space);
                Console.WriteLine($"{px}x{py}, scale {scale}, layout and render passed");
            }
        w.Width = 1366; w.Height = 768; Get<TextBlock>(w, "BookHeading").Text = originalTitle; Pump();
        var check = WorkText(w);
        check.Text = "不能保存的字符\u0001";
        Require(!(bool)Call(typeof(MainWindow), w, "SaveBeforeMoving")! && check.Text.StartsWith("不能保存") && State(0).Current!.Text == chinese[0], "save failure preserves buffer");
        check.Text = chinese[0];
        Press("RetrySave");
        Require(Get<Button>(w, "RetrySave").Visibility == Visibility.Collapsed && State(0).Current!.Text == chinese[0], "retry after repair");
        var editor = Descendants<TextBox>(paper).First(t => !t.IsReadOnly);
        editor.Focus();
        var ime = new TextComposition(InputManager.Current, editor, "");
        editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, ime) { RoutedEvent = TextCompositionManager.PreviewTextInputStartEvent });
        editor.Text = "拼音组合中";
        Press("ParagraphSwitch");
        Require(paper.Items.Count == 8 && State(0).Current!.Text == chinese[0] && editor.Text == "拼音组合中", "IME does not navigate or flush preedit");
        editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, ime) { RoutedEvent = TextCompositionManager.TextInputEvent, Handled = true });
        editor.Text = "暮色渐合，最后一班渡船缓缓驶离石阶。河面平静极了，恍惚间，仿佛移动的是对岸的房屋。"; Pump();
        WaitForTask(Task.Delay(950)); Pump();
        Require(State(0).Current!.Text == editor.Text, "automatic debounce persisted before switching");
        CheckCounts();
        Press("ParagraphSwitch");
        Require(paper.Items.Count == 1 && nav.Items.Count == 8 && State(0).Current!.Text == "暮色渐合，最后一班渡船缓缓驶离石阶。河面平静极了，恍惚间，仿佛移动的是对岸的房屋。", "01 edit switch");
        Press("Next"); Press("ChapterSwitch");
        Require(Get<TextBlock>(w, "ScopeLabel").Text.Contains("1"), "01 back");
        var multiWidth = Get<Button>(w, "Multi").ActualWidth;
        Press("DirectoryView"); Press("Multi");
        Require(Get<TextBlock>(w,"MultiBack").IsVisible && Near(Get<Button>(w,"Multi").ActualWidth, multiWidth) &&
            Descendants<Button>(Get<WrapPanel>(w,"MultiTools")).Count() == 2, "inline back button with select all and clear");
        Require(!Get<Button>(w, "KeepButton").IsEnabled, "empty multiple");
        Choose(1); Choose(3, true);
        Require(((BookParagraph[])Call(typeof(MainWindow), w, "Targets", new object[] { null! })!).Length == 24, "03 shift range");
        Shot("selection");
        Press("DirectoryView");
        Get<TextBox>(w, "NavSearch").Text = "02";
        Require(nav.Items.Count == 1, "search");
        Modal(m => { Require(Descendants<TextBlock>(m).Any(x => x.Text.Contains("24")), "hidden summary"); }, () => Press("KeepButton"));
        Press("Multi");
        Get<TextBox>(w, "NavSearch").Clear();
        Press("ParagraphSwitch"); Press("Multi"); Choose(1); Choose(3);
        Modal(m => Click(FindButton(m, "保留原文")), () => Press("KeepButton"));
        Require(State(1).Current!.Origin == "keep-source" && State(3).Current!.Origin == "keep-source" && State(2).Current!.Origin != "keep-source", "07 only 2,4");
        CheckCounts();
        Click(undo.Children.OfType<Button>().Last());
        Require(State(1).Current!.Reviewed && State(3).Current!.Origin != "keep-source", "07 undo");
        CheckCounts();
        Press("Multi"); Choose(0);
        Candidate(0);
        Modal(m => m.Close(), () => Press("TranslateSelectionButton"));
        Require(State(0).Note.Candidate != null && State(0).Current!.Text == "暮色渐合，最后一班渡船缓缓驶离石阶。河面平静极了，恍惚间，仿佛移动的是对岸的房屋。", "04 cancel");
        Modal(m => Click(FindButton(m, "放弃候选")), () => Press("TranslateSelectionButton"));
        Require(State(0).Note.Candidate == null && State(0).Current!.Text == "暮色渐合，最后一班渡船缓缓驶离石阶。河面平静极了，恍惚间，仿佛移动的是对岸的房屋。", "08 discard");
        CheckCounts();
        Candidate(0);
        Modal(m => Click(FindButton(m, "采用候选")), () => Press("TranslateSelectionButton"));
        Require(State(0).Current!.Text == "黄昏，最后一班渡船离开石阶。河水静得出奇，一时间，竟像是对岸的屋舍在缓缓移去。", "08 adopt");
        CheckCounts();
        Modal(m =>
        {
            Screenshot(m, Path.Combine(output, "history.png"));
            var n = State(0).History.Count;
            Click(Descendants<Button>(m).First(x => Equals(x.ToolTip, "删除此版本")));
            Require(State(0).History.Count == n - 1, "10 delete");
            Click(Descendants<Button>(m).First(x => x.Content?.ToString()?.Contains("撤销") == true));
            Require(State(0).History.Count == n, "10 undo");
            Click(FindButton(m, "恢复"));
        }, () => Run("ShowHistory", first[0], 1));
        Require(State(0).Current!.Text == "暮色渐合，最后一班渡船缓缓驶离石阶。河面平静极了，恍惚间，仿佛移动的是对岸的房屋。", "04 restore");
        Modal(m => Click(FindButton(m, "完成审校")), () => Run("Review", first[0], false));
        Require(State(0).Current!.Reviewed && State(0).History.Count == 0, "10 review");
        Click(undo.Children.OfType<Button>().Last()); Require(State(0).History.Count > 0, "10 undo review");
        CheckCounts();
        Press("ChapterSwitch"); filter.SelectedIndex = 2; Pump();
        Require(paper.Items.Count == 1, "echo");
        Modal(m => Require(Descendants<TextBlock>(m).Any(x => x.Text.Contains("7 段")), "hidden count"), () => Press("KeepButton"));
        Require(State(5).Current!.Origin != "keep-source", "cancel");
        Press("ParagraphSwitch");
        Modal(m => Click(FindButton(m, "保留原文")), () => Press("KeepButton"));
        Require(paper.Items.Count == 0 && !Get<Button>(w, "KeepButton").IsEnabled, "11 echo resolved");
        Press("ChapterSwitch");
        Modal(m =>
        {
            var groups = Descendants<CheckBox>(m).ToArray();
            Require(groups.Length == 4 && groups[0].IsChecked == true && groups.Skip(1).All(x => x.IsChecked == false), "05 protection");
            foreach (var cb in groups) cb.IsChecked = false;
            groups[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(!Descendants<Button>(m).Single(x => x.IsDefault).IsEnabled, "05 zero");
        }, () => Press("TranslateSelectionButton"));
        filter.SelectedIndex = 1; Pump(); Choose(1); Press("ParagraphSwitch"); Press("DirectoryView");
        Get<TextBox>(w, "NavSearch").Text = "absent";
        Require(nav.Items.Count == 0 && paper.Items.Count == 0 && Get<TextBlock>(w, "NavEmpty").IsVisible, "09 empty results");
        Press("ResetFilter"); Press("ChapterSwitch"); Choose(0);
        Get<ComboBox>(w, "Languages").SelectedValue = "fr"; Pump();
        Require(Descendants<TextBox>(paper).All(x => x.IsReadOnly || x.Text.Length == 0), "language isolated");
        Get<ComboBox>(w, "Languages").SelectedValue = lang; Pump();
        w.Width = 720; w.Height = 650; Pump();
        var firstEditor = WorkText(w);
        var tools = Descendants<WrapPanel>(paper).Where(x => x.Name == "LineTools").ToList();
        var one = tools.First();
        var height = firstEditor.ActualHeight;
        var originalBox = WorkText(w, true);
        originalBox.Focus(); Pump();
        Require(tools.All(bar => bar.IsMouseOver || bar.IsHitTestVisible == false), "original focus hides actions");
        one.Children.OfType<Button>().First().Focus(); Pump();
        Require(one.IsHitTestVisible && firstEditor.ActualHeight == height, "keyboard exposes only the focused toolbar without reflow");
        firstEditor.Focus(); Pump();
        WaitForTask(Task.Delay(160)); Pump(); Shot("narrow");
        w.Width = 1366; w.Height = 768; Pump();
        Press("ReadOpen"); Pump(); WaitForTask(Task.Delay(260)); Pump();
        var pages = Get<ListBox>(w, "Pages");
        Require(pages.IsVisible && !paper.IsVisible && pages.Items.Count == 96 && Descendants<TextBox>(pages).All(x => x.IsReadOnly), "reader isolation");
        Shot("light");
        var flow = Get<ComboBox>(w,"FlowMode");
        flow.SelectedIndex = 3; Pump();
        var viewer = Get<FlowDocumentPageViewer>(w,"PagedView");
        Run("GoRead", 1);
        WaitForTask(Task.Delay(200)); Pump();
        Shot("single");
        Require(viewer.IsVisible && !pages.IsVisible && viewer.MasterPageNumber == 1, "paginated reader");
        Run("TurnPage", 1);
        Require(viewer.MasterPageNumber == 2, "turn forward");
        Run("TurnPage", -1);
        Press("SpreadButton");
        WaitForTask(Task.Delay(200)); Pump();
        Shot("spread");
        Press("NightButton");
        Run("ShowPanel", Get<Border>(w, "ReadingBar"), false);
        WaitForTask(Task.Delay(240)); Pump(); Shot("spread-controls");
        Press("NightButton");
        Run("TurnPage", -1);
        Require(Get<ListBox>(w,"ReadLinks").SelectedIndex == 0, "previous chapter");
        Run("TurnPage", 1);
        Require(Get<ListBox>(w,"ReadLinks").SelectedIndex == 1, "next chapter");
        Press("SpreadButton");
        flow.SelectedIndex = 0; Pump();
        Run("GoRead", 0);
        Press("NightButton"); Shot("night");
        Run("GoRead", 3);
        var larger = Descendants<Button>(Get<Border>(w, "ReadingBar")).First(b => b.Tag is "1");
        Click(larger);
        Require(Get<TextBlock>(w, "ReadSize").Text == "22" && Get<ListBox>(w, "ReadLinks").SelectedIndex == 3, "larger text keeps chapter");
        Get<ComboBox>(w, "FlowMode").SelectedIndex = 1; Pump();
        Require(pages.Items.Count == 8, "chapter mode");
        Get<ComboBox>(w, "ReadingLayout").SelectedIndex = 1; Pump();
        Get<ComboBox>(w, "FlowMode").SelectedIndex = 2; Pump();
        Require(Get<StackPanel>(w, "AutoTools").IsVisible == false, "auto hidden");
        var timer = (DispatcherTimer)typeof(MainWindow).GetField("readTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(w)!;
        var sc = Descendants<ScrollViewer>(pages).First();
        w.Activate();
        WaitForTask(Task.Delay(810)); Pump();
        var at = sc.VerticalOffset;
        Get<ComboBox>(w, "ReadSpeed").SelectedIndex = 2;
        WaitForTask(Task.Delay(450)); Pump();
        Require(timer.IsEnabled && sc.VerticalOffset > at, "auto scroll advances");
        Press("PauseRead"); at = sc.VerticalOffset;
        WaitForTask(Task.Delay(120)); Pump();
        Require(!timer.IsEnabled && sc.VerticalOffset == at, "pause");
        Press("PauseRead");
        sc.ScrollToEnd(); Pump(); WaitForTask(Task.Delay(250)); Pump();
        Require(!timer.IsEnabled, "auto stops at end");
        Run("GoRead", 3); Press("PauseRead");
        Run("ShowPanel", Get<Border>(w, "ReadingBar"), false);
        WaitForTask(Task.Delay(200)); Pump(); Shot("reader-controls");
        Run("ShowPanel", Get<Border>(w, "ReadToc"), false);
        Require(!Get<Border>(w, "ReadingBar").IsVisible && Get<Border>(w, "ReadToc").IsVisible, "exclusive overlays");
        Run("LeaveImmersive");
        Require(!timer.IsEnabled, "timer released");
        Require(paper.IsVisible && State(0).Current!.Text == "暮色渐合，最后一班渡船缓缓驶离石阶。河面平静极了，恍惚间，仿佛移动的是对岸的房屋。", "return");
        Run("EnterImmersive");
        Require(Get<ComboBox>(w, "FlowMode").SelectedIndex == 0 && Get<ComboBox>(w, "ReadingLayout").SelectedIndex == 1, "auto not persisted");
        Run("LeaveImmersive");
        w.Close();
        var reopened = new MainWindow();
        reopened.Show(); Pump();
        Call(typeof(MainWindow), reopened, "OpenDocument", book, lang);
        Call(typeof(MainWindow), reopened, "EnterImmersive"); Pump();
        Require(Get<Slider>(reopened,"EffortChoice").Value == 2, "effort restored");
        Require(Get<ComboBox>(reopened, "FlowMode").SelectedIndex == 0 && Get<ComboBox>(reopened, "ReadingLayout").SelectedIndex == 1 &&
            Get<TextBlock>(reopened, "ReadSize").Text == "22" && Get<Button>(reopened, "NightButton").ToolTip is "切换浅色", "reader preferences after restart");
        Call(typeof(MainWindow), reopened, "LeaveImmersive"); reopened.Close();
        Console.WriteLine("Focus WPF checks passed. Captures: " + output);
    }
}
