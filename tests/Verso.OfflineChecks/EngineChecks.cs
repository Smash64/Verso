using System.Text.Json;
using Verso.Core;

internal static class EngineChecks
{
    private static readonly TranslationOptions Options = new("fr", "zh-Hans", "Paris → 巴黎", "保留叙述者的冷峻语气");

    public static async Task RunAsync()
    {
        await LongParagraphCheck();
        await RetryAndFallbackCheck();
        await UnstructuredCandidateCheck();
        await CheckpointBeforeFailedRetry();
        await RepairProseCheck();
        await PreferredNamesCheck();
        await TruncationCheck();
        await ContextAndPackingCheck();
        await AlternativesCheck();
        MaterialsCheck();
        Console.WriteLine("Translation checks passed: chapter context, packing, truncated replies, script/echo/omission/name repair, line breaks, three styles and materials.");
    }

    private static async Task LongParagraphCheck()
    {
        var source = string.Concat(Enumerable.Repeat(" une phrase française.", 99)) + " ⟦R1⟧" +
                     string.Concat(Enumerable.Repeat(" Un dialogue commence ici. ", 220)) + " ⟦R2⟧Conclusion.";
        var previousPart = 0;
        var receivedSource = "";
        var written = new List<TranslationCandidate>();
        var run = await TranslationEngine.RunAsync(
            [new("chapter1-p1", source, new string('X', 12_500))], Options, TranslationOperation.Translate,
            (prompt, cancellationToken) =>
            {
                using var request = JsonDocument.Parse(prompt.Input);
                var entries = request.RootElement.GetProperty("items").EnumerateArray().ToArray();
                foreach (var item in entries)
                {
                    var part = item.GetProperty("part").GetInt32();
                    var content = item.GetProperty("source").GetString()!;
                    Require(part == ++previousPart && content.Length <= 2_200, "Long source split exceeds its fragment limit.");
                    Require(!item.TryGetProperty("current", out _), "The translation request included an older full translation.");
                    receivedSource += content;
                }
                return Task.FromResult(Reply(entries, item =>
                {
                    var chunk = item.GetProperty("source").GetString()!;
                    return "一段完整的中文译文" +
                           (chunk.Contains("⟦R1⟧", StringComparison.Ordinal) ? "⟦R1⟧甲" : "") +
                           (chunk.Contains("⟦R2⟧", StringComparison.Ordinal) ? "⟦R2⟧乙" : "");
                }));
            },
            onCandidate: written.Add);
        Require(receivedSource == source && previousPart >= 4, "Long source or inline boundaries were lost by splitting.");
        Require(written.Count == 1 && written[0] == run.Candidates[0], "Durable callback did not receive the assembled candidate.");
        Require(run.Candidates.Single() is { IsComplete: true, FormatValid: true } candidate &&
                TranslationEngine.HasSameBoundaries(source, candidate.Text), "Long candidate cannot restore inline structure.");
        Require(run.Usage.InputTokens == run.Requests * 41 && run.Usage.OutputTokens == run.Requests * 29,
            "Provider token usage did not aggregate across the long request.");
    }

