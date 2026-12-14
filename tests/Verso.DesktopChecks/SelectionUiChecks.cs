using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckSelectionActions(App app, LocalStore store)
    {
        var savedEditions = store.ListEditionProgress().Sum(edition => edition.Saved);
        var storedTasks = store.ReadSetting<JsonArray>("jobs")!;
        var extra = storedTasks[0]!.DeepClone().AsObject();
        extra["Id"] = Guid.NewGuid().ToString("N");
        storedTasks.Add(extra);
        store.SaveSetting("jobs", storedTasks);
        var window = new MainWindow();
        window.Show();
        Get<RadioButton>(window, "TasksTab").IsChecked = true;
        Pump();
        var tasks = Get<ListBox>(window, "Jobs");
        var taskDelete = Get<Button>(window, "JobDeleteButton");
        Require(!taskDelete.IsEnabled && tasks.Items.Count == 3, "task deletion requires a selection");
        tasks.SelectedItems.Add(tasks.Items[0]);
        AcceptDialog("删除所选任务", "删除任务", taskDelete);
        Require(tasks.Items.Count == 2, "one task can be deleted");
        tasks.SelectedItems.Add(tasks.Items[0]);
        tasks.SelectedItems.Add(tasks.Items[1]);
        Require(!Get<Button>(window, "JobResumeButton").IsEnabled, "multiple tasks can be selected for deletion");
        AcceptDialog("删除所选任务", "删除任务", taskDelete);
        Require(tasks.Items.Count == 0 && store.ReadSetting<JsonArray>("jobs")!.Count == 0 &&
            store.ListEditionProgress().Sum(edition => edition.Saved) == savedEditions,
            "multi-delete removes task records but preserves every saved edition");

        Get<RadioButton>(window, "LibraryTab").IsChecked = true;
        var library = Get<ListBox>(window, "Books");
        var select = Get<Button>(window, "LibrarySelectButton");
        var remove = Get<Button>(window, "LibraryDeleteButton");
        var originals = store.ListBooks().Select(book => book.OriginalPath!).ToArray();
        Require(select.IsVisible && !remove.IsVisible && library.SelectionMode == SelectionMode.Single, "book library starts in single selection");
        var translate = Get<Button>(window, "LibraryTranslateButton");
        var import = Get<Button>(window, "ImportButton");
        Require(translate.IsEnabled && Near(translate.ActualWidth, import.ActualWidth) && Near(translate.ActualHeight, import.ActualHeight),
            "single-book translation has the same button size as import");
        CheckLibrarySetup(translate, 1);
        select.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        Require(!select.IsVisible && remove.IsVisible && library.SelectionMode == SelectionMode.Multiple &&
            Get<Button>(window, "LibraryTranslateButton").IsVisible, "book selection swaps in delete and batch actions");
        Require(!translate.IsEnabled, "no selected books cannot be submitted");
        library.SelectedItems.Clear();
        library.SelectedItems.Add(library.Items[0]);
        library.SelectedItems.Add(library.Items[1]);
        Require(translate.IsEnabled, "the same translation action accepts multiple books");
        CheckLibrarySetup(translate, 2);
        AcceptDialog("删除所选书籍", "删除书籍", remove);
        Require(store.ListBooks().Count == originals.Length - 2 && originals.All(File.Exists),
            "removing two workspace books leaves all original input files available");
        window.Close();

        void CheckLibrarySetup(Button trigger, int count)
        {
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            poll.Tick += (_, _) =>
            {
                var modal = app.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "翻译设置");
                if (modal is null) return;
                poll.Stop();
                Require(Descendants<CheckBox>(modal).Any(b => Equals(b.Content, "自动编写词汇表") && b.IsChecked == true) &&
                    Descendants<Expander>(modal).Any(b => Equals(b.Header, "逐本调整")) == (count > 1),
                    "the library translation button opens preparation for the actual selection");
                modal.DialogResult = false;
                finished.TrySetResult();
            };
            try
            {
                poll.Start();
                trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitForTask(finished.Task);
                Pump();
            }
            finally { poll.Stop(); }
        }

        void AcceptDialog(string title, string action, Button trigger)
        {
            Require(trigger.IsEnabled, "delete action is enabled for the selected rows");
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                var modal = app.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsVisible && candidate.Title == title);
                if (modal is null) return;
                timer.Stop();
                FindButton(modal, action).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            timer.Start();
            trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            Pump();
        }
    }
}
