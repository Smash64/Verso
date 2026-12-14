using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Verso.Core;
using Verso.Core.Providers;

internal static class BookSchedulingChecks
{
    internal static async Task RunAsync()
    {
        await ContinuityAndAccounting();
        await StopAfterFailure();
        await PauseWithRepliesInFlight();
        await GlossaryReadingOrder();
        await GlossaryRecovery();
        await ConflictRecovery();
        await AdaptivePolicy();
        Console.WriteLine("Book scheduling checks passed: bounded concurrency, context and prompt fidelity, ordered results, selective repair, interruption and durable glossary read-ahead.");
    }

    private static TranslationUnit[] Passages(int sections, int perSection)
    {
        var passage = string.Concat(Enumerable.Repeat(" Aster walked beside the river and listened to the evening train.", 17));
        return Enumerable.Range(0, sections * perSection).Select(i => new TranslationUnit($"paragraph-{i + 1}",
            $"Annabelle 𐐨 中文版本 {i + 1}.{passage} ⟦R1⟧The letter was still unopened.")
        { StartContext = i % perSection == 0 ? new("source-" + i, "seed-" + i, "") { StyleReference = "voice-" + i } : null }).ToArray();
    }

    private static async Task ContinuityAndAccounting()
    {
        var units = Passages(11, 13);
        var glossary = "[名称] Aster → 阿斯特\n[术语] Ann → 安\n[术语] 𐐀 → 字母\n[术语] 版本 → 版次\n" +
            string.Join("\n", Enumerable.Range(0, 700).Select(i => $"OtherItem{i} → 示例{i}"));
        var baseOptions = new TranslationOptions("en", "zh-Hans", glossary, "calm",
            RetryInvalid: true) { PreferredNames = new Dictionary<string, string> { ["Aster"] = "阿斯特" } };
        var serial = await Run(1);
        var parallel = await Run(3);
        static (string, string, bool, bool, string?) Fields(TranslationCandidate c) => (c.Id, c.Text, c.IsComplete, c.FormatValid, c.Issue);
        Check(serial.Candidates.Select(Fields).SequenceEqual(parallel.Candidates.Select(Fields)) &&
            parallel.Candidates.Select(c => c.Id).SequenceEqual(units.Select(u => u.Id)), "book order and candidates match the sequential reference");
        Check(parallel.Requests <= serial.Requests + 2, "chapter boundaries must not double the request count");

        async Task<TranslationRun> Run(int width)
        {
            var active = 0;
            var peak = 0;
            var actualCalls = 0;
            var callbacks = new List<string>();
            var updates = new List<TranslationProgress>();
            var repairCount = 0;
            var run = await TranslationEngine.RunAsync(units, baseOptions with { MaxParallelPassages = width }, TranslationOperation.Translate,
                async (prompt, token) =>
                {
                    var count = Interlocked.Increment(ref active);
                    lock (units) peak = Math.Max(peak, count);
                    Interlocked.Increment(ref actualCalls);
                    try
                    {
                        using var json = JsonDocument.Parse(prompt.Input);
                        var root = json.RootElement;
                        var items = root.GetProperty("items").EnumerateArray().ToArray();
                        int Number(JsonElement item) => int.Parse(item.GetProperty("id").GetString()![1..]);
                        var first = Number(items[0]);
                        await Task.Delay(first == 1 ? 25 : 2, token);
                        bool repair = items[0].TryGetProperty("correction", out _);
                        if (repair)
                        {
                            Interlocked.Increment(ref repairCount);
                            Check(items.Length == 1 && first == 16, "selective repair must contain only the bad name");
                        }
                        else
                        {
                            foreach (var section in items.GroupBy(i => (Number(i) - 1) / 13))
                            {
                                var head = section.First();
                                var n = Number(head);
                                var context = root.TryGetProperty("sections", out var sections) ? sections.EnumerateArray().Single(s =>
                                    s.GetProperty("id").GetInt32() == head.GetProperty("section").GetInt32()) : root;
                                var prior = context.GetProperty("previousTranslation").GetString()!;
                                if ((n - 1) % 13 == 0)
                                    Check(prior == "seed-" + (n - 1) && context.GetProperty("styleReference").GetString() == "voice-" + (n - 1),
                                        "a new chapter must keep its own saved seed");
                                else Check(prior.Contains($"编号{n - 1}。") && context.GetProperty("previousSource").GetString()!.Length > 0,
                                    "a continuation must receive the actual preceding translated and source passages");
                            }
                        }
                        var terms = root.GetProperty("glossary").GetString()!;
                        Check(root.GetProperty("styleProfile").GetString() == "calm" &&
                            terms == string.Join(Environment.NewLine, glossary.Split('\n').Take(4)),
                            "relevant glossary retains source order, substring matches, supplementary case and CJK terms");
                        var result = items.Select(i => new { id = i.GetProperty("id").GetString(),
                            text = (Number(i) == 16 && !repair ? "某人" : "阿斯特") + $"放下手里的来信。⟦R1⟧编号{Number(i)}。" }).ToArray();
                        return new ModelReply(JsonSerializer.Serialize(new { items = result }), new(21, 12, 5));
                    }
                    finally { Interlocked.Decrement(ref active); }
                }, p =>
                {
                    Check(p.Completed == callbacks.Count && (updates.Count == 0 || p.Requests >= updates[^1].Requests),
                        "progress atomically includes precisely the delivered candidates");
                    updates.Add(p);
                }, onCandidate: c => callbacks.Add(c.Id));
            Check(peak == width && repairCount == 1 && run.Requests == actualCalls &&
                run.Usage == new TokenUsage(actualCalls * 21, actualCalls * 12, actualCalls * 5) &&
                callbacks.Distinct().Count() == units.Length && updates[^1].Completed == units.Length,
                "concurrency, costs, repair and monotonic completion totals");
            return run;
        }
    }

