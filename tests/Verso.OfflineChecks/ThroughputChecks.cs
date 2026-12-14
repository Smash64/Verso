using System.Diagnostics;
using System.Text.Json;
using Verso.Core;

internal static class ThroughputChecks
{
    public static async Task Run()
    {
        const int size = 18;
        var pages = Enumerable.Range(0, size).Select(i => new TranslationPreparation.Excerpt($"Name{i:D2} Name{i+1:D2}", [i.ToString()])).ToArray();
        var calls = 0;
        var window = new RequestWindow();
        GlossaryScan state = new();
        var timer = Stopwatch.StartNew();
        await GlossaryAudit.RunAsync(pages, GlossaryKinds.All, state, () => 5,
            (p, entries) => new(new("fixture", p.Text + "|" + string.Join(",", entries.Where(e => p.Text.Contains(e.Source)).Select(e => e.Target))), []),
            async (prompt, ct) =>
            {
                Interlocked.Increment(ref calls);
                await window.SendAsync(async token => { await Task.Delay(55, token); return true; },ct);
                return new(JsonSerializer.Serialize(new { entries = prompt.Input.Split('|')[0].Split(' ').Select(source =>
                    new { category="name", source, target = "译" + source }) }));
            }, next => state = next, default, (_,_) => throw new Exception("unexpected conflict"));
        if (state.Next != size || state.Entries?.Length != size + 1) throw new Exception("lost glossary entries");
        Console.WriteLine($"Glossary: {timer.ElapsedMilliseconds} ms, {calls} requests, {state.Entries.Length} terms");
        var units = Enumerable.Range(0, 24 * 8).Select(i => new TranslationUnit($"p{i}", string.Concat(Enumerable.Repeat("The light was falling across the garden. ",29)))
            { StartContext = i % 8 == 0 ? new("", "", "") : null }).ToArray();
        timer.Restart();
        var result = await TranslationEngine.RunAsync(units, new("en", "fr", RetryInvalid:false){ MaxParallelPassages = 5 },
            TranslationOperation.Translate, async (prompt, ct) =>
            {
                await window.SendAsync(async token => { await Task.Delay(55, token); return true; },ct);
                using var doc = JsonDocument.Parse(prompt.Input);
                return new(JsonSerializer.Serialize(new { items = doc.RootElement.GetProperty("items").EnumerateArray()
                    .Select(item => new { id = item.GetProperty("id").GetString(), text = string.Concat(Enumerable.Repeat("La lumière tombait sur le jardin. ",29)) }) }));
            });
        if (!result.Candidates.Select(c=>c.Id).SequenceEqual(units.Select(u=>u.Id)) || result.Candidates.Any(c=>!c.IsComplete || !c.FormatValid || c.Issue!=null)) throw new Exception("translation validation");
        Console.WriteLine($"Translation: {timer.ElapsedMilliseconds} ms, {result.Requests} requests, {result.Candidates.Count} paragraphs");
    }
}
