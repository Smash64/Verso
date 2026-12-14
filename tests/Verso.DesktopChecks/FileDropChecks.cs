using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckFileDrops(string root, LocalStore store)
    {
        var window = new MainWindow();
        window.Show();
        Pump();
        Require(Get<Button>(window, "ImportButton").Content is "导入 EPUB…" &&
            Get<Button>(window, "ExportButton").Content is "导出 EPUB…",
            "library import uses the same visible action style as export");
        var before = store.ListBooks().Count;
        string NewBook(string name)
        {
            var file = Path.Combine(root, name);
            StorageChecks.MakeBook(file);
            using var zip = ZipFile.Open(file, ZipArchiveMode.Update);
            zip.CreateEntry(name + ".txt");
            return file;
        }
        var first = NewBook("Drop-A.EPUB");
        var second = NewBook("Drop-B.epub");
        var third = NewBook("Drop-C.epub");
        var pdf = Path.Combine(root, "Wrong.pdf");
        File.Copy(first, pdf);
        var damaged = Path.Combine(root, "Damaged.epub");
        File.WriteAllText(damaged, "not an EPUB");
        Drop([first], []);
        Require(store.ListBooks().Count == before + 1 && Get<Grid>(window, "WorkbenchPage").IsVisible, "dropping one EPUB opens it");
        Drop([pdf, second, damaged, third], [pdf, damaged]);
        Require(store.ListBooks().Count == before + 3 && Get<ListBox>(window, "Books").SelectedItems.Count == 2,
            "a mixed file drop imports and selects every valid book");
        Drop([pdf], [pdf]);
        Require(store.ListBooks().Count == before + 3, "an unsupported-only drop leaves the library intact");
        window.Close();

        void Drop(string[] paths, string[] rejected)
        {
            var data = new DataObject(DataFormats.FileDrop, paths);
            var target = Get<Grid>(window, Get<Grid>(window, "WorkbenchPage").IsVisible ? "WorkbenchPage" : "LibraryPage");
            var args = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
                null, [data, DragDropKeyStates.None, DragDropEffects.Copy, target, new Point()], null)!;
            var done = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                if (Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "导入结果" && w.IsVisible) is { } dialog)
                {
                    var report = Descendants<TextBox>(dialog).Single().Text;
                    Require(dialog.Content is Border { CornerRadius.TopLeft: > 0 } &&
                        rejected.All(file => report.Contains(Path.GetFileName(file))), "the themed result dialog lists each rejected file");
                    dialog.DialogResult = true;
                    done = true;
                }
                else if (rejected.Length == 0 && Get<Grid>(window, "WorkbenchPage").IsVisible) done = true;
            };
            timer.Start();
            try
            {
                args.RoutedEvent = DragDrop.PreviewDropEvent;
                target.RaiseEvent(args);
                Require(args.Handled && args.Effects == DragDropEffects.Copy, "the window accepts a file drop over its content");
                var limit = DateTime.UtcNow.AddSeconds(5);
                while (!done && DateTime.UtcNow < limit) { Pump(); Thread.Sleep(5); }
                Require(done, "file drop finished");
            }
            finally { timer.Stop(); }
        }
    }
}
