using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;
using Verso.Core.Providers;

internal static partial class Program
{
    private static void CheckTranslationQueue(string root)
    {
        var previous = Environment.GetEnvironmentVariable("VERSO_DATA_DIRECTORY");
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        var data = Path.Combine(root, "translation-queue-data");
        Environment.SetEnvironmentVariable("VERSO_DATA_DIRECTORY", data);
        var store = new LocalStore(data);
        var a = Fixture("first");
        var b = Fixture("second");
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
        store.SaveSetting("preferences", new
        {
            SelectedService = "custom",
            Profiles = new { custom = new { Model = "fixture-model", Endpoint = endpoint, Executable = "" } }
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new ConcurrentQueue<string>();
        var serving = Task.Run(async () =>
        {
            var requests = new List<Task>();
            try
            {
                while (true) requests.Add(Serve(await server.AcceptTcpClientAsync(timeout.Token)));
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            finally { await Task.WhenAll(requests); }
        });
        var window = new MainWindow();
        window.Show();
        var workField = typeof(MainWindow).GetField("activeWork", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var jobType = typeof(MainWindow).GetNestedType("VerseJob", BindingFlags.NonPublic)!;
        var propagation = typeof(MainWindow).GetNestedType("Propagation", BindingFlags.NonPublic)!;
        var route = Activator.CreateInstance(propagation, "custom", "fixture-model", endpoint, "", null)!;
        var firstId = Guid.NewGuid().ToString("N");
        var holdId = Guid.NewGuid().ToString("N");
        var deleteId = Guid.NewGuid().ToString("N");
        try
        {
            Call(typeof(MainWindow), window, "OpenDocument", b, "de");
            Pump();
            var inlineModels = Get<ComboBox>(window, "WorkbenchModel");
            foreach (var id in new[] { "extra-model", "fixture-model" })
            {
                Get<Button>(window,"ModelChip").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                inlineModels.IsDropDownOpen = true;
                for (int i = 0; i < 100 && inlineModels.Items.Count < 2; i++) WaitForTask(Task.Delay(25));
                Require(inlineModels.Items.Count == 2, "workbench model discovery");
                inlineModels.SelectedValue = id;
                inlineModels.IsDropDownOpen = false;
                Pump();
                Require(Get<Grid>(window, "WorkbenchPage").IsVisible &&
                    store.ReadSetting<JsonElement>("preferences").GetProperty("Profiles").GetProperty("custom").GetProperty("Model").GetString() == id,
                    "inline model change persisted without leaving workbench");
            }
            Get<System.Windows.Controls.Primitives.Popup>(window,"ModelPanel").IsOpen = false;
            Submit(Job(firstId, a, "fr"));
            WaitForTask(started.Task);
            Require(State(firstId) == "进行中", "first user-approved job is running");

            Call(typeof(MainWindow), window, "OpenDocument", b, "de");
            WithDialogs(new Dictionary<string, Action<Window>>
            {
                ["翻译设置"] = modal =>
                {
                    foreach (var check in Descendants<CheckBox>(modal).Where(c =>
                        c.Content is "自动编写词汇表" or "分析语调与文风" or "翻译前审阅"))
                        check.IsChecked = false;
                    FindButton(modal, "开始翻译").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            }, Get<Button>(window, "TranslateSelectionButton"));

            Until(() => store.ReadEdition(b.Id,"de").Count==3);
            Require(State(firstId) == "进行中", "independent books overlap");
            Get<RadioButton>(window, "MaterialsTab").IsChecked = true;
            WithDialogs(new Dictionary<string, Action<Window>>
            {
                ["AI 编写／修订词汇表"] = modal =>
                {
                    Descendants<CheckBox>(modal).Single(c => Equals(c.Content, "分析语调与文风")).IsChecked = false;
                    FindButton(modal, "加入队列").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            }, Get<Button>(window, "GenerateMaterialsButton"));

            Submit(Job(holdId, a, "es"), Job(deleteId, a, "it"));
            Get<RadioButton>(window, "TasksTab").IsChecked = true;
            var jobsControl = Get<ListBox>(window, "Jobs");
            Pump();
            Select(holdId);
            Get<Button>(window, "JobPauseWaitingButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(State(holdId) == "已暂停", "a selected waiting job can be paused while another job runs");
            Select(deleteId);
            WithDialogs(new Dictionary<string, Action<Window>>
            {
                ["删除所选任务"] = modal => FindButton(modal, "删除任务").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))
            }, Get<Button>(window, "JobDeleteButton"));
            Require(State(deleteId) is null && observed.SequenceEqual(["fr","de"]),
                "waiting translations and glossary work are saved without overlapping the running job, and a waiting row can be deleted");

            var materialId = Jobs().Single(j => j.GetProperty("MaterialsOnly").GetBoolean()).GetProperty("Id").GetString()!;
            var translationId = Jobs().Single(j => j.GetProperty("Language").GetString() == "de" &&
                !j.GetProperty("MaterialsOnly").GetBoolean()).GetProperty("Id").GetString()!;
            var beforeGlossary = store.ReadEdition(b.Id, "de");
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            poll.Tick += (_, _) =>
            {
                var review = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && w.Title == "审阅译书资料");
                if (review is not null)
                {
                    completed.TrySetException(new Exception("Unexpected glossary review"));
                    review.Close();
                }
                if (State(materialId) == "完成") completed.TrySetResult();
            };
            poll.Start();
            releaseFirst.TrySetResult();
            try { WaitForTask(completed.Task); }
            finally { poll.Stop(); }
            Require(State(firstId) == "完成" && State(translationId) == "完成" &&
                State(holdId) == "已暂停" && observed.SequenceEqual(["fr", "de", "glossary:de"]),
                "confirmed jobs dispatch in FIFO order, skipping paused and deleted rows");
            Require(store.ReadEdition(b.Id, "de").Count == 3 &&
                store.ReadSetting<JsonElement>($"material:{b.Id}:de").GetProperty("Glossary").GetString()!.Contains("Aster"),
                "both the waiting translation and saved glossary were committed to the original book and language");
            Require(store.ReadEdition(b.Id,"de").All(pair=>pair.Value.SavedAt == beforeGlossary[pair.Key].SavedAt),
                "saving a glossary never edits the draft");

            var paragraphs=b.Chapters[0].Paragraphs;
            store.FocusChange(b.Id,"de",[new(paragraphs[0],FocusAction.Review),new(paragraphs[1],FocusAction.Keep)]);
            var before=store.ReadEdition(b.Id,"de");
            Call(typeof(MainWindow),window,"OpenDocument",b,"de");
            Call(typeof(MainWindow),window,"RefreshAfterJob",b,"de");
            WithDialogs(new Dictionary<string,Action<Window>>
            {
                ["确认翻译范围"]=modal=>
                {
                    var options=Descendants<CheckBox>(modal).ToArray();
                    Require(options.Length==3 && options[0].IsChecked==true && options.Skip(1).All(box=>box.IsChecked==false),"reviewed and kept protected");
                    foreach(var opt in options.Skip(1))
                    {
                        opt.IsChecked=true;
                        opt.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    FindButton(modal,"开始 · 3 段").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            },Get<Button>(window,"TranslateSelectionButton"));
            Until(()=>observed.Count==4 && workField.GetValue(window)==null);
            Require(paragraphs.All(p=>store.FocusRead(b.Id,"de",p.Id) is {Current:{} current,Note.Candidate:not null}
                && current.SavedAt==before[p.Id].SavedAt && current.Origin==before[p.Id].Origin),"05 explicit rework never overwrites");
            var throttledId = Guid.NewGuid().ToString("N");
            var afterThrottleId = Guid.NewGuid().ToString("N");
            Submit(Job(throttledId, a, "ja"), Job(afterThrottleId, b, "pt"));
            Until(() => State(throttledId) == "已暂停" && State(afterThrottleId) == "完成" && workField.GetValue(window) is null);
            window.Close();
            window = new MainWindow();
            window.Show();
            Get<RadioButton>(window, "TasksTab").IsChecked = true;
            jobsControl = Get<ListBox>(window, "Jobs");
            Pump();
            Require(State(throttledId) == "已暂停" && State(holdId) == "已暂停" && State(afterThrottleId) == "完成" &&
                observed.Count(s => s == "pt") == 1, "throttling never stops independent work or resumes paused rows");

            var multiPath=Path.Combine(root,"scope.epub");
            WriteSpeedBook(multiPath,"scope",4,3,bound:false);
            var scopeBook=store.ImportBook(multiPath);
            Call(typeof(MainWindow),window,"OpenDocument",scopeBook,"es");
            Pump();
            var nav=Get<ListBox>(window,"DirectoryRows");
            Get<Button>(window,"Multi").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Call(typeof(MainWindow),window,"ChooseEntry",nav.Items[1],false);
            Call(typeof(MainWindow),window,"ChooseEntry",nav.Items[2],true);
            WithDialogs(new Dictionary<string,Action<Window>>
            {
                ["确认翻译范围"]=modal=>FindButton(modal,"开始 · 6 段").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))
            },Get<Button>(window,"TranslateSelectionButton"));
            Until(()=>observed.Contains("es") && workField.GetValue(window)==null);
            var savedScope=store.ReadEdition(scopeBook.Id,"es");
            Require(savedScope.Count==6 && scopeBook.Chapters.Skip(1).Take(2).SelectMany(ch=>ch.Paragraphs).All(p=>savedScope.ContainsKey(p.Id)),
                "03 only selected two chapters changed");

            Call(typeof(MainWindow),window,"ChooseEntry",nav.Items[2],false);
            Call(typeof(MainWindow),window,"ToggleMulti",window,new RoutedEventArgs());
            Call(typeof(MainWindow),window,"ChooseEntry",nav.Items[1],false);
            Get<Button>(window,"ParagraphSwitch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Get<Button>(window,"TranslateSelectionButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var idToCheck=scopeBook.Chapters[1].Paragraphs[0].Id;
            Until(()=>store.FocusRead(scopeBook.Id,"es",idToCheck).Note.Candidate!=null && workField.GetValue(window)==null);
            Require(store.FocusRead(scopeBook.Id,"es",idToCheck).Note.Candidate!.AlternativeStyles?.Count==3,"single paragraph retranslation keeps three styles");

            var postBook = Fixture("after");
            Call(typeof(MainWindow),window,"OpenDocument",postBook,"de");
            var auto = Job(Guid.NewGuid().ToString("N"),postBook,"de");
            jobType.GetProperty("Recipe")!.SetValue(auto,new PreparationRecipe(AnalyzeStyle:false,Review:false){AfterTranslation=true});
            var startCount = observed.Count;
            Submit(auto);
            Until(()=>Jobs().Any(j=>j.GetProperty("BookId").GetString()==postBook.Id &&
                j.GetProperty("MaterialsOnly").GetBoolean() && j.GetProperty("State").GetString()=="完成") && workField.GetValue(window)==null);
            Require(observed.Skip(startCount).SequenceEqual(["de","glossary:de"]),"one automatic glossary follows completed translation");
            Get<RadioButton>(window,"MaterialsTab").IsChecked=true;
            Pump();
            var apply = Get<Button>(window,"ApplyAllMaterialsButton");
            Require(apply.IsEnabled && store.ReadEdition(postBook.Id,"de").Values.All(p=>string.Concat(p.TextRuns).Contains("Aster")),
                "automatic glossary saved without changing translated text");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var revised = store.ReadEdition(postBook.Id,"de");
            Require(revised.Count == 3 && revised.Values.All(p=>string.Concat(p.TextRuns).Contains("Astrid")),"apply saved mappings to all paragraphs");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(store.ReadEdition(postBook.Id,"de").All(pair=>pair.Value.SavedAt==revised[pair.Key].SavedAt),"repeat application is a no-op");
            Get<RadioButton>(window,"WorkbenchTab").IsChecked=true;
            Pump();
            var lines=Get<ListBox>(window,"PaperRows");
            Get<ComboBox>(window,"Filters").SelectedIndex=0;
            Get<Button>(window,"ChapterSwitch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            var second=lines.Items[1];
            lines.ScrollIntoView(second);
            Pump();
            var keep=Descendants<Button>(lines).Single(button=>ReferenceEquals(button.DataContext,second)&&Equals(button.Content,"保留原文"));
            keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var kept=store.ReadEdition(postBook.Id,"de");
            var keptId=postBook.Chapters[0].Paragraphs[1].Id;
            Require(kept[keptId].Origin=="keep-source" && revised.Where(p=>p.Key!=keptId).All(p=>kept[p.Key].SavedAt==p.Value.SavedAt),
                "inline keep changes just the clicked paragraph");
            var oldBook = Fixture("legacy");
            var legacyTerms = Enumerable.Range(0,100).Select(i=>new {
                Category="名称", Source=i==0 ? "Aster" : "Citation"+i, Target=i==0?"Astrid":"Name"+i,
                Subtype=i==0?"人物":"书刊与作品",
                Reviewed=true, Pinned=i==1, Count=i==0 ? 3 : 1
            }).ToArray();
            store.SaveBookMaterial(oldBook,"de",new {Glossary="",Voice="",Terms=legacyTerms});
            Call(typeof(MainWindow),window,"OpenDocument",oldBook,"de");
            Get<RadioButton>(window,"MaterialsTab").IsChecked=true;
            Pump();
            var compact=Get<Button>(window,"CompactMaterialsButton");
            var materialRows=Get<ListBox>(window,"MaterialTerms");
            window.Width=1340; window.Height=835; Pump();
            Until(()=>Get<TextBlock>(window,"SheetOriginal").Text.Contains("Aster"));
            if (Environment.GetEnvironmentVariable("VERSO_SHEET_CAPTURE") is {} path) Screenshot(window,path);
            var search=Get<TextBox>(window,"TermSearch");
            search.Text="Aster";
            Require(materialRows.Items.Count==1 && Get<TextBlock>(window,"SheetWord").Text=="Aster","glossary search and detail");
            search.Clear();
            Get<Button>(window,"IgnoreOne").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(Get<Button>(window,"UndoSheet").IsEnabled,"undo available after ignore");
            Get<Button>(window,"UndoSheet").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(materialRows.Items.Count==100 && !Get<Button>(window,"UndoSheet").IsEnabled,"undo restores previous entries");
            var categories=Get<StackPanel>(window,"SheetCategories");
            void FilterPeople()=>((RadioButton)categories.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            FilterPeople();
            var keepCategory=Get<Button>(window,"KeepCategory");
            Require(materialRows.Items.Count==1 && keepCategory.IsVisible,"filter by person");
            foreach(var label in new[]{"整类保留原文","恢复整类翻译"})
            {
                WithDialogs(new Dictionary<string,Action<Window>>{
                    [label]=modal=>FindButton(modal,label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent))
                },keepCategory);
                var rules=store.ReadSetting<JsonElement>($"material:{oldBook.Id}:de").GetProperty("Glossary").GetString()!;
                Require(rules.Contains(label=="整类保留原文"?"Aster → Aster":"Aster → Astrid")&&rules.Contains("Citation1 → Name1"),
                    "category retention and restoration are isolated");
            }
            FilterPeople();
            search.Text="Citation9";
            var selectAll=Get<CheckBox>(window,"SelectSheet");
            selectAll.IsChecked=true;
            selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            WithDialogs(new Dictionary<string,Action<Window>> {
                ["移除所选条目"]=modal=>FindButton(modal,"移除条目").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))
            },Get<Button>(window,"DeleteSheetSelection"));
            search.Clear();
            Require(materialRows.Items.Count==89,"remove only the 11 checked matches");
            Get<Button>(window,"UndoSheet").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(compact.IsVisible && materialRows.Items.Count==100,"legacy compaction available");
            compact.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(()=>compact.IsEnabled);
            Require(materialRows.Items.Count==2 && store.ReadSetting<JsonElement>($"material:{oldBook.Id}:de")
                .GetProperty("Terms").GetArrayLength()==100, "local compaction retains repeated names and pinned edits without deletion");
            compact.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(materialRows.Items.Count==100 && observed.Count==startCount+2,"restore the full legacy glossary without network calls");
            Call(typeof(MainWindow),window,"OpenDocument",a,"ja");
            Require(store.FocusRead(a.Id,"ja",a.Chapters[0].Paragraphs[0].Id).Note.Error!=null,"failed request marked");
            Call(typeof(MainWindow),window,"SetQueuePaused",true);
            if (Get<ListBox>(window,"PaperRows").Items.Count!=1)
                Get<Button>(window,"ParagraphSwitch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Get<Button>(window,"TranslateSelectionButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Until(()=>observed.Count(s=>s=="ja")==2 && workField.GetValue(window)==null);
            Require(store.ReadEdition(a.Id,"ja").Count==1 && store.FocusRead(a.Id,"ja",a.Chapters[0].Paragraphs[0].Id).Note.Error==null &&
                store.ReadSetting<bool>("job-queue-paused"),"06 retry clears only one error without releasing paused queue");

            void Select(string id)
            {
                jobsControl.SelectedItems.Clear();
                jobsControl.SelectedItems.Add(jobsControl.Items.Cast<object>().Single(row => (string)jobType.GetProperty("Id")!.GetValue(row)! == id));
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Queue fixture: " + ex + "\nCalls: " + string.Join(", ", observed) +
                "\nJobs: " + JsonSerializer.Serialize(Jobs().ToArray().Select(j => new { Language = j.GetProperty("Language").GetString(), State = j.GetProperty("State").GetString(), Note = j.GetProperty("Note").GetString() })));
            throw;
        }
        finally
        {
            if (workField.GetValue(window) is CancellationTokenSource work)
            {
                work.Cancel();
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += (_, _) => { if (workField.GetValue(window) is null) stopped.TrySetResult(); };
                timer.Start();
                try { WaitForTask(stopped.Task); }
                finally { timer.Stop(); }
            }
            timeout.Cancel();
            releaseFirst.TrySetCanceled();
            try { serving.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            window.Close();
            SynchronizationContext.SetSynchronizationContext(context);
            Environment.SetEnvironmentVariable("VERSO_DATA_DIRECTORY", previous);
        }

        static void Until(Func<bool> check)
        {
            if (check()) return;
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => { if (check()) complete.TrySetResult(); };
            timer.Start();
            try { WaitForTask(complete.Task); }
            finally { timer.Stop(); }
        }

        void WithDialogs(Dictionary<string, Action<Window>> expected, Button trigger)
        {
            Require(trigger.IsEnabled, $"submission remains available: {trigger.Content}");
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                var modal = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible && expected.ContainsKey(w.Title));
                if (modal is null) return;
                if (modal.Title == "翻译设置" || modal.Title == "AI 编写／修订词汇表")
                {
                    var model = Descendants<System.Windows.Controls.Primitives.Popup>(modal).Where(p=>p.Child is Border && p.PlacementTarget is Button).SelectMany(p=>Descendants<ComboBox>(p.Child)).Single(c => AutomationProperties.GetName(c) == "模型");
                    if (!model.Items.OfType<ProviderModel>().Any(item => item.Id == "extra-model")) return;
                    Require(!model.IsEditable && Equals(model.SelectedValue, "fixture-model"),
                        "model choices come from the selected provider's actual catalog and retain the configured model");
                }
                var action = expected[modal.Title];
                expected.Remove(modal.Title);
                action(modal);
                if (expected.Count == 0) done.TrySetResult();
            };
            try
            {
                timer.Start();
                trigger.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitForTask(done.Task);
                Pump();
            }
            finally { timer.Stop(); }
        }

        BookDocument Fixture(string name)
        {
            var file = Path.Combine(root, $"queued-{name}.epub");
            WriteSpeedBook(file, name, 1, 3, bound: false);
            return store.ImportBook(file);
        }

        object Job(string id, BookDocument book, string target) => Activator.CreateInstance(jobType, id, book.Id, book.Title,
            target, route, book.Chapters.SelectMany(ch => ch.Paragraphs).Select(p => p.Id).ToArray(),
            book.Chapters.Select(ch => ch.Id).ToArray(), "等待", 0, DateTimeOffset.UtcNow, "", null, 0, 0)!;

        void Submit(params object[] jobs)
        {
            var data = Array.CreateInstance(jobType, jobs.Length);
            for (var index = 0; index < jobs.Length; index++) data.SetValue(jobs[index], index);
            Call(typeof(MainWindow), window, "SubmitJobs", data, false);
        }

        JsonElement.ArrayEnumerator Jobs() => store.ReadSetting<JsonElement>("jobs").EnumerateArray();
        string? State(string id) => Jobs().FirstOrDefault(j => j.GetProperty("Id").GetString() == id) is
            { ValueKind: JsonValueKind.Object } row ? row.GetProperty("State").GetString() : null;

        async Task Serve(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var request = await ReadLine(stream, timeout.Token);
                if (request.StartsWith("GET ", StringComparison.Ordinal))
                {
                    while ((await ReadLine(stream, timeout.Token)).Length > 0) { }
                    await Respond(stream, "200 OK", """{"data":[{"id":"fixture-model"},{"id":"extra-model"}]}"""u8.ToArray(), timeout.Token);
                    return;
                }
                using var message = await ReadPrompt(stream, timeout.Token);
                var prompt = message.RootElement;
                var lang = prompt.GetProperty("targetLanguage").GetString()!;
                string output;
                if (prompt.TryGetProperty("passage", out _))
                {
                    Require(prompt.GetProperty("categories").GetString() == "All", "automatic glossary audits all three categories");
                    observed.Enqueue("glossary:" + lang);
                    output = """{"entries":[{"category":"name","source":"Aster","target":"Astrid","note":"Protagonist"}]}""";
                }
                else
                {
                    observed.Enqueue(lang);
                    if (lang == "ja" && observed.Count(s=>s=="ja")==1)
                    {
                        await Respond(stream, "429 Too Many Requests", """{"error":{"code":"rate_limit"}}"""u8.ToArray(), timeout.Token);
                        return;
                    }
                    if (lang == "fr")
                    {
                        started.TrySetResult();
                        await releaseFirst.Task.WaitAsync(timeout.Token);
                    }
                    var items = prompt.GetProperty("items").EnumerateArray().Select(item =>
                        new { id = item.GetProperty("id").GetString(), text = "Aster relut la lettre avant de reprendre le chemin de la gare.", natural="Aster volvió a leer la carta antes de dirigirse a la estación.", literary="Aster releyó la carta antes de retomar el camino de la estación." });
                    output = JsonSerializer.Serialize(new { items });
                }
                await Respond(stream, "200 OK", JsonSerializer.SerializeToUtf8Bytes(new
                {
                    choices = new[] { new { message = new { content = output }, finish_reason = "stop" } }
                }), timeout.Token);
            }
        }
    }
}