    private static async Task RetryAndFallbackCheck()
    {
        var requests = 0;
        var units = new[] { new TranslationUnit("translated", "Les voix ⟦R1⟧se mêlent."),
            new TranslationUnit("format", "Un regard ⟦R1⟧lointain."), new TranslationUnit("missing", "Encore.") };
        var run = await TranslationEngine.RunAsync(units, Options, TranslationOperation.Translate, (prompt, _) =>
        {
            var expected = ++requests == 1 ? 3 : 2;
            using var request = JsonDocument.Parse(prompt.Input);
            var items = request.RootElement.GetProperty("items").EnumerateArray().ToArray();
            Require(items.Length == expected, "Retry included a paragraph already translated successfully.");
            var result = items.Select(item => item.GetProperty("id").GetString()).Select(id => id switch
            {
                "p1" => new { id, text = "众人的声音⟦R1⟧交织在一起。" },
                "p2" => new { id, text = "一道遥远的目光。" },
                _ => null
            }).Where(item => item != null);
            return Task.FromResult(new ModelReply(JsonSerializer.Serialize(new { items = result })));
        });
        Require(requests == 2 && run.Usage.InputTokens == null, "Retries or unknown usage accounting are incorrect.");
        Require(run.Candidates[0] is { IsComplete: true, FormatValid: true }, "Valid paragraph should be usable.");
        Require(run.Candidates[1] is { IsComplete: true, FormatValid: false, Text: "一道遥远的目光。" },
            "A complete wrong-format paragraph needs an explicit text-only candidate.");
        Require(run.Candidates[2] is { IsComplete: false, FormatValid: false, Text.Length: 0 },
            "A missing translation must not be accepted as complete.");
        Require(TranslationDiagnostics.Check(units[0] with { Current = units[0].Source }) == ParagraphStatus.Echo &&
                TranslationDiagnostics.Check(units[0] with { Current = run.Candidates[0].Text }, Options) == ParagraphStatus.Okay &&
                TranslationDiagnostics.Check(units[0] with { KeepSource = true }) == ParagraphStatus.Intentional,
            "Diagnostics do not distinguish committed repair, missing work and intentional source.");
    }

    private static async Task AlternativesCheck()
    {
        var unit = new TranslationUnit("p", "Soudain, ⟦R1⟧un silence.", "忽然间⟦R1⟧一片沉寂。");
        var calls = 0;
        var alternatives = await TranslationEngine.RunAsync([unit], Options, TranslationOperation.Alternatives,
            (prompt, _) =>
            {
                Require(prompt.Instructions.Contains("published literature") && prompt.Instructions.Contains("contemporary prose"),
                    "Alternatives must request distinct styles.");
                return Task.FromResult(new ModelReply(++calls == 1
                    ? """{"items":[{"id":"p1","text":"忽然⟦R1⟧沉寂下来。","literary":"万籁⟦R1⟧骤寂。"}]}"""
                    : """{"items":[{"id":"p1","text":"忽然⟦R1⟧沉寂下来。","natural":"四周⟦R1⟧一下子安静了。","literary":"万籁⟦R1⟧骤寂。"}]}"""));
            });
        var candidate = alternatives.Candidates.Single();
        Require(alternatives.Requests == 2 && candidate.Issue is null &&
                candidate.AlternativeStyles!.SequenceEqual(new[] { "faithful", "natural", "literary" }) &&
                candidate.Alternatives!.SequenceEqual(new[] { "四周⟦R1⟧一下子安静了。", "万籁⟦R1⟧骤寂。" }),
            "All three styles should survive validation and retry.");
        var partial = await TranslationEngine.RunAsync([unit], Options, TranslationOperation.Alternatives,
            (_, _) => Task.FromResult(new ModelReply(
                """{"items":[{"id":"p1","text":"忽然⟦R1⟧沉寂下来。","natural":"缺少标记。","literary":"万籁⟦R1⟧骤寂。"}]}""")));
        Require(partial.Candidates.Single() is { Issue: not null } usable &&
                usable.AlternativeStyles!.SequenceEqual(new[] { "faithful", "literary" }) &&
                usable.Alternatives!.Single() == "万籁⟦R1⟧骤寂。",
            "Incomplete or invalid variants must never be shown under the wrong style.");

        var longSource = string.Concat(Enumerable.Repeat("Soudain, chacun cessa de parler et le silence retomba dans la pièce. ", 100));
        var split = await TranslationEngine.RunAsync([new("long", longSource)], Options, TranslationOperation.Alternatives,
            (prompt, _) =>
            {
                using var request = JsonDocument.Parse(prompt.Input);
                var items = request.RootElement.GetProperty("items").EnumerateArray().Select(item =>
                {
                    var lines = Math.Max(1, item.GetProperty("source").GetString()!.Length / 68);
                    return new
                    {
                        id = item.GetProperty("id").GetString(),
                        text = string.Concat(Enumerable.Repeat("突然，每个人都停下了话头，屋内重归寂静。", lines)),
                        natural = string.Concat(Enumerable.Repeat("大家一下都不说话了，屋里又安静下来。", lines)),
                        literary = string.Concat(Enumerable.Repeat("众人倏然收声，静默再度笼罩了房间。", lines))
                    };
                }).ToArray();
                return Task.FromResult(new ModelReply(JsonSerializer.Serialize(new { items })));
            });
        Require(split.Candidates.Single() is { AlternativeStyles.Count: 3, Alternatives: { Count: 2 } variants } &&
            variants.All(item => item.Length > 1300), "Both alternative styles must be assembled across all long-paragraph fragments.");
    }

