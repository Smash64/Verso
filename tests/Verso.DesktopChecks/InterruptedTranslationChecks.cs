using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void CheckInterruptedTranslation(MainWindow window, LocalStore store, BookDocument book)
    {
        var chosen = book.Chapters[0].Paragraphs.Take(2).ToArray();
        var allJobIds = new HashSet<string>(StringComparer.Ordinal);
        var jobType = typeof(MainWindow).GetNestedType("VerseJob", BindingFlags.NonPublic)!;
        var modelType = typeof(MainWindow).GetNestedType("Propagation", BindingFlags.NonPublic)!;
        var live = (IList)typeof(MainWindow).GetField("jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var jobIdProperty = jobType.GetProperty("Id")!;
        var stateProperty = jobType.GetProperty("State")!;
        var doneProperty = jobType.GetProperty("Done")!;
        var preferencesField = typeof(MainWindow).GetField("preferences", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var priorJobs=live.Cast<object>().ToArray();
        var originalPreferences = preferencesField.GetValue(window);
        try
        {
            CheckFailure("es", quota: true, fromWorkbench: true);
            CheckFailure("sv", quota: false);
        }
        finally
        {
            preferencesField.SetValue(window, originalPreferences);
            allJobIds.UnionWith(live.Cast<object>().Select(j=>(string)jobIdProperty.GetValue(j)!).Except(priorJobs.Select(j=>(string)jobIdProperty.GetValue(j)!)));
            store.DeleteTasks(allJobIds);
            for (var index = live.Count - 1; index >= 0; index--)
                if (jobIdProperty.GetValue(live[index]) is string id && allJobIds.Contains(id)) live.RemoveAt(index);
            Call(typeof(MainWindow), window, "RefreshJobs", new object[] { null! });
        }

        void CheckFailure(string language, bool quota, bool fromWorkbench = false)
        {
            var selectedChapter = book.Chapters[0] with { Paragraphs = chosen };
            var splitBook = book with { Chapters =
                [selectedChapter, new BookChapter("excluded", "Excluded", book.Chapters[0].Paragraphs.Skip(2).ToArray())] };
            store.SaveSetting("material:" + book.Id + ":" + language,
                new { Glossary = "ville → township", Voice = "Keep the voice of a restrained narrator.", Enabled = true });
            Call(typeof(MainWindow), window, "OpenDocument", splitBook, language);
            Pump();
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var address = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
            var jobId = Guid.NewGuid().ToString("N");
            allJobIds.Add(jobId);
            var selection = Activator.CreateInstance(modelType, "custom", "fixture", address, "", null)!;
            var job = Activator.CreateInstance(jobType, jobId, book.Id, book.Title, language, selection,
                chosen.Select(paragraph => paragraph.Id).ToArray(), new[] { selectedChapter.Id }, "等待", 0,
                DateTimeOffset.Now, "", null, 0, 0)!;
            live.Add(job);
            RunJob(job);
            Require(CurrentJob() is { } stopped && (string)stateProperty.GetValue(stopped)! == (quota ? "已暂停" : "待重试") &&
                (int)doneProperty.GetValue(stopped)! == 1, "interrupted work keeps a resumable task and its confirmed paragraph count");
            Get<RadioButton>(window, "LibraryTab").IsChecked = true;
            var bookRow = Get<ListBox>(window, "Books").Items.Cast<object>().Single(row =>
                (string)row.GetType().GetProperty("Id")!.GetValue(row)! == book.Id);
            Require((string)bookRow.GetType().GetProperty("State")!.GetValue(bookRow)! == (quota ? "已暂停" : "待重试"),
                "the library reflects the actual job interruption state");
            Get<RadioButton>(window, "WorkbenchTab").IsChecked = true;
            var reopened = new LocalStore(store.DataDirectory);
            Require(reopened.ReadEdition(book.Id, language)[chosen[0].Id].Text == "A saved opening." &&
                reopened.FocusRead(book.Id,language,chosen[1].Id).Note.Candidate?.Text ==
                "A reply whose inline structure needs review.", "completed draft and review-only candidate survive interruption on disk");
            store.FocusChange(book.Id,language,[new(chosen[1],FocusAction.Discard)]);
            Call(typeof(MainWindow),window,"RefreshAfterJob",splitBook,language);
            if (fromWorkbench) ResumeFromWorkbench();
            else RunJob(CurrentJob(), resume: true);
            Require((string)stateProperty.GetValue(CurrentJob())! == "完成" &&
                reopened.ReadEdition(book.Id, language).Count == 2 && reopened.ReadHistory(book.Id, language, chosen[0].Id).Count == 1,
                "resume saves only unfinished paragraphs inside the selected chapter and leaves the earlier revision unchanged");

            object CurrentJob() => live.Cast<object>().Single(item => (string)jobIdProperty.GetValue(item)! == jobId);

            void ResumeFromWorkbench()
            {
                var settings = new JsonObject
                {
                    ["SelectedService"] = "custom",
                    ["Profiles"] = new JsonObject { ["custom"] = new JsonObject
                        { ["Model"] = "fixture", ["Endpoint"] = address, ["Executable"] = "" } }
                };
                preferencesField.SetValue(window, settings.Deserialize(preferencesField.FieldType));
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                var clicked = false;
                timer.Tick += (_, _) =>
                {
                    var confirmation = Application.Current.Windows.OfType<Window>().FirstOrDefault(candidate =>
                        candidate != window && candidate.IsVisible && candidate.Title == "确认翻译范围");
                    if (!clicked && confirmation is not null)
                    {
                        Require(Descendants<CheckBox>(confirmation).Count(cb=>cb.IsChecked==true)==1,
                            "the workbench confirmation counts only the one remaining paragraph");
                        clicked = true;
                        FindButton(confirmation, "开始 · 1 段").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    if ((string)stateProperty.GetValue(CurrentJob())! == "完成") completed.TrySetResult();
                };
                var request = Task.Run(() => ServeRequest(3));
                using var cancelled = timeout.Token.Register(() => completed.TrySetCanceled(timeout.Token));
                timer.Start();
                try
                {
                    Get<Button>(window,"TranslateSelectionButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    WaitForTask(Task.WhenAll(completed.Task, request));
                    Require(clicked, "workbench action used translation confirmation");
                }
                finally { timer.Stop(); }
            }

            void RunJob(object jobToRun, bool resume = false)
            {
                var requests = Task.Run(async () =>
                {
                    if (resume) await ServeRequest(3);
                    else
                    {
                        await ServeRequest(1);
                        await ServeRequest(2);
                    }
                });
                var batch = Array.CreateInstance(jobType, 1);
                batch.SetValue(jobToRun, 0);
                WaitForTask((Task)Call(typeof(MainWindow), window, "RunBatchAsync", batch)!);
                requests.GetAwaiter().GetResult();
            }

            async Task ServeRequest(int step)
            {
                using var client = await server.AcceptTcpClientAsync(timeout.Token);
                using var stream = client.GetStream();
                using var message = await ReadPrompt(stream, timeout.Token);
                var items = message.RootElement.GetProperty("items").EnumerateArray().ToArray();
                Require(items.Length == (step == 1 ? 2 : 1), "only the unfinished paragraph is retried or resumed");
                if (step != 1)
                {
                    Require(items[0].GetProperty("source").GetString() == chosen[1].TranslationSource,
                        "interruption and user resume both retain the same unfinished paragraph");
                    Require(store.ReadEdition(book.Id, language).Count == 1 && window.Dispatcher.Invoke(() =>
                            WorkText(window).Text == "A saved opening."),
                        "first paragraph is already on disk and visible while the next request is in flight");
                    if (step == 3)
                        Require(message.RootElement.GetProperty("previousTranslation").GetString() == "A saved opening." &&
                            message.RootElement.GetProperty("glossary").GetString()!.Contains("township") &&
                            message.RootElement.GetProperty("styleProfile").GetString()!.Contains("restrained narrator"),
                            "resume preserves the book glossary, voice and the preceding saved translation as bounded context");
                }

                if (step == 2)
                {
                    if (quota)
                        await Respond(stream, "429 Too Many Requests", Encoding.UTF8.GetBytes(
                            """{"error":{"code":"insufficient_quota"}}"""), timeout.Token);
                    else
                        await Respond(stream, "200 OK", Encoding.UTF8.GetBytes("{\"choices\":["), timeout.Token, extraLength: 999);
                    return;
                }

                var results = items.Select((item, index) => new
                {
                    id = item.GetProperty("id").GetString(),
                    text = step == 1 ? (index == 0 ? "A saved opening." : "A reply whose inline structure needs review.") :
                        "A completed passage." + string.Concat(Regex.Matches(chosen[1].TranslationSource, "⟦R[0-9]+⟧")
                            .Select(match => match.Value + " Revised."))
                });
                var content = JsonSerializer.Serialize(new { items = results });
                var reply = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    choices = new[] { new { message = new { content }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 100, completion_tokens = 20 }
                });
                await Respond(stream, "200 OK", reply, timeout.Token);
            }
        }

    }

    private static async Task<JsonDocument> ReadPrompt(NetworkStream stream, CancellationToken cancellationToken)
    {
        string line;
        int? length = null;
        while ((line = await ReadLine(stream, cancellationToken)).Length > 0)
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(line[(line.IndexOf(':') + 1)..]);
        using var payload = new MemoryStream();
        if (length is int count)
        {
            var body = new byte[count];
            await stream.ReadExactlyAsync(body, cancellationToken);
            await payload.WriteAsync(body, cancellationToken);
        }
        else
        {
            while ((count = Convert.ToInt32(await ReadLine(stream, cancellationToken), 16)) > 0)
            {
                var chunk = new byte[count];
                await stream.ReadExactlyAsync(chunk, cancellationToken);
                await payload.WriteAsync(chunk, cancellationToken);
                await ReadLine(stream, cancellationToken);
            }
            await ReadLine(stream, cancellationToken);
        }
        using var envelope = JsonDocument.Parse(payload.ToArray());
        return JsonDocument.Parse(envelope.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
    }

    private static async Task<string> ReadLine(NetworkStream stream, CancellationToken cancellationToken)
    {
        var result = new StringBuilder();
        var next = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(next, cancellationToken);
            if (next[0] == '\n') return result.ToString().TrimEnd('\r');
            result.Append((char)next[0]);
        }
    }

    private static async Task Respond(NetworkStream stream, string status, byte[] body, CancellationToken cancellationToken, int extraLength = 0)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length + extraLength}\r\nConnection: close\r\n\r\n"), cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }
}
