using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckChapterOptions(string root)
    {
        var before = Environment.GetEnvironmentVariable("VERSO_DATA_DIRECTORY");
        var data = Path.Combine(root, "chapter-options-data");
        var path = Path.Combine(root, "Section roles.epub");
        WriteRoleBook(path);
        Environment.SetEnvironmentVariable("VERSO_DATA_DIRECTORY", data);
        var store = new LocalStore(data);
        var book = store.ImportBook(path);
        Require(book.Chapters.Select(ch => ch.Kind).SequenceEqual([BookSectionKind.Cover, BookSectionKind.Copyright,
            BookSectionKind.Dedication, BookSectionKind.TitlePage, BookSectionKind.Body]), "EPUB chapter roles come from semantics, localized titles, landmarks and the package guide");
        store.SaveSetting("preferences", new { SelectedService = "siwc", Profiles = new { siwc = new { Model = "gpt-6.3-astra" } } });
        var window = new MainWindow();
        window.Show();
        try
        {
            var panel = new StackPanel();
            var catalog = Call(typeof(MainWindow), window, "CreateDialogModelCatalog", CancellationToken.None)!;
            var form = Call(typeof(MainWindow), window, "ModelChoice", panel,
                Call(typeof(MainWindow), window, "CaptureCurrent")!, catalog, null!)!;
            var picker = panel.Children.OfType<DockPanel>().Single().Children.OfType<System.Windows.Controls.Primitives.Popup>().Single();
            var policy = Descendants<ComboBox>(picker.Child).Single(c => AutomationProperties.GetName(c) == "智能调节");
            Require(policy.SelectedIndex == 0, "automatic quality initially selected");
            policy.SelectedIndex = 2;
            var getRoute = (Delegate)form.GetType().GetProperty("Read")!.GetValue(form)!;
            var speed = getRoute.DynamicInvoke()!;
            Require(Equals(speed.GetType().GetProperty("Effort")!.GetValue(speed),"auto-speed") &&
                speed.GetType().GetMethod("ForModel")!.Invoke(speed,null) == null, "internal mode never sent as a model effort");
            Descendants<Slider>(picker.Child).Single().Value = 2;
            var read = (Delegate)form.GetType().GetProperty("Read")!.GetValue(form)!;
            var route = read.DynamicInvoke()!;
            Require(Equals(route.GetType().GetMethod("ForModel")!.Invoke(route, null), "medium"),
                "dialog effort reaches the submitted model route");
            var workbench = Get<RadioButton>(window, "WorkbenchTab");
            var materials = Get<RadioButton>(window, "MaterialsTab");
            var tabs = (StackPanel)workbench.Parent;
            Require(tabs.Children.IndexOf(materials) == tabs.Children.IndexOf(workbench) + 1, "glossary sits immediately right of Workbench");

            Call(typeof(MainWindow), window, "OpenDocument", book, "fr");
            var chapters = Get<ListBox>(window, "DirectoryRows");
            var paragraphs = Get<ListBox>(window, "PaperRows");
            var filters = Get<ComboBox>(window, "Filters");
            var toTranslate = Get<Button>(window, "TranslateSelectionButton");
            materials.IsChecked = true;
            Require(Get<TextBlock>(window, "MaterialBook").Text == book.Title &&
                Get<TextBlock>(window, "MaterialBook").FontFamily.Source.StartsWith("Times New Roman", StringComparison.Ordinal) &&
                Get<Button>(window, "GenerateMaterialsButton").Content is StackPanel aiPanel &&
                aiPanel.Children[0] is System.Windows.Shapes.Path && aiPanel.Children[1] is TextBlock { Text: "AI编写" } &&
                window.FindName("FindReferencesButton") == null, "single AI action with icon in glossary header");
            workbench.IsChecked = true;
            Require(filters.Items.OfType<ComboBoxItem>().Select(item => item.Content).SequenceEqual(
                new[] { "全部段落", "未翻译", "与原文相同", "疑似异常", "待审校" }), "five focus filters");
            Get<ComboBox>(window, "Languages").SelectedValue = "de";
            Call(typeof(MainWindow), window, "ChooseEntry",chapters.Items[3],false);
            var firstTime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sawDetails = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                var settings = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == "翻译设置");
                if (settings is null) return;
                var tiles = Descendants<ListBox>(settings).Single(list => AutomationProperties.GetName(list) == "章节范围");
                if (!sawDetails)
                {
                    Require(Descendants<CheckBox>(settings).Single(c=>Equals(c.Content,"翻译前审阅")).IsChecked == false,
                        "translation proceeds without a manual review by default");
                    var popup = Descendants<System.Windows.Controls.Primitives.Popup>(settings).Single(p=>p.Child is Border && p.PlacementTarget is Button);
                    ((Button)popup.PlacementTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var slider = Descendants<Slider>(popup.Child).Single();
                    Require(popup.IsOpen && slider.Maximum > 0, "batch effort popover");
                    slider.Value = 2;
                    Require(Descendants<TextBlock>(popup.PlacementTarget).Any(l=>l.Text.Contains("中等")), "effort chip updates");
                    popup.IsOpen = false;
                    var selectors = Descendants<ComboBox>(settings).Concat(Descendants<ComboBox>(popup.Child)).Where(c => AutomationProperties.GetName(c) is "目标语言" or "模型").ToArray();
                    Require(selectors.Length == 2 && selectors.All(c => !c.IsEditable) &&
                        Equals(selectors.Single(c => AutomationProperties.GetName(c) == "目标语言").SelectedValue, "de"),
                        "workbench first translation opens the shared non-editable language and model menus");
                    Require(tiles.SelectedIndex == 3 && !Descendants<CheckBox>(settings).Any(c => c.Content is "名称" or "术语" or "短语"),
                        "first translation preserves the workbench selection and audits all glossary categories");
                    sawDetails = true;
                    var detailsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                    detailsTimer.Tick += (_, _) =>
                    {
                        var detail = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == "选择章节");
                        if (detail is null) return;
                        {
                            detailsTimer.Stop();
                            var rows = Descendants<ListBox>(detail).Single();
                            Require(rows.Items.Count == 5 && rows.SelectedItems.Count == 1 && rows.SelectedIndex == 3 &&
                                Descendants<TextBlock>(detail).Any(text => text.Text.Contains("版权页")), "details reflect tile selection and show the identified type");
                            FindButton(detail, "翻译全部").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            FindButton(detail, "完成").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                    };
                    detailsTimer.Start();
                    try { FindButton(settings, "详细信息").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
                    finally { detailsTimer.Stop(); }
                }
                Require(tiles.SelectedItems.Count == 5, "applying detailed selection updates every tile");
                settings.DialogResult = false;
                firstTime.TrySetResult();
            };
            try
            {
                timer.Start();
                toTranslate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitForTask(firstTime.Task);
            }
            finally { timer.Stop(); }
            Require(sawDetails, "the workbench first-run dialog was exercised");

            filters.SelectedIndex = 1;
            var kept = book.Chapters[3].Paragraphs.Single();
            Call(typeof(MainWindow),window,"ChangeScope",true);
            Get<Button>(window,"KeepButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(store.ReadEdition(book.Id, "de")[kept.Id] is { Reviewed: true, Origin: "keep-source" } savedOriginal &&
                savedOriginal.Text == kept.Text && paragraphs.Items.Count == 0, "blank single keep resolves missing without dialog");
        }
        finally
        {
            window.Close();
            Environment.SetEnvironmentVariable("VERSO_DATA_DIRECTORY", before);
        }
    }

    private static void WriteRoleBook(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write("mimetype", "application/epub+zip");
        Write("META-INF/container.xml", """<container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0"><rootfiles><rootfile full-path="book.opf" media-type="application/oebps-package+xml"/></rootfiles></container>""");
        var names = new[] { "Unknown cover label", "Droits d’auteur", "For Marta", "Unmarked title", "A normal chapter" };
        for (int i = 0; i < names.Length; i++)
        {
            var type = i == 0 ? " epub:type='cover'" : "";
            var body = i == 4 ? "<aside epub:type='endnotes'><p>Only one paragraph is a note.</p></aside><p>The main part continues.</p>" : $"<p>{names[i]}</p>";
            Write($"p{i}.xhtml", $"<html xmlns='http://www.w3.org/1999/xhtml' xmlns:epub='http://www.idpf.org/2007/ops'><head><title>{names[i]}</title></head><body{type}>{body}</body></html>");
        }
        var files = Enumerable.Range(0, names.Length).ToArray();
        var manifest = string.Concat(files.Select(i => $"<item id='p{i}' href='p{i}.xhtml' media-type='application/xhtml+xml'/>"));
        var spine = string.Concat(files.Select(i => $"<itemref idref='p{i}'/>"));
        Write("book.opf", $"<package xmlns='http://www.idpf.org/2007/opf' unique-identifier='id' version='3.0'><metadata xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:identifier id='id'>urn:sections</dc:identifier><dc:language>en</dc:language><dc:title>Section roles</dc:title></metadata><manifest>{manifest}<item id='nav' href='nav.xhtml' media-type='application/xhtml+xml' properties='nav'/></manifest><spine>{spine}</spine><guide><reference type='title-page' href='p3.xhtml'/></guide></package>");
        Write("nav.xhtml", """<html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops"><head><title>Navigation</title></head><body><nav epub:type="landmarks"><ol><li><a epub:type="dedication" href="p2.xhtml">For Marta</a></li></ol></nav></body></html>""");

        void Write(string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }
    }
}