    private static async Task CheckpointBeforeFailedRetry()
    {
        var saved = new List<TranslationCandidate>();
        var calls = 0;
        try
        {
            await TranslationEngine.RunAsync(
                [new("first", "⟦R1⟧Bonjour."), new("second", "Bonsoir.")], Options, TranslationOperation.Translate,
                (_, _) => ++calls == 1
                    ? Task.FromResult(new ModelReply("{\"items\":[{\"id\":\"p1\",\"text\":\"你好。\"},{\"id\":\"p2\",\"text\":\"晚上好。\"}]}"))
                    : Task.FromException<ModelReply>(new IOException("Fake provider disconnected")),
                onCandidate: saved.Add);
            throw new InvalidOperationException("The failing provider did not report an error.");
        }
        catch (IOException)
        {
            Require(saved.Count == 2 && saved[0] is { Id: "second", FormatValid: true, Text: "晚上好。" },
                "A failed retry discarded a valid translated paragraph before checkpoint.");
            Require(saved[1] is { Id: "first", FormatValid: false, Text: "你好。" },
                "A failed retry discarded the review-only candidate from the completed reply.");
        }
    }

    private static async Task UnstructuredCandidateCheck()
    {
        var result = await TranslationEngine.RunAsync(
            [new("p", "La nuit ⟦R1⟧est sombre.")], Options, TranslationOperation.Translate,
            (_, _) => Task.FromResult(new ModelReply("夜色深沉。")));
        Require(result.Requests == 2 && result.Candidates.Single() is
        { Text: "夜色深沉。", IsComplete: true, FormatValid: false },
            "A plain reply should be available for explicit acceptance after a structure retry.");
    }

    private static async Task RepairProseCheck()
    {
        const string source = "As the evening drew to a close, the two friends crossed the square and waited beneath the arch.";
        var units = new TranslationUnit[] { new("name", "Fernando Pessoa"), new("echo", source),
            new("omission", string.Join(" ", Enumerable.Repeat(source, 4))), new("wrong", source) };
        var count = 0;
        var run = await TranslationEngine.RunAsync(units, Options, TranslationOperation.Translate, (prompt, _) =>
        {
            using var request = JsonDocument.Parse(prompt.Input);
            var items = request.RootElement.GetProperty("items").EnumerateArray().ToArray();
            var first = ++count == 1;
            Require(first || items.Length == 3 && items.All(item => item.TryGetProperty("correction", out var correction)),
                "Only suspect prose should be retried with its own correction.");
            return Task.FromResult(Reply(items, item => item.GetProperty("id").GetString() switch
            {
                "p1" => "Fernando Pessoa",
                "p2" when first => source,
                "p3" when first => "是。",
                "p2" or "p3" => "天色渐晚，两位朋友穿过广场，在拱门下等候。",
                _ => "All the observations in this response are presented in English instead of the requested target language."
            }));
        });
        Require(count == 2 && run.Candidates.Take(3).All(c => c.Issue == null && c.IsComplete && c.FormatValid) &&
            run.Candidates[3] is { FormatValid: true, IsComplete: true, Issue: not null },
            "Quality repairs must preserve names, and quarantine persistent wrong-script prose for human review.");
        var same = await TranslationEngine.RunAsync([new("same", source)], new("en-US", "en-GB"), TranslationOperation.Translate,
            (prompt, _) => { using var doc = JsonDocument.Parse(prompt.Input); return Task.FromResult(Reply(doc.RootElement.GetProperty("items").EnumerateArray(), _ => source)); });
        Require(same.Requests == 1 && same.Candidates[0].Issue == null, "A valid same-language copy triggered a retry.");
    }