    private static async Task StopAfterFailure()
    {
        var units = Passages(10, 10);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var received = new ConcurrentQueue<(string[] Ids, TaskCompletionSource<ModelReply> Reply)>();
        var firstWave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new List<TranslationCandidate>();
        var job = TranslationEngine.RunAsync(units, new TranslationOptions("en", "zh-Hans") { MaxParallelPassages = 3 },
            TranslationOperation.Translate, (prompt, _) =>
            {
                using var json = JsonDocument.Parse(prompt.Input);
                var ids = json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();
                var reply = new TaskCompletionSource<ModelReply>();
                received.Enqueue((ids, reply));
                if (received.Count >= 3) firstWave.TrySetResult();
                if (received.Count > 3) reply.SetException(new InvalidOperationException("request sent after throttling"));
                return reply.Task;
            }, cancellationToken: timeout.Token, onCandidate: saved.Add, retainCandidates: false);
        await firstWave.Task.WaitAsync(timeout.Token);
        var wave = received.ToArray();
        wave[0].Reply.SetException(new ProviderServiceException("fixture throttle", HttpStatusCode.TooManyRequests, null, null, null, null));
        foreach (var (ids, reply) in wave.Skip(1))
            reply.SetResult(new ModelReply(JsonSerializer.Serialize(new { items = ids.Select(id => new { id, text = "阿斯特读完来信。⟦R1⟧她慢慢地站起来。" }) })));
        try { await job.WaitAsync(timeout.Token); throw new Exception("expected a pause"); }
        catch (ProviderServiceException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { }
        Check(received.Count == 3 && saved.Count == wave.Skip(1).Sum(r => r.Ids.Length) &&
            saved.All(c => c.IsComplete && c.FormatValid && c.Issue == null), "throttling preserves every other in-flight success");
    }

    private static async Task PauseWithRepliesInFlight()
    {
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var threeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var receivedItems = 0;
        var saved = new List<TranslationCandidate>();
        var units = Passages(9, 12);
        var translating = TranslationEngine.RunAsync(units, new TranslationOptions("en", "zh-Hans") { MaxParallelPassages = 3 },
            TranslationOperation.Translate, async (prompt, token) =>
            {
                if (Interlocked.Increment(ref calls) == 3) threeStarted.TrySetResult();
                await threeStarted.Task.WaitAsync(timeout.Token);
                // A full reply can arrive just as the operator pauses. Preserve it even after cancellation.
                await Task.Delay(10, timeout.Token);
                using var doc = JsonDocument.Parse(prompt.Input);
                var items = doc.RootElement.GetProperty("items").EnumerateArray().Select(i => new
                { id = i.GetProperty("id").GetString(), text = "阿斯特沿着河岸走了很久。⟦R1⟧天色渐暗。" }).ToArray();
                Interlocked.Add(ref receivedItems, items.Length);
                return new ModelReply(JsonSerializer.Serialize(new { items }));
            }, p => { if (p.Completed > 0) stop.Cancel(); }, stop.Token, saved.Add, retainCandidates: false);
        try { await translating.WaitAsync(timeout.Token); throw new Exception("pause was ignored"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !timeout.IsCancellationRequested) { }
        Check(calls == 3 && saved.Count == receivedItems && saved.Select(c => c.Id).Distinct().Count() == saved.Count,
            "user pause drains delivered replies without sending any new batches");
    }

    private static readonly string[] AuditText = ["Aster", "Nyx", "Nyx Bell", "Bell", "Round", "Last"];
    private static IEnumerable<TranslationPreparation.Excerpt> Excerpts() => AuditText.Select((s, i) => new TranslationPreparation.Excerpt(s, [i.ToString()]));
    private static GlossaryQuery Query(TranslationPreparation.Excerpt excerpt, IEnumerable<PreparedEntry> entries)
    {
        var reference = entries.Where(e => excerpt.Text.Contains(e.Source)).Select(e => e.Source + "=" + e.Target);
        return new(new("audit", excerpt.ParagraphIds[0] + "|" + string.Join(",", reference)), []);
    }

    private static async Task GlossaryReadingOrder()
    {
        var reads = new ConcurrentBag<string>();
        var sequential = await Run(1);
        reads.Clear();
        var parallel = await Run(3);
        Check(!parallel.Sequential && parallel.Next == AuditText.Length && parallel.Pending is null &&
            sequential.Entries!.Select(e => (e.Source, e.Target)).SequenceEqual(parallel.Entries!.Select(e => (e.Source, e.Target))) &&
            parallel.Entries!.Single(e => e.Source == "Bell").Target == "校准" &&
            reads.Contains("2|Nyx=夜神") && reads.Contains("2|"), "a newly discovered relevant name changes the prompt and forces an in-order correction");

        async Task<GlossaryScan> Run(int width)
        {
            GlossaryScan state = new();
            await GlossaryAudit.RunAsync(Excerpts(), GlossaryKinds.All, state, () => width, Query, async (prompt, ct) =>
            {
                reads.Add(prompt.Input);
                var index = int.Parse(prompt.Input.Split('|')[0]);
                await Task.Delay(index == 1 ? 16 : 1, ct);
                var source = index switch { 1 => "Nyx", 2 => "Bell", _ => AuditText[index] };
                var target = index switch { 1 => "夜神", 2 => prompt.Input.Contains("夜神") ? "校准" : "过时", _ => source };
                return new ModelReply(JsonSerializer.Serialize(new { entries = new[] { new { category = "term", source, target } } }));
            }, progress => state = progress, default);
            return state;
        }
    }

    private static async Task GlossaryRecovery()
    {
        GlossaryScan state = new();
        var seen = new ConcurrentBag<int>();
        var otherReadsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<ModelPrompt, CancellationToken, Task<ModelReply>> model = async (prompt, ct) =>
        {
            var index = int.Parse(prompt.Input.Split('|')[0]);
            seen.Add(index);
            if (seen.Contains(2) && seen.Contains(3)) otherReadsStarted.TrySetResult();
            if (index == 1 && seen.Count(i => i == 1) == 1)
            {
                await otherReadsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                throw new IOException("fixture lost connection");
            }
            await Task.Delay(3, ct);
            return new ModelReply("""{"entries":[]}""");
        };
        Task Run() => GlossaryAudit.RunAsync(Excerpts(), GlossaryKinds.All, state, () => 3, Query, model, p => state = p, default);
        try { await Run(); throw new Exception("missing failure"); } catch (IOException) { }
        Check(state.Next == 1 && state.Pending?.Count == 2, "out-of-order glossary replies survive interruption");
        state = JsonSerializer.Deserialize<GlossaryScan>(JsonSerializer.Serialize(state))!;
        await Run();
        Check(state.Next == AuditText.Length && seen.Count(i => i == 1) == 2 &&
            seen.Where(i => i != 1).Distinct().Count() == seen.Count(i => i != 1), "matching reviewed inputs are not resent on restart");
    }

    private static async Task AdaptivePolicy()
    {
        string[] levels = ["low","medium","high","xhigh"];
        Check(EffortPolicy.Select("high",levels,ReadingDemand.Simple) == "high" &&
            EffortPolicy.Select(EffortPolicy.Quality,[],ReadingDemand.Complex) == null &&
            EffortPolicy.Select(EffortPolicy.Quality,levels,ReadingDemand.Repair) == "xhigh" &&
            EffortPolicy.Select(EffortPolicy.Quality,["medium"],ReadingDemand.Verse) == "medium" &&
            EffortPolicy.Select(EffortPolicy.Speed,levels,ReadingDemand.Terminology) == "low" &&
            EffortPolicy.Select(EffortPolicy.Balanced,levels,ReadingDemand.Voice) == "medium", "manual and auto policies respect model capabilities");
        var hints = TranslationPreparation.RecurringTerms([new("Aster Aster Aster and the moon", ["p"])],default);
        Check(hints[0].SequenceEqual(["Aster"]),"local recurring name hints");
        Check(TranslationPreparation.GlossaryPrompt(new BookDocument("b","","","","fr",[]),"en",
            "a",GlossaryKinds.All,0,"", recurring:["politique","humanité","métaphysique","théologie","responsabilité"]).Demand ==
            ReadingDemand.Terminology,"technical glossary classification");
        var calls = new List<ReadingDemand>();
        await TranslationEngine.RunAsync([new("1",new string('a',400))], new("en","fr"),
            TranslationOperation.Translate, (prompt, ct) =>
            {
                calls.Add(prompt.Demand);
                return Task.FromResult(new ModelReply("""{"items":[]}"""));
            });
        Check(calls.SequenceEqual([ReadingDemand.Complex,ReadingDemand.Repair]), "selective retry escalates");
        var window = new RequestWindow();
        int count = 0, peak = 0;
        var tasks = Enumerable.Range(0,30).Select(i=>window.SendAsync(async ct =>
        {
            int n = Interlocked.Increment(ref count);
            lock (window) peak = Math.Max(peak,n);
            await Task.Delay(12,ct);
            Interlocked.Decrement(ref count);
            return i;
        },default));
        await Task.WhenAll(tasks);
        Check(peak == 5, "bounded shared adaptive window");
    }

    private static async Task ConflictRecovery()
    {
        var pages = new[] {"La ville","La ville du nord","La ville du sud","Au loin"}.Select((s,i)=>
            new TranslationPreparation.Excerpt(s,[i.ToString()])).ToArray();
        int sent = 0, checks = 0;
        var state = new GlossaryScan(Sequential:true);
        Task Run() => GlossaryAudit.RunAsync(pages,GlossaryKinds.All,state,()=>3,Query,(prompt,ct)=>
        {
            sent++;
            var target = prompt.Input.StartsWith("0") ? "城" : "城市";
            return Task.FromResult(new ModelReply(JsonSerializer.Serialize(new { entries = new[] { new {category="term",source="ville",target} } })));
        },p=>state=p,default,(options,ct)=>
        {
            Check(options.Length==1 && options[0].Length==2,"only conflicting alternatives");
            if (++checks==1) throw new IOException("interrupted review");
            return Task.FromResult(new[] { 1 });
        });
        try { await Run(); throw new Exception("expected interrupted review"); } catch(IOException) { }
        state=JsonSerializer.Deserialize<GlossaryScan>(JsonSerializer.Serialize(state))!;
        await Run();
        Check(sent==pages.Length && checks==2 && state.Disputes==null && state.Entries!.Single().Target=="城市",
            "resume conflict review without reading pages again");
    }

    private static void Check(bool okay, string reason)
    {
        if (!okay) throw new InvalidOperationException(reason);
    }
}
