using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    [STAThread]
    public static void Main(string[] arguments)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Verso-Desktop-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        try
        {
            var data = Path.Combine(root, "data");
            Environment.SetEnvironmentVariable("VERSO_DATA_DIRECTORY", data);
            RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            var application = new App();
            application.InitializeComponent();
            application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (arguments.Contains("--focus"))
            {
                FocusDesktop(root,data);
                application.Shutdown();
                return;
            }
            if (arguments.Contains("--check-translation-queue"))
            {
                CheckChapterOptions(root);
                CheckTranslationQueue(root);
                application.Shutdown();
                return;
            }
            if (arguments.Contains("--measure-books"))
            {
                MeasureBooks(root, data, application);
                return;
            }
            if (arguments.Contains("--measure-workbench"))
            {
                MeasureWorkbench(root, data, application);
                return;
            }
            var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
            watchdog.Tick += (_, _) => throw new TimeoutException("Desktop check stalled at " +
                string.Join(", ", application.Windows.OfType<Window>().Where(item => item.IsVisible).Select(item => item.Title)));
            watchdog.Start();
            var source = Path.Combine(root, "Synthetic.epub");
            StorageChecks.MakeBook(source);
            var store = new LocalStore(data);
            var book = store.ImportBook(source);
            var block = book.Chapters[0].Paragraphs[1];
            store.SaveParagraph(book.Id, "zh-Hans", new SavedParagraph(block.Id, block.TextRuns, false, "machine:test", DateTimeOffset.UtcNow));

            var window = new MainWindow();
            window.Show();
            Pump();
            var work = SystemParameters.WorkArea;
            Require(window.Width > 0 && window.Height > 0 &&
                (SystemParameters.VirtualScreenWidth > work.Width ||
                 (Near(window.Width, Math.Max(window.MinWidth, work.Width * Math.Sqrt(.5))) &&
                  Near(window.Height, Math.Max(window.MinHeight, work.Height * Math.Sqrt(.5))))),
                "first window covers half of the usable desktop subject to minimum size");
            Require(Get<Grid>(window, "LibraryPage").IsVisible, "initial library page");
            Call(typeof(MainWindow), window, "OpenSelectedBook", window, new RoutedEventArgs());
            Pump();
            Require(Get<Grid>(window, "WorkbenchPage").IsVisible, "real library event opens workbench");
            var filter = Get<ComboBox>(window, "Filters");
            filter.IsDropDownOpen = true;
            Pump();
            Require(filter.Template.FindName("PART_Popup", filter) is Popup { IsOpen: true },
                "rounded selection dropdown opens");
            filter.IsDropDownOpen = false;
            filter.SelectedIndex = 2;
            Require(filter.Items.Count == 5 && WorkText(window).Text == block.Text, "saved echo is visible before correction");
            WorkText(window).Text = "前天，我来到了这座城。";
            Call(typeof(MainWindow), window, "SaveBeforeMoving");
            Require(store.ReadEdition(book.Id,"zh-Hans")[block.Id].Text == "前天，我来到了这座城。", "inline correction persists");
            window.Width = 850;
            window.Height = 606;
            Pump();
            Call(typeof(MainWindow), window, "EnableTray");
            window.WindowState = WindowState.Minimized;
            Pump();
            Require(window.IsVisible && window.ShowInTaskbar && window.WindowState == WindowState.Minimized,
                "native minimize keeps the taskbar window and does not hide it to the tray");
            typeof(MainWindow).GetMethod("RestoreFromTray", BindingFlags.Instance | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null)!.Invoke(window, null);
            Pump();
            Require(window.IsVisible && window.WindowState == WindowState.Normal && Near(window.ActualWidth, 850),
                "tray restore preserves the normal window");
            window.Close();
            Pump();
            Require(!window.IsVisible && application.Windows.OfType<MainWindow>().Contains(window),
                "close button hides to tray without closing the window");
            typeof(MainWindow).GetMethod("RestoreFromTray", BindingFlags.Instance | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null)!.Invoke(window, null);
            Pump();
            Require(window.IsVisible, "close to tray can be restored");
            Call(typeof(MainWindow), window, "RequestExit");
            Pump();
            Require(!application.Windows.OfType<MainWindow>().Contains(window), "explicit tray exit closes the window");

            var reopened = new MainWindow();
            reopened.Show();
            Pump();
            Require(Near(reopened.ActualWidth, 850) && Near(reopened.ActualHeight, 606),
                "last window dimensions survive reopening");
            Call(typeof(MainWindow), reopened, "OpenSelectedBook", reopened, new RoutedEventArgs());
            Get<ComboBox>(reopened, "Filters").SelectedIndex = 2;
            Require(Get<ListBox>(reopened, "PaperRows").Items.Count == 0, "echo filter still clear after restart");
            Get<ComboBox>(reopened, "Filters").SelectedIndex = 0;
            Require(WorkText(reopened,false,1).Text=="前天，我来到了这座城。","correction reloads");
            WorkText(reopened).Text="第一章";
            Call(typeof(MainWindow),reopened,"SaveBeforeMoving");
            WorkText(reopened,false,1).Text="前天，我确实还在这座城里。";
            Call(typeof(MainWindow),reopened,"SaveBeforeMoving");
            Require(store.ReadEdition(book.Id,"zh-Hans")[block.Id].Text=="前天，我确实还在这座城里。","inline editing styled paragraph");
            var swatches = Get<Panel>(reopened, "ThemeSwatches");
            Require(swatches.Children.Count == 12, "theme picker only offers presets");
            ((Button)swatches.Children[3]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require((application.Resources["Page"] as SolidColorBrush)?.Color.ToString() == "#FFF2E9CF" &&
                store.ReadSetting<string>("theme") == "sepia", "theme setting applies in place and persists");
            ((Button)swatches.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (arguments.Length > 0) Screenshot(reopened, arguments[0]);
            RequireThinScrollbars(Get<ListBox>(reopened, "PaperRows"));
            foreach (var state in new[] { WindowState.Normal, WindowState.Maximized })
            {
                reopened.WindowState=state; Pump();
                var before=NativeWindowBounds(reopened);
                Call(typeof(MainWindow),reopened,"EnterImmersive"); Pump();
                Require(Get<ListBox>(reopened,"Pages").IsVisible && NativeWindowBounds(reopened).Width==System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(reopened).Handle).Bounds.Width,$"native reader fills monitor {before} -> {NativeWindowBounds(reopened)}");
                Call(typeof(MainWindow),reopened,"LeaveImmersive"); Pump();
                Require(reopened.WindowState==state && NativeWindowBounds(reopened)==before,"native reader restores placement");
            }
            reopened.WindowState=WindowState.Normal; Pump();
            var comparison = CheckExportOptions(application, reopened, book, store.ReadEdition(book.Id, "zh-Hans"));
            CheckGlossary(application, reopened, book, store);
            CheckDirtyEditorDuringJob(reopened, store, book);
            var secondBook = Path.Combine(root, "Second.epub");
            File.Copy(source, secondBook);
            using (var package = ZipFile.Open(secondBook, ZipArchiveMode.Update))
                package.CreateEntry("fixture-second-book.txt");
            var loading = (Task)Call(typeof(MainWindow), reopened, "ImportBooksAsync", (object)new[] { source, secondBook })!;
            WaitForTask(loading);
            Require(store.ListBooks().Count == 2 && Get<ListBox>(reopened, "Books").SelectedItems.Count == 2,
                "batch import retains the old book and selects both files");
            Require(Get<Button>(reopened, "LibraryDeleteButton").IsVisible && Get<Button>(reopened, "LibraryTranslateButton").IsVisible,
                "multiple-file import activates the book selection controls");
            Call(typeof(MainWindow), reopened, "LibraryMultiSelectClick", reopened, new RoutedEventArgs());
            Require(Get<Border>(reopened, "LibraryDetails").IsVisible, "library shows an adjacent selected-book detail view");
            Pump();
            Require(Descendants<TextBlock>(Get<ComboBox>(reopened, "LibraryFilter")).Any(item => item.Text == "全部 2"),
                "library filter shows the human-readable status instead of its backing record");
            if (arguments.Length > 1) Screenshot(reopened, arguments[1]);
            var search = Get<TextBox>(reopened, "LibrarySearch");
            search.Text = "No matching title fixture";
            Require(Get<ListBox>(reopened, "Books").Items.Count == 0, "library title filter applies");
            search.Clear();
            CheckBatch(reopened, new LocalStore(data));
            CheckInterruptedTranslation(reopened, store, book);
            reopened.Close();
            CheckInterruptedCheckpoint(store);
            CheckBilingualWorkbench(root, store, book, comparison);
            CheckBilingualLanguageSelections(root, store, book);
            CheckInterfaceLocale(store, book);
            CheckSettingsAutosave(store);
            CheckProgressiveReading(store, book);
            CheckChapterOptions(root);
            CheckTranslationQueue(root);
            CheckSelectionActions(application, store);
            CheckFileDrops(root, store);
            watchdog.Stop();
            application.Shutdown();
            Console.WriteLine("Windows desktop checks passed, including bilingual export options and import into both workbench columns.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static T Get<T>(FrameworkElement root, string name) where T : FrameworkElement => (T)root.FindName(name);

    private static TextBox WorkText(MainWindow window,bool original=false,int index=0)
    {
        var list=Get<ListBox>(window,"PaperRows");
        window.UpdateLayout();
        return Descendants<TextBox>(list).Where(box=>box.IsReadOnly==original).ElementAt(index);
    }

    private static EpubExportOptions CheckExportOptions(App app, MainWindow window, BookDocument book, IReadOnlyDictionary<string, SavedParagraph> saved)
    {
        Require(window.FindName("ExportMode") is null, "no export-format selector in the workbench header");
        Require(Get<TextBox>(window, "Voice").Height == 172, "style notes editor height doubled");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            var modal = app.Windows.OfType<Window>().FirstOrDefault(item => item.Title == "导出 EPUB");
            if (modal is null) return;
            timer.Stop();
            var controls = Descendants<ComboBox>(modal).ToArray();
            var primary = controls.Single(item => System.Windows.Automation.AutomationProperties.GetName(item) == "主文（每段先显示）");
            var checks = Descendants<CheckBox>(modal).ToDictionary(item => (string)item.Content);
            Require(checks["译文"].IsChecked == true && checks["主文（原文）"].IsChecked == false && !primary.IsEnabled,
                "export defaults to the existing translation and exposes four independent parts");
            checks["主文（原文）"].IsChecked = true;
            Pump();
            Require(primary.IsEnabled && primary.SelectedIndex == 0 && checks["主文字体偏大"].IsChecked == false,
                "the primary language can be chosen when both languages are included");
            primary.SelectedIndex = 1;
            var preview = Descendants<StackPanel>(modal).Single(item =>
                System.Windows.Automation.AutomationProperties.GetName(item) == "段落顺序预览");
            Require(((TextBlock)preview.Children[0]).Text == "主文 · " + book.Chapters[0].Paragraphs[0].DisplayDraft(saved[book.Chapters[0].Paragraphs[0].Id]) &&
                ((TextBlock)preview.Children[1]).Text == "对照文 · " + book.Chapters[0].Paragraphs[0].Text,
                "switching the main language immediately reverses the paragraph order in preview");
            checks["主文字体偏大"].IsChecked = true;
            FindButton(modal, "选择保存位置").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        timer.Start();
        var selected = (EpubExportOptions?)Call(typeof(MainWindow), window, "ChooseExportOptions", book, "zh-Hans", saved);
        Require(selected is { Bilingual: true, OriginalFirst: false, LargerPrimary: true, Parts: EpubParts.Source | EpubParts.Translation },
            "export dialog forwards translation-first, explicit body parts and the primary font size");
        return selected!;
    }

    private static void CheckBilingualWorkbench(string root, LocalStore store, BookDocument book, EpubExportOptions options)
    {
        var source = book.Chapters[0].Paragraphs[0];
        var saved = new SavedParagraph(source.Id, source.CreatePlainDraft("First chapter"), true, "manual", DateTimeOffset.UtcNow);
        var file = Path.Combine(root, "comparison.epub");
        EpubService.Export(book, "en", file, new Dictionary<string, SavedParagraph> { [source.Id] = saved }, options);
        var window = new MainWindow();
        window.Show();
        Pump();
        WaitForTask((Task)Call(typeof(MainWindow), window, "ImportBooksAsync", (object)new[] { file })!);
        Require(Get<ComboBox>(window, "Languages").SelectedValue is "en" &&
            WorkText(window,true).Text == source.Text &&
            WorkText(window).Text == "First chapter",
            "import opens original and translated workbench columns regardless of export order");
        var imported = store.ListBooks().Single(item => item.OriginalPath == file);
        Require(store.ReadEdition(imported.Id, "en").Values.Single().Text == "First chapter", "bilingual import persists the translation");
        window.Close();
    }

    private static System.Drawing.Rectangle NativeWindowBounds(Window window)
    {
        Require(GetWindowRect(new System.Windows.Interop.WindowInteropHelper(window).Handle, out var rect), "native window bounds available");
        return System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out NativeRect rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(nint handle, out NativeRect rect);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    private static bool Near(double left, double right) => Math.Abs(left - right) < 3;

    private static void CheckInterruptedCheckpoint(LocalStore store)
    {
        var jobs = store.ReadSetting<System.Text.Json.Nodes.JsonArray>("jobs")!;
        var first = jobs[0]!.AsObject();
        first["State"] = "进行中";
        first["Done"] = 0;
        first["ActualKnown"] = true;
        first["Spend"] = 0.25m;
        first["RetranslateFrom"] = new System.Text.Json.Nodes.JsonObject();
        if (jobs.Count > 1) jobs[1]!["Note"] = "1 次请求 · 费用待核对";
        store.SaveSetting("jobs", jobs);
        store.SaveSetting("active-job-checkpoint", new { Id = first["Id"]!.GetValue<string>(), Spend = 0.37m, ActualKnown = false });
        var restored = new MainWindow();
        var job = Get<ListBox>(restored, "Jobs").Items[0];
        var type = job.GetType();
        Require((string)type.GetProperty("State")!.GetValue(job)! == "完成" &&
            (int)type.GetProperty("Done")!.GetValue(job)! == first["Paragraphs"]!.AsArray().Count,
            "reopening reconciles an old interrupted task against the committed translations without replacing them");
        Require(store.ReadSetting<System.Text.Json.Nodes.JsonArray>("jobs")![0]!["State"]!.GetValue<string>() == "完成",
            "startup recovery persists the reconciled state before another job starts");
        if (jobs.Count > 1)
            Require(store.ReadSetting<System.Text.Json.Nodes.JsonArray>("jobs")![1]!["Note"]!.GetValue<string>() == "1 次请求",
                "old monetary status labels are removed while preserving the recorded request count");
        restored.Close();
    }

    private static void RequireThinScrollbars(DependencyObject scrollHost)
    {
        var bars = Descendants<ScrollBar>(scrollHost).ToArray();
        Require(bars.Length > 0 && bars.All(bar => bar.OverridesDefaultStyle), "thin scrollbars in " + scrollHost.GetType().Name);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T item) yield return item;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static object? Call(Type type, object? target, string name, params object[] args) =>
        type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!.Invoke(target, args);

    private static Button FindButton(DependencyObject node, string caption)
    {
        if (node is Button button && Equals(button.Content, caption)) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var result = TryButton(VisualTreeHelper.GetChild(node, i), caption);
            if (result is not null) return result;
        }
        throw new InvalidOperationException("Button not found: " + caption);
    }

    private static Button? TryButton(DependencyObject node, string caption)
    {
        if (node is Button button && Equals(button.Content, caption)) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (TryButton(VisualTreeHelper.GetChild(node, i), caption) is { } found) return found;
        return null;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void WaitForTask(Task task)
    {
        var frame = new DispatcherFrame();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var registration = deadline.Token.Register(() => frame.Continue = false);
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.WaitAsync(deadline.Token).GetAwaiter().GetResult();
    }

    private static void CheckGlossary(App app, MainWindow window, BookDocument book, LocalStore store)
    {
        Get<RadioButton>(window, "MaterialsTab").IsChecked = true;
        Pump();
        var reply = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        reply.Tick += (_, _) =>
        {
            var modal = app.Windows.OfType<Window>().FirstOrDefault(item => item.Title == "添加词汇条目");
            if (modal is null) return;
            reply.Stop();
            var inputs = Descendants<TextBox>(modal).ToArray();
            inputs.Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "原文").Text = "Chapitre";
            inputs.Single(box => System.Windows.Automation.AutomationProperties.GetName(box) == "译名").Text = "章节";
            FindButton(modal, "保存条目").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        reply.Start();
        Call(typeof(MainWindow), window, "AddTermClick", window, new RoutedEventArgs());
        var chinese = (TranslationOptions)Call(typeof(MainWindow), window, "Options", book, "zh-Hans")!;
        var english = (TranslationOptions)Call(typeof(MainWindow), window, "Options", book, "en")!;
        Require(chinese.Glossary.Contains("Chapitre → 章节") && english.Glossary.Length == 0,
            "editing a glossary stores the entries for its own edition only");
        Get<CheckBox>(window, "UseGlossary").IsChecked = false;
        chinese = (TranslationOptions)Call(typeof(MainWindow), window, "Options", book, "zh-Hans")!;
        Require(chinese.Glossary.Length == 0, "glossary application to later translation can be turned off");
        Get<CheckBox>(window, "UseGlossary").IsChecked = true;
        var heading = book.Chapters[0].Paragraphs[0];
        var seeded = new SavedParagraph(heading.Id, heading.CreatePlainDraft("本书章节"), true, "manual", DateTimeOffset.UtcNow);
        store.SaveParagraph(book.Id, "zh-Hans", seeded);
        Call(typeof(MainWindow), window, "ApplyCommittedDrafts", book, "zh-Hans", new[] { seeded });
        var rows = Get<ListBox>(window, "MaterialTerms");
        rows.SelectedIndex = 0;
        var editing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        editing.Tick += (_, _) =>
        {
            var modal = app.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "编辑词汇条目");
            if (modal is null) return;
            editing.Stop();
            Descendants<TextBox>(modal).Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "译名").Text = "首章";
            FindButton(modal, "保存条目").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        editing.Start();
        Call(typeof(MainWindow), window, "EditTermClick", window, new RoutedEventArgs());
        var history = store.ReadHistory(book.Id, "zh-Hans", heading.Id);
        Require(history[0].Text == "本书首章" && history[1].Text == "本书章节" &&
            ((TranslationOptions)Call(typeof(MainWindow), window, "Options", book, "zh-Hans")!).Glossary.Contains("Chapitre → 首章"),
            "saving an edited glossary entry updates both existing prose and subsequent prompts, while keeping the preceding revision");
    }

    private static void CheckDirtyEditorDuringJob(MainWindow window, LocalStore store, BookDocument book)
    {
        Call(typeof(MainWindow), window, "OpenDocument", book, "en");
        var filter = Get<ComboBox>(window, "Filters");
        filter.SelectedIndex = 1;
        var editor = WorkText(window);
        editor.Text = "My edited chapter heading";
        var received = book.Chapters[0].Paragraphs[1];
        store.SaveParagraph(book.Id, "en", new SavedParagraph(received.Id, received.CreatePlainDraft("The city's visitor."),
            false, "machine:fixture", DateTimeOffset.UtcNow));
        Call(typeof(MainWindow), window, "RefreshAfterJob", book, "en");
        Require(editor.Text == "My edited chapter heading", "job completion preserves the active draft");
        Call(typeof(MainWindow),window,"SaveBeforeMoving");
        Require(store.ReadEdition(book.Id, "en").Count==2 && store.ReadEdition(book.Id, "en")[book.Chapters[0].Paragraphs[0].Id].Text==editor.Text,"saving preserves both drafts");
        filter.SelectedIndex = 0;
    }

    private static void CheckBatch(MainWindow window, LocalStore store)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var address = $"http://127.0.0.1:{port}/";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var requests = new List<(string Model, string Language)>();
        var preparationModels = new List<string>();
        var books = store.ListBooks().Select(item => store.OpenBook(item.Id)).ToArray();
        var editedDuringRetry = books[0].Chapters[0].Paragraphs[1];
        var serving = Task.Run(async () =>
        {
            while (!deadline.IsCancellationRequested)
            {
                using var connection = await server.AcceptTcpClientAsync(deadline.Token);
                using var stream = connection.GetStream();
                var header = new StringBuilder();
                var next = new byte[1];
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    await stream.ReadExactlyAsync(next, deadline.Token);
                    header.Append((char)next[0]);
                }
                var length = header.ToString().Split("\r\n").FirstOrDefault(line =>
                    line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                byte[] body;
                if (length is not null)
                {
                    body = new byte[int.Parse(length[(length.IndexOf(':') + 1)..])];
                    await stream.ReadExactlyAsync(body, deadline.Token);
                }
                else
                {
                    using var joined = new MemoryStream();
                    while (true)
                    {
                        var size = new StringBuilder();
                        do
                        {
                            await stream.ReadExactlyAsync(next, deadline.Token);
                            size.Append((char)next[0]);
                        } while (next[0] != '\n');
                        var count = Convert.ToInt32(size.ToString().Trim(), 16);
                        if (count == 0)
                        {
                            await stream.ReadExactlyAsync(new byte[2], deadline.Token);
                            break;
                        }
                        var chunk = new byte[count + 2];
                        await stream.ReadExactlyAsync(chunk, deadline.Token);
                        joined.Write(chunk, 0, count);
                    }
                    body = joined.ToArray();
                }
                using var envelope = JsonDocument.Parse(body);
                var model = envelope.RootElement.GetProperty("model").GetString()!;
                using var input = JsonDocument.Parse(envelope.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
                if (input.RootElement.TryGetProperty("passage", out var passage) || input.RootElement.TryGetProperty("samples", out _))
                {
                    preparationModels.Add(model);
                    var dictionary = passage.ValueKind == JsonValueKind.String;
                    Require(!dictionary || passage.GetString()!.Contains("ville"), "the glossary model receives the selected section");
                    var materialReply = dictionary ? """{"entries":[{"category":"term","source":"ville","target":"bourg","note":"fiction"}]}""" :
                        """{"summary":"Restrained voice","perspective":"first person"}""";
                    await Reply(materialReply, false);
                    continue;
                }
                var lang = input.RootElement.GetProperty("targetLanguage").GetString()!;
                if (model == "second")
                    Require(input.RootElement.GetProperty("glossary").GetString()!.Contains("ville → bourg") &&
                        input.RootElement.GetProperty("styleProfile").GetString()!.Contains("Restrained voice") &&
                        input.RootElement.GetProperty("styleProfile").GetString()!.Contains("clause by clause"),
                        "the translation receives the reviewed terminology, style and chosen editorial effort");
                requests.Add((model, lang));
                var inputItems = input.RootElement.GetProperty("items").EnumerateArray().ToArray();
                var capped = lang == "de" && requests.Count == 1;
                if (lang == "de" && !capped)
                {
                    Require(inputItems.Length == 1 && store.ReadEdition(books[0].Id, lang).Count == 1,
                        "provider length limit checkpoints the finished paragraph before retry");
                    store.SaveParagraph(books[0].Id, lang, new SavedParagraph(editedDuringRetry.Id,
                        editedDuringRetry.CreatePlainDraft("Manuell überarbeitet."), true, "manual", DateTimeOffset.UtcNow));
                }
                var items = inputItems.Select(item => new
                {
                    id = item.GetProperty("id").GetString(),
                    text = lang != "de" ? "Un roman nouveau." : capped ? "Ein neuer\n\n Roman." : "Eine Antwort ohne Formatmarken."
                }).ToArray();
                var content = capped ? "{\"items\":[" + JsonSerializer.Serialize(items[0]) + ",{\"id\":\"" :
                    JsonSerializer.Serialize(new { items });
                await Reply(content, capped);
                async Task Reply(string message, bool truncated)
                {
                    var reply = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        choices = new[] { new { message = new { content = message }, finish_reason = truncated ? "length" : "stop" } },
                        usage = new { prompt_tokens = 100, completion_tokens = 20 }
                    });
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n"), deadline.Token);
                    await stream.WriteAsync(reply, deadline.Token);
                }
            }
        });
        var jobType = typeof(MainWindow).GetNestedType("VerseJob", BindingFlags.NonPublic)!;
        var modelType = typeof(MainWindow).GetNestedType("Propagation", BindingFlags.NonPublic)!;
        var live = (System.Collections.IList)typeof(MainWindow).GetField("jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var batch = Array.CreateInstance(jobType, 2);
        var batchId = Guid.NewGuid().ToString("N");
        for (var index = 0; index < books.Length; index++)
        {
            var book = books[index];
            var selection = Activator.CreateInstance(modelType, "custom", index == 0 ? "first" : "second", address, "", null)!;
            var job = Activator.CreateInstance(jobType, Guid.NewGuid().ToString("N"), book.Id, book.Title,
                index == 0 ? "de" : "fr", selection, book.Chapters[0].Paragraphs.Take(index == 0 ? 2 : 1).Select(p => p.Id).ToArray(),
                new[] { book.Chapters[0].Id }, "等待", 0, DateTimeOffset.Now, "", batchId, index + 1, 2)!;
            if (index == 1) jobType.GetProperty("Recipe")!.SetValue(job, new PreparationRecipe(GlossaryKinds.Terms, Depth: 2,
                GlossaryModel: "fixture-glossary", StyleModel: "fixture-voice"));
            live.Add(job);
            batch.SetValue(job, index);
        }
        try
        {
            var reviews = 0;
            var reviewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            reviewTimer.Tick += (_, _) =>
            {
                var modal = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "审阅译书资料");
                if (modal is null) return;
                if (++reviews == 1) modal.DialogResult = false;
                else FindButton(modal, "采用资料").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            reviewTimer.Start();
            try
            {
                WaitForTask((Task)Call(typeof(MainWindow), window, "RunBatchAsync", batch)!);
                Require(reviews == 1 && requests.Count == 2 && preparationModels.Order(StringComparer.Ordinal).SequenceEqual(["fixture-glossary", "fixture-voice"]),
                    $"canceling review pauses before any translation request for the book {reviews} {requests.Count} {Get<TextBlock>(window, "Status").Text}");
                WaitForTask((Task)Call(typeof(MainWindow), window, "RunBatchAsync", batch)!);
                Require(reviews == 2 && preparationModels.Count == 2, "resuming review reuses both saved preparation replies");
            }
            finally { reviewTimer.Stop(); }
            Require(requests.SequenceEqual(new[] { ("first", "de"), ("first", "de"), ("second", "fr") }),
                $"batch routes ({string.Join(", ", requests)}) · {Get<TextBlock>(window, "Status").Text}");
            var german = store.ReadEdition(books[0].Id, "de");
            Require(german[books[0].Chapters[0].Paragraphs[0].Id].Text == "Ein neuer Roman." &&
                    german[editedDuringRetry.Id] is { Origin: "manual", Reviewed: true } &&
                    store.ReadHistory(books[0].Id, "de", editedDuringRetry.Id).Count == 1 &&
                    store.ReadEdition(books[1].Id, "fr").Values.Single().Text == "Un roman nouveau.",
                "batch commits each selected language into its own edition");
            WaitForTask((Task)Call(typeof(MainWindow), window, "RunBatchAsync", batch)!);
            Require(requests.Count == 3, "continuing completed paragraphs makes no duplicate requests");
        }
        finally
        {
            deadline.Cancel();
            try { serving.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        }
    }

    private static void Screenshot(Window window, string path)
    {
        Pump();
        if (window.Content is not UIElement view) return;
        var bounds = window.AllowsTransparency ? window.RenderSize : view.RenderSize;
        CaptureElement(view, bounds, path);
    }

    private static void CaptureElement(UIElement view, Size bounds, string path)
    {
        var image = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void Require(bool success, string check)
    {
        if (!success) throw new InvalidOperationException("Failed check: " + check);
    }
}