    private static async Task TruncationCheck()
    {
        var units = new TranslationUnit[] { new("one", "First."), new("two", "Second."), new("three", "Third.") };
        var calls = 0;
        var checkpoints = new List<int>();
        var saved = new List<string>();
        await TranslationEngine.RunAsync(units, Options, TranslationOperation.Translate, (prompt, _) =>
        {
            if (++calls == 1) return Task.FromResult(new ModelReply("""{"items":[{"id":"p1","text":"甲"},{"id":"p2","text":"乙"},{"id":"p3","text":"半"""));
            using var doc = JsonDocument.Parse(prompt.Input);
            var items = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
            Require(checkpoints.SequenceEqual([0, 2]) && saved.SequenceEqual(["one", "two"]) &&
                items.Length == 1 && items[0].GetProperty("id").GetString() == "p3",
                "Closed objects from a truncated reply should checkpoint before retrying only the last ID.");
            return Task.FromResult(Reply(items, _ => "丙"));
        }, p => checkpoints.Add(p.Completed), onCandidate: c => saved.Add(c.Id));
        Require(saved.Count == 3 && checkpoints[^1] == 3, "Truncated response recovery lost a paragraph.");
        foreach (var (broken, good) in new[]
        {
            ("""{"items":[{"id":"p1","text":"甲"},{"id":"p1","text":"半""", 0),
            ("""{"items":[{"id":"p1","text":"甲"},!""", 0),
            ("""{"noise":[{"id":"p1","text":"甲"}""", 0),
            ("""{"items":[{"id":"p1","text":"甲"}]""", 1)
        })
        {
            var run = await TranslationEngine.RunAsync(units, Options with { RetryInvalid = false }, TranslationOperation.Translate,
                (_, _) => Task.FromResult(new ModelReply(broken)));
            Require(run.Candidates.Count(item => item.IsComplete) == good, "Parser accepted ambiguous/invalid items or lost a complete one.");
        }
    }

    private static async Task PreferredNamesCheck()
    {
        var options = Options with
        {
            PreferredNames = new Dictionary<string, string>
            {
                ["Madame Martin"] = "马丁夫人",
                ["Martin"] = "马丁先生",
                ["Rio"] = "里约",
                ["Jean"] = "让（已有说明）",
                ["Office"] = "办公室/事务所"
            }
        };
        var units = new TranslationUnit[] { new("correct", "Madame Martin repart."), new("fix", "Martin attend à Rio."),
            new("substring", "Martini et Rioja."), new("manual", "Où est Mar⟦R1⟧tin ?"), new("notes", "Jean entre au Grand Office.") };
        int calls = 0;
        var run = await TranslationEngine.RunAsync(units, options, TranslationOperation.Translate, (prompt, _) =>
        {
            using var input = JsonDocument.Parse(prompt.Input);
            var items = input.RootElement.GetProperty("items").EnumerateArray().ToArray();
            var retry = ++calls == 2;
            if (retry)
                Require(items.Length == 2 && items[0].GetProperty("correction").GetString()!.Contains("Rio → 里约") &&
                    items[1].GetProperty("correction").GetString()!.Contains("Martin → 马丁先生"),
                    "Canonical name repairs require precise rendering and must exclude substrings or annotated alternatives.");
            return Task.FromResult(Reply(items, item => item.GetProperty("id").GetString() switch
            {
                "p1" => "马丁夫人离开了。",
                "p2" when retry => "马丁先生在里约等待。",
                "p2" => "马丁先生正在城里等待。",
                "p4" => "马丁⟦R1⟧在哪里？",
                _ => "读者认可的其他译名。"
            }));
        });
        Require(calls == 2 && run.Candidates.Count(c => c.Issue == null) == 4 &&
            run.Candidates[3].Issue!.Contains("马丁先生") && run.Candidates[3].FormatValid,
            "An unresolved name should be a manual candidate with its formatting intact.");
        const string sentence = "Les deux voyageurs traversèrent tranquillement toute la place puis tournèrent au coin de la rue.";
        var echo = await TranslationEngine.RunAsync([new("repeat", sentence)], new("fr", "en"), TranslationOperation.Translate,
            (_, _) => Task.FromResult(new ModelReply(JsonSerializer.Serialize(new { items = new[] { new { id = "p1", text = sentence } } }))));
        Require(echo.Requests == 2 && echo.Candidates.Single().Issue!.Contains("原文"), "A copied passage between Latin-script languages was missed.");
    }

