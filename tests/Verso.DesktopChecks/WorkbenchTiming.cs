using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void MeasureWorkbench(string root, string data, App application)
    {
        var file = Path.Combine(root, "workbench.epub");
        StorageChecks.MakeBook(file);
        const int count = 400;
        using (var archive = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            const string path = "OEBPS/texte français.xhtml";
            archive.GetEntry(path)!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(path).Open());
            writer.Write("<html xmlns='http://www.w3.org/1999/xhtml'><body>");
            for (var i = 0; i < count; i++)
                writer.Write($"<p>Au bord de la rivière, <em>le voyageur</em> a retrouvé le carnet du matin. Passage {i + 1}.</p>");
            writer.Write("</body></html>");
        }
        var store = new LocalStore(data);
        var book = store.ImportBook(file);
        store.SaveParagraphs(book.Id, "zh-Hans", book.Chapters[0].Paragraphs.Select(p =>
            new SavedParagraph(p.Id, ["在河边，", "旅人", "找到了清晨的笔记本。"], false, "machine:fixture", DateTimeOffset.UtcNow)));
        store.SaveParagraphs(book.Id, "en", book.Chapters[0].Paragraphs.Select(p =>
            new SavedParagraph(p.Id, ["By the river, ", "the traveller", " found the morning notebook."], false, "machine:fixture", DateTimeOffset.UtcNow)));
        var window = new MainWindow();
        window.Show();
        Call(typeof(MainWindow), window, "OpenSelectedBook", window, new RoutedEventArgs());
        Pump();
        var paper = Get<ListBox>(window, "PaperRows");
        var languages = Get<ComboBox>(window, "Languages");
        Require(paper.Items.Count >= 400 && Descendants<TextBox>(paper).Count() < 200, "virtualized workspace");
        Measure("target-language-in-editor", i => languages.SelectedValue = i % 2 == 0 ? "fr" : "zh-Hans");
        Measure("target-language-between-saved-editions", i => languages.SelectedValue = i % 2 == 0 ? "en" : "zh-Hans");
        Call(typeof(MainWindow), window, "EnterImmersive"); Pump();
        Require(Descendants<TextBox>(Get<ListBox>(window, "Pages")).Count() < 200, "virtualized reader");
        Call(typeof(MainWindow), window, "LeaveImmersive"); Pump();
        Get<RadioButton>(window, "SettingsTab").IsChecked = true;
        Pump();
        var locale = Get<ComboBox>(window, "InterfaceLanguage");
        Measure("interface-language-in-settings", i => locale.SelectedValue = i % 2 == 0 ? "en" : "fr");
        window.Close();
        application.Shutdown();

        static void Measure(string name, Action<int> action)
        {
            var samples = new List<double>();
            for (int i = 0; i < 9; i++)
            {
                var timer = Stopwatch.StartNew();
                action(i);
                Pump();
                if (i > 1) samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            samples.Sort();
            Console.WriteLine($"{name}: median={samples[samples.Count / 2]:F1} ms; seven samples after two warm-ups, {count} paragraphs");
        }
    }
}
