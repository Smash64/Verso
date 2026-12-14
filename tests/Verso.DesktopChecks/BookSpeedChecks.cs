using System.Collections;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Verso.App;
using Verso.Core;

internal static partial class Program
{
    private static void MeasureBooks(string root, string data, Application application)
    {
        var store = new LocalStore(data);
        var window = new MainWindow();
        window.Show();
        Pump();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            Run("warmup", 2, 3, 0);
            foreach (var (name, chapters, paragraphs) in new[] { ("novel", 12, 25), ("single", 1, 45) })
                for (var repeat = 1; repeat <= 3; repeat++)
                    Run(name, chapters, paragraphs, repeat);
            Run("bound", 9, 12, 0, bound: true);
            Run("resume", 12, 12, 0, interrupt: true);
        }
        finally { application.Shutdown(); }

        void Run(string name, int chapters, int paragraphs, int repeat, bool interrupt = false, bool bound = false)
        {
            var stamp = $"{name}-{repeat}";
            var path = Path.Combine(root, stamp + ".epub");
            WriteSpeedBook(path, stamp, chapters, paragraphs, bound);
            var book = store.ImportBook(path);
            var rows = book.Chapters.SelectMany(ch => ch.Paragraphs).ToArray();
            Require(rows.Length == chapters * (paragraphs + (bound ? 1 : 0)) && (!bound || book.Chapters.Count == 1), "synthetic spine and paragraph count");

            using var model = new TcpListener(IPAddress.Loopback, 0);
            model.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var watch = new Stopwatch();
            var sync = new object();
            int calls = 0, preparation = 0, flying = 0, peak = 0, bodyPeak = 0, headingsWithContext = 0;
            long firstBody = -1, lastReply = 0;
            var alreadySent = new HashSet<string>(StringComparer.Ordinal);
            var firstThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var throttled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resuming = false;
            var resumedPeak = 0;
            var accept = Task.Run(async () =>
            {
                var serving = new List<Task>();
                try
                {
                    while (true)
                        serving.Add(Serve(await model.AcceptTcpClientAsync(deadline.Token)));
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                finally { await Task.WhenAll(serving); }
            });
            var jobType = typeof(MainWindow).GetNestedType("VerseJob", BindingFlags.NonPublic)!;
            var modelType = typeof(MainWindow).GetNestedType("Propagation", BindingFlags.NonPublic)!;
            var live = (IList)typeof(MainWindow).GetField("jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var route = Activator.CreateInstance(modelType, "custom", "fixture", $"http://127.0.0.1:{((IPEndPoint)model.LocalEndpoint).Port}/", "", null);
            var job = Activator.CreateInstance(jobType, Guid.NewGuid().ToString("N"), book.Id, book.Title, "zh-Hans", route,
                rows.Select(p => p.Id).ToArray(), book.Chapters.Select(ch => ch.Id).ToArray(), "等待", 0, DateTimeOffset.Now, "", null, 0, 0)!;
            jobType.GetProperty("Recipe")!.SetValue(job, new PreparationRecipe(Review: false, Depth: 2));
            live.Add(job);
            var batch = Array.CreateInstance(jobType, 1);
            batch.SetValue(job, 0);
            watch.Start();
            try
            {
                WaitForTask((Task)Call(typeof(MainWindow), window, "RunBatchAsync", batch)!);
                if (name == "warmup")
                {
                    var prior = preparation;
                    var checkpointType = typeof(MainWindow).GetNestedType("PreparationProgress", BindingFlags.NonPublic)!;
                    var progress = JsonSerializer.Deserialize("{}", checkpointType)!;
                    var recipe = jobType.GetProperty("Recipe")!.GetValue(job);
                    var reuse = (Task)Call(typeof(MainWindow), window, "PrepareMaterialAsync",
                        book, "zh-Hans", book.Chapters, route!, recipe!, progress, null!, deadline.Token, false, false)!;
                    WaitForTask(reuse);
                    Require(preparation == prior, "auto preparation reuses saved terms and style without a new provider call");
                    Console.WriteLine("Warm material cache: 0 extra model calls.");
                }
                if (interrupt)
                {
                    var stored = store.ReadSetting<JsonElement>("jobs").EnumerateArray().Single(j =>
                        j.GetProperty("Id").GetString() == (string)jobType.GetProperty("Id")!.GetValue(job)!);
                    var partial = new LocalStore(store.DataDirectory).ReadEdition(book.Id, "zh-Hans");
                    Require(stored.GetProperty("State").GetString() == "已暂停" && stored.GetProperty("Throttled").GetBoolean() &&
                        partial.Count > 0 && partial.Count < rows.Length && calls == 3, "a throttle stops new work and checkpoints the other two replies");
                    var restored = stored.Deserialize(jobType)!;
                    batch.SetValue(restored, 0);
                    lock (sync) resuming = true;
                    WaitForTask((Task)Call(typeof(MainWindow), window, "RunBatchAsync", batch)!);
                    Require(resumedPeak == 1 && partial.Keys.All(id => store.ReadHistory(book.Id, "zh-Hans", id).Count == 1),
                        "a restored throttled job resumes serially and preserves existing revisions");
                    Console.WriteLine($"Throttle recovery: checkpointed {partial.Count}/{rows.Length}, resumed peak {resumedPeak}.");
                }
            }
            finally { watch.Stop(); deadline.Cancel(); accept.GetAwaiter().GetResult(); }
            var saved = store.ReadEdition(book.Id, "zh-Hans");
            Require(saved.Count == rows.Length && alreadySent.Count == rows.Length && rows.All(p =>
                saved[p.Id].Text.Contains(p.Text.Split(' ')[0], StringComparison.Ordinal) &&
                saved[p.Id].Text.Contains("阿斯特") && saved[p.Id].TextRuns.Count == p.TextRuns.Count),
                "all unique paragraphs, name renderings and inline runs persisted in source order");
            if (bound) Require(bodyPeak > 1 && headingsWithContext == chapters - 1, "a single spine file with navigable chapters retains its boundary context and gains parallel requests");
            if (chapters == 1) Require(bodyPeak == 1, "continuous prose with no chapter landmarks stays in reading order");
            Console.WriteLine($"{stamp} rows={rows.Length} totalMs={watch.ElapsedMilliseconds} toBodyMs={firstBody} afterLastReplyMs={watch.ElapsedMilliseconds-lastReply} prepCalls={preparation} bodyCalls={calls} peak={peak} bodyPeak={bodyPeak}");

            async Task Serve(TcpClient connection)
            {
                using (connection)
                {
                    var stream = connection.GetStream();
                    using var message = await ReadPrompt(stream, deadline.Token);
                    var prompt = message.RootElement;
                    var body = prompt.TryGetProperty("items", out var items);
                    int attempt;
                    bool firstAttempt;
                    lock (sync)
                    {
                        peak = Math.Max(peak, ++flying);
                        if (body) { if (firstBody < 0) firstBody = watch.ElapsedMilliseconds; calls++; bodyPeak = Math.Max(bodyPeak, flying); }
                        else preparation++;
                        attempt = calls;
                        firstAttempt = interrupt && body && !resuming;
                        if (resuming && body) resumedPeak = Math.Max(resumedPeak, flying);
                        if (firstAttempt && calls == 3) firstThree.TrySetResult();
                    }
                    try
                    {
                        if (firstAttempt)
                        {
                            await firstThree.Task.WaitAsync(deadline.Token);
                            if (attempt == 1)
                            {
                                await Respond(stream, "429 Too Many Requests", "{\"error\":{\"code\":\"rate_limit\"}}"u8.ToArray(), deadline.Token);
                                throttled.TrySetResult();
                                return;
                            }
                            await throttled.Task.WaitAsync(deadline.Token);
                            await Task.Delay(90, deadline.Token);
                        }
                        string response;
                        if (body)
                        {
                            Require(prompt.GetProperty("glossary").GetString()!.Contains("阿斯特") &&
                                prompt.GetProperty("styleProfile").GetString()!.Contains("克制"), "body waits for approved terminology and voice");
                            var result = items.EnumerateArray().Select(item =>
                            {
                                var text = item.GetProperty("source").GetString()!;
                                var key = text.Split(' ')[0];
                                lock (sync) Require(alreadySent.Add(key), "no duplicated translated paragraph");
                                if (bound && key.EndsWith(".0") && key != "1.0")
                                {
                                    var context = prompt.TryGetProperty("sections", out var sections) ? sections.EnumerateArray().Single(s =>
                                        s.GetProperty("id").GetInt32() == item.GetProperty("section").GetInt32()) : prompt;
                                    Require(context.GetProperty("previousSource").GetString()!.Contains("familiar route"), "inner chapter opening has preceding original prose");
                                    lock (sync) headingsWithContext++;
                                }
                                var markers = string.Concat(Regex.Matches(text, "⟦R[0-9]+⟧").Select(m => m.Value + "段"));
                                return new { id = item.GetProperty("id").GetString(), text = key + " 阿斯特在车站重读了来信，决定沿着河岸回家。" + markers };
                            }).ToArray();
                            response = JsonSerializer.Serialize(new { items = result });
                        }
                        else response = prompt.TryGetProperty("passage", out _) ?
                            """{"entries":[{"category":"name","source":"Aster","target":"阿斯特","note":"protagonist"}]}""" :
                            """{"summary":"保持叙述者克制的口吻。","tone":"克制"}""";
                        await Task.Delay(90, deadline.Token);
                        var envelope = JsonSerializer.SerializeToUtf8Bytes(new { choices = new[] { new { message = new { content = response }, finish_reason = "stop" } } });
                        await Respond(stream, "200 OK", envelope, deadline.Token);
                    }
                    finally { lock (sync) { flying--; lastReply = watch.ElapsedMilliseconds; } }
                }
            }
        }
    }

    private static void WriteSpeedBook(string path, string identifier, int chapters, int paragraphs, bool bound)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Write(string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }
        Write("mimetype", "application/epub+zip");
        Write("META-INF/container.xml", """<container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0"><rootfiles><rootfile full-path="book.opf" media-type="application/oebps-package+xml"/></rootfiles></container>""");
        var manifest = new StringBuilder();
        var spine = new StringBuilder();
        var combined = new StringBuilder();
        var links = new StringBuilder();
        for (var ch = 1; ch <= chapters; ch++)
        {
            if (!bound || ch == 1)
            {
                manifest.Append($"<item id='c{ch}' href='c{ch}.xhtml' media-type='application/xhtml+xml'/>");
                spine.Append($"<itemref idref='c{ch}'/>");
            }
            var body = new StringBuilder();
            for (var n = 1; n <= paragraphs; n++)
            {
                body.Append($"<p>{ch}.{n} At the station, {(n % 5 == 0 ? "<em>Aster</em>" : "Aster")} opened the letter. ");
                for (var line = 0; line < 3 + n % 3; line++)
                    body.Append("The river looked different in the evening light, and she traced the familiar route on the map before setting off. ");
                body.Append("</p>");
            }
            if (bound)
            {
                combined.Append($"<h2 id='part{ch}'>{ch}.0 Aster by the river</h2>").Append(body);
                links.Append($"<li><a href='c1.xhtml#part{ch}'>Chapter {ch}</a></li>");
            }
            else Write($"c{ch}.xhtml", $"<html xmlns='http://www.w3.org/1999/xhtml'><head><title>Chapter {ch}</title></head><body>{body}</body></html>");
        }
        if (bound)
        {
            Write("c1.xhtml", $"<html xmlns='http://www.w3.org/1999/xhtml'><head><title>Collected chapters</title></head><body>{combined}</body></html>");
            manifest.Append("<item id='nav' href='nav.xhtml' media-type='application/xhtml+xml' properties='nav'/>");
            Write("nav.xhtml", $"<html xmlns='http://www.w3.org/1999/xhtml' xmlns:epub='http://www.idpf.org/2007/ops'><head><title>Contents</title></head><body><nav epub:type='toc'><ol>{links}</ol></nav></body></html>");
        }
        Write("book.opf", $"<package xmlns='http://www.idpf.org/2007/opf' unique-identifier='uid' version='3.0'><metadata xmlns:dc='http://purl.org/dc/elements/1.1/'><dc:title>River letters</dc:title><dc:language>en</dc:language><dc:identifier id='uid'>{identifier}</dc:identifier></metadata><manifest>{manifest}</manifest><spine>{spine}</spine></package>");
    }
}