    private static async Task ContextAndPackingCheck()
    {
        var options = Options with { Context = new TranslationContext(new string('a', 800) + " last", "上一段译文", "next " + new string('b', 800)) };
        var calls = 0;
        var units = Enumerable.Range(1, 96).Select(i => new TranslationUnit("s" + i, "Section " + i)).ToArray();
        var run = await TranslationEngine.RunAsync(units, options, TranslationOperation.Translate, (prompt, _) =>
        {
            using var input = JsonDocument.Parse(prompt.Input);
            var root = input.RootElement;
            var items = root.GetProperty("items").EnumerateArray().ToArray();
            if (++calls == 1)
            {
                Require(root.GetProperty("previousSource").GetString() is { Length: <= 360 } previous && previous.EndsWith(" last") &&
                    root.GetProperty("previousTranslation").GetString() == "上一段译文" && root.GetProperty("nextSource").GetString() == "Section 49",
                    "A neighboring passage was missing, sent as a target, or attached to the wrong edge.");
            }
            Require(items.Length == 48 && !items[0].TryGetProperty("parts", out var parts) && !items[0].TryGetProperty("current", out var current),
                "Short items should be sent compactly and bounded to 48 IDs.");
            return Task.FromResult(Reply(items, _ => "小节"));
        });
        Require(run.Requests == 2 && run.Candidates.Count == 96, "Short items should be translated in two requests.");
        var separate = Enumerable.Range(1, 48).Select(i => new TranslationUnit("s" + i, "Title " + i)
        { StartContext = new("Before" + i, "上下文" + i, "After" + i) }).Append(new("carry", "Continuation")).ToArray();
        calls = 0;
        run = await TranslationEngine.RunAsync(separate, Options, TranslationOperation.Translate, (prompt, _) =>
        {
            using var doc = JsonDocument.Parse(prompt.Input);
            var root = doc.RootElement;
            var items = root.GetProperty("items").EnumerateArray().ToArray();
            if (++calls == 1)
            {
                var sections = root.GetProperty("sections").EnumerateArray().ToDictionary(s => s.GetProperty("id").GetInt32());
                Require(items.Length == 48 && sections.Count == 48 && !root.TryGetProperty("previousTranslation", out var global),
                    "Sparse chapters unnecessarily dispatched separate requests, or inherited shared context.");
                foreach (var i in items)
                {
                    var id = i.GetProperty("id").GetString()![1..];
                    Require(sections[i.GetProperty("section").GetInt32()].GetProperty("previousTranslation").GetString() == "上下文" + id,
                        "Independent passages received the wrong context.");
                }
                items = items.Where(i => i.GetProperty("id").GetString() != "p3").ToArray();
            }
            else if (calls == 2) Require(items.Length == 1 && root.GetProperty("previousTranslation").GetString() == "上下文3" &&
                root.GetProperty("nextSource").GetString() == "After3", "A retry lost its independent section context.");
            else Require(root.GetProperty("previousTranslation").GetString()!.Trim() == "译文48" &&
                root.GetProperty("previousSource").GetString() == "Title 48", "Cross-batch continuity leaked text from another chapter.");
            return Task.FromResult(Reply(items, i => "译文" + i.GetProperty("id").GetString()![1..]));
        });
        Require(calls == 3 && run.Candidates.All(c => c.IsComplete),
            "Mixed short chapters failed to retain independent context and a local retry.");

        var verse = string.Join("\n", Enumerable.Repeat("Verso", 1250));
        var poem = await TranslationEngine.RunAsync([new("verse", verse, PreserveWhitespace: true)], new("pt", "fr"),
            TranslationOperation.Translate, (prompt, _) =>
            {
                using var doc = JsonDocument.Parse(prompt.Input);
                return Task.FromResult(Reply(doc.RootElement.GetProperty("items").EnumerateArray(),
                    item => item.GetProperty("source").GetString()!.Replace("Verso", "Vers").Trim()));
            });
        Require(poem.Candidates.Single().Text == verse.Replace("Verso", "Vers"), "A meaningful line break disappeared at a fragment seam.");
        var emitted = new List<TranslationCandidate>();
        var progress = new List<TranslationProgress>();
        var streamed = await TranslationEngine.RunAsync([new("opening", "Verso"), new("long", verse, PreserveWhitespace: true),
            new("ending", "Final")], new("pt", "fr"), TranslationOperation.Translate, (prompt, _) =>
        {
            using var doc = JsonDocument.Parse(prompt.Input);
            return Task.FromResult(Reply(doc.RootElement.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("source").GetString()!.Replace("Verso", "Vers").Trim()));
        }, progress.Add, onCandidate: emitted.Add, retainCandidates: false);
        Require(streamed.Candidates.Count == 0 && emitted.Select(c => c.Id).SequenceEqual(["opening", "long", "ending"]) &&
            emitted[1].Text == poem.Candidates[0].Text && progress.Count >= 3 && progress.All(p => p.Total == 3) &&
            progress[^1].Completed == 3 && progress[^1].Requests == streamed.Requests,
            "Streaming delivery failed to assemble a multi-request paragraph or changed checkpoint counts.");
    }

