using System.Diagnostics;
using System.Text.Json;
using Verso.Core;
using Verso.Core.Providers;

internal static class AnalysisPlanChecks
{
    public static async Task Run()
    {
        var chapters = Enumerable.Range(0, 70).Select(i =>
        {
            var text = string.Concat(Enumerable.Repeat("Simone de Beauvoir examine la liberté humaine avec attention. Dans le jardin chacun raconte son histoire. ", 96))
                + (i == 69 ? "TermeFinal" : "");
            return new BookChapter($"c{i}", "Essai", [new($"p{i}", text, [text])]);
        }).ToArray();
        var plan = GlossaryPlan.Create(chapters, GlossaryKinds.All, default);
        var old = TranslationPreparation.Passages(chapters).ToArray();
        Check(plan.Length < old.Length / 2 && plan[0].Pass == GlossaryPass.Overview &&
            plan[0].Hints.Contains("Simone de Beauvoir"), "compact summary and repeated names");
        var full = plan.Skip(1).SelectMany(p => p.Page.ParagraphIds).ToArray();
        Check(full.SequenceEqual(chapters.SelectMany(c => c.Paragraphs.Select(p => p.Id))) &&
            plan[^1].Page.Text.Contains("TermeFinal"), "late chapters and rare words remain in scope");
        var dense = new string('文', 350000) + "末章概念";
        var east = GlossaryPlan.Create([new("c", "文", [new("p", dense, [dense])])], GlossaryKinds.Terms, default);
        Check(east.Length > 12 && string.Concat(east.Select(p => p.Page.Text)) == dense, "no 12-slice limit for CJK");
        var coverage = AnalysisCoverage.Compare(null, "fr/en", chapters[..60], false, default).Next;
        coverage = JsonSerializer.Deserialize<AnalysisCoverage>(JsonSerializer.Serialize(coverage))!;
        Check(AnalysisCoverage.Compare(coverage, "fr/en", chapters, false, default).Missing.Length == 10 &&
            AnalysisCoverage.Compare(coverage, "fr/en", chapters[..60], false, default).Missing.Length == 0 &&
            AnalysisCoverage.Compare(coverage, "fr/de", chapters, false, default).Missing.Length == 70 &&
            AnalysisCoverage.Compare(coverage, "fr/en", chapters, true, default).Missing.Length == 70 &&
            AnalysisCoverage.Compare(coverage, "fr/en", [chapters[0] with { Paragraphs = [new("p","edited",["edited"])] }], false, default).Missing.Length == 1,
            "reuse only unchanged chapters under same policy");
        await Sliding();
        await Clipping();
        var first = await Simulate(old, true);
        var after = await Simulate(plan.Select(p => p.Page).ToArray(), false);
        Console.WriteLine($"Analysis fixture: {chapters.Sum(c=>c.Paragraphs[0].Text.Length)} chars; {old.Length} -> {plan.Length} groups. Fixed 40ms/request, width 3: {first} -> {after} ms.");
    }

    private static async Task<long> Simulate(TranslationPreparation.Excerpt[] pages, bool baseline)
    {
        var watch = Stopwatch.StartNew();
        if (baseline)
        {
            await Task.Delay(40);
            foreach (var group in pages.Skip(1).Chunk(3))
                await Task.WhenAll(group.Select(_ => Task.Delay(40)));
        }
        else
        {
            await GlossaryAudit.RunAsync(pages, GlossaryKinds.All, new(), () => 3,
                (p,_) => new(new("fixture",p.Text), []), async (_,ct) =>
                { await Task.Delay(40,ct); return new("""{"entries":[]}"""); },
                _ => {}, default, (_,_) => throw new Exception());
        }
        return watch.ElapsedMilliseconds;
    }

    private static async Task Sliding()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GlossaryScan state = new();
        var pages = new[] {"first","second","third","fourth"}.Select(s => new TranslationPreparation.Excerpt(s, [s]));
        await GlossaryAudit.RunAsync(pages, GlossaryKinds.All, state, () => 2, (p,_) => new(new("test", p.Text), []),
            async (prompt,ct) =>
            {
                if (prompt.Input == "first") await gate.Task.WaitAsync(TimeSpan.FromSeconds(3),ct);
                if (prompt.Input == "fourth") gate.SetResult();
                return new(JsonSerializer.Serialize(new { entries = new[] { new { source=prompt.Input, target="译", category="name" } } }));
            }, s => state=s, default, (_,_) => throw new Exception());
        Check(state.Next == 4 && state.Entries!.First().Source == "first" && state.Pending == null, "sliding window commits in source order");
    }

    private static async Task Clipping()
    {
        var left = new string('a', 8500);
        var right = new string('b', 8400);
        var raw = left + "\n" + right;
        GlossaryScan state = new();
        int whole = 0, a = 0, b = 0;
        GlossaryQuery Query(string t) => new(new("scan", t), [], GlossaryKinds.Terms, Query);
        Task Run() => GlossaryAudit.RunAsync([new(raw, ["p"])], GlossaryKinds.All, state, () => 3, (p,_) => Query(p.Text),
            (prompt,_) =>
            {
                if (prompt.Input == raw) { whole++; throw new ProviderOutputLimitException(new("")); }
                var source = prompt.Input[..5];
                if (source == "aaaaa") a++;
                else if (++b == 1) throw new IOException("disconnect");
                return Task.FromResult(new ModelReply(JsonSerializer.Serialize(new { entries = new[] { new { source, target="译", category="term" } } })));
            }, s=>state=s, default);
        try { await Run(); throw new Exception("missing split failure"); } catch (IOException) {}
        state = JsonSerializer.Deserialize<GlossaryScan>(JsonSerializer.Serialize(state))!;
        await Run();
        Check(whole == 1 && a == 1 && b == 2 && state.Entries?.Length == 2 && state.Fragments == null, "resume only failed half");
    }

    private static void Check(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }
}