    private static void MaterialsCheck()
    {
        var chapters = Enumerable.Range(1, 11).Select(i => new BookChapter($"c{i}", $"Chapter {i}",
            new[] { $"Opening {i}", $"« Dialogue {i} »", $"Middle {i}", $"Final {i}" }
                .Select((text, j) => new BookParagraph($"{i}-{j}", text, [text])).ToArray())).ToArray();
        var book = new BookDocument("test", "", "Test", "", "fr", chapters);
        var prompt = TranslationPreparation.VoicePrompt(book, "zh-Hans", chapters, "文风");
        using var input = JsonDocument.Parse(prompt.Input);
        var samples = input.RootElement.GetProperty("samples");
        Require(samples.EnumerateArray().Select(e => e.GetProperty("chapter").GetInt32()).SequenceEqual([1, 3, 6, 9, 11])
            && prompt.Input.Contains("Dialogue 6") && prompt.Input.Contains("Final 11") && prompt.Input.Contains("文风"),
            "Voice sample coverage, dialogue and existing style.");
        var revision = TranslationPreparation.GlossaryPrompt(book, "zh-Hans", "Paris est calme.", GlossaryKinds.All,
            0, "[名称] Paris → 巴黎", [new MaterialPair("Paris est calme.", "巴黎很安静。")]);
        using var data = JsonDocument.Parse(revision.Input);
        Require(data.RootElement.GetProperty("draftExamples")[0].GetProperty("Translation").GetString() == "巴黎很安静。" &&
            data.RootElement.GetProperty("reference").GetString()!.Contains("Paris"),
            "Glossary revision sends aligned samples and existing terms.");
    }

    private static ModelReply Reply(IEnumerable<JsonElement> items, Func<JsonElement, string> translate) =>
        new(JsonSerializer.Serialize(new
        {
            items = items.Select(item => new { id = item.GetProperty("id").GetString(), text = translate(item) })
        }), new(41, 29, 0));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
