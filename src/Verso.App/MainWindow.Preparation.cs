using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{


    private Func<PreparationRecipe> PreparationForm(Panel parent, IReadOnlyList<BookDocument> documents, ModelChoiceForm models,
        bool manual = false, PreparationRecipe? initial = null)
    {
        var defaults = initial ?? new PreparationRecipe(Review: false, Depth: manual ? material.Depth : 2)
            { AfterTranslation = !manual };
        var body = new StackPanel();
        parent.Children.Add(new Expander { Header = UiText.Get("词汇、命名与文风"), IsExpanded = true,
            Content = body, Margin = new Thickness(0, 8, 0, 5) });
        var switches = new WrapPanel();
        body.Children.Add(switches);
        var glossary = Check(switches, "自动编写词汇表", defaults.Kinds != GlossaryKinds.None);
        var voice = Check(switches, "分析语调与文风", defaults.AnalyzeStyle);
        var review = Check(switches, "翻译前审阅", defaults.Review);
        var after = Check(switches, "译后编写并保存", defaults.AfterTranslation);
        if (manual) review.Visibility = after.Visibility = Visibility.Collapsed;
        body.Children.Add(Note(manual ? "生成后自动保存。点击「全部应用」才修改已有译文。" :
            "译后编写时，先使用已有词表翻译，再按所选范围提取词条。取消勾选可在译前编写。"));
        var settings = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        body.Children.Add(settings);
        StackPanel Cell()
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            settings.Children.Add(cell);
            return cell;
        }
        var depth = FormCombo(Cell(), "译文推敲", new[] { "关闭", "低", "高" });
        depth.SelectedIndex = Math.Clamp(defaults.Depth, 0, 2);
        var naming = FormCombo(Cell(), "虚构名称命名策略", new[] { "沿用本书设置" }.Concat(NamingChoices));
        naming.SelectedIndex = Math.Clamp(defaults.Naming + 1, 0, NamingChoices.Length);
        var more = new StackPanel();
        body.Children.Add(new Expander { Header = UiText.Get("提取范围、模型与系列"), Content = more, Margin = new Thickness(0, 8, 0, 4) });
        var selectionOnly = Check(more, "仅基于所选章节编写", defaults.SelectedOnly);
        if (manual) selectionOnly.Visibility = Visibility.Collapsed;
        var glossaryModel = PreparationModel(more, "提取模型", models, defaults.GlossaryModel);
        var voiceModel = PreparationModel(more, "文风模型", models, defaults.StyleModel);
        var sources = new List<SeriesChoice> { new(null, UiText.Get("不继承")) };
        sources.AddRange(libraryItems.Where(b => documents.Count != 1 || documents[0].Id != b.Id)
            .Select(b => new SeriesChoice(b.Id, b.Title)));
        var series = FormCombo(more, "继承同语种的系列词汇与文风", sources, "Label");
        series.SelectedItem = sources.FirstOrDefault(s => s.Id == defaults.SeriesBook) ?? sources[0];
        void Update()
        {
            glossaryModel.IsEnabled = glossary.IsChecked == true;
            voiceModel.IsEnabled = voice.IsChecked == true;
            after.IsEnabled = glossary.IsChecked == true;
            review.IsEnabled = !(after.IsEnabled && after.IsChecked == true);
        }
        foreach (var box in new[] { glossary, voice, after })
        { box.Checked += (_, _) => Update(); box.Unchecked += (_, _) => Update(); }
        Update();
        return () => new PreparationRecipe(glossary.IsChecked == true ? GlossaryKinds.All : GlossaryKinds.None,
            voice.IsChecked == true, !manual && review.IsEnabled && review.IsChecked == true, !manual && selectionOnly.IsChecked == true,
            depth.SelectedIndex, naming.SelectedIndex - 1, (series.SelectedItem as SeriesChoice)?.Id,
            glossaryModel.SelectedValue as string ?? "", voiceModel.SelectedValue as string ?? "")
            { AfterTranslation = !manual && after.IsEnabled && after.IsChecked == true };
    }

    private sealed record SeriesChoice(string? Id, string Label);
    private sealed record PreparationProgress(int Next = 0, PreparedEntry[]? Entries = null, PreparedVoice? Voice = null, BookMaterial? Inherited = null,
        Dictionary<int, GlossaryPage>? Pending = null, bool Sequential = false, Dictionary<string, PreparedEntry[]>? Disputes = null,
        Dictionary<string, PreparedEntry[]>? Fragments = null, string[]? Scope = null, string[]? Supplemented = null);

    private async Task<BookMaterial> PrepareMaterialAsync(BookDocument document, string target, IReadOnlyList<BookChapter> selected,
        Propagation choice, PreparationRecipe recipe, PreparationProgress progress, Action<PreparationProgress>? checkpoint, CancellationToken token,
        bool throttled = false, bool refresh = false)
    {
        var sheet = ReadMaterial(document, target);
        var entries = Entries(sheet).ToDictionary(e => e.Source, StringComparer.OrdinalIgnoreCase);
        if (recipe.SeriesBook is { } id && id != document.Id)
        {
            var previous = progress.Inherited;
            if (previous is null)
            {
                var sibling = await Task.Run(() => store.OpenBook(id), token);
                previous = ReadMaterial(sibling, target);
                progress = progress with { Inherited = previous };
                checkpoint?.Invoke(progress);
            }
            foreach (var entry in Entries(previous)) entries.TryAdd(entry.Source, entry);
            if (sheet.VoiceProfile.Length == 0) sheet = sheet with { Voice = previous.Voice, Style = previous.Style };
        }
        var scope = recipe.SelectedOnly ? selected : document.Chapters;
        var naming = recipe.Naming < 0 ? sheet.Naming : recipe.Naming;
        var width = BookConcurrency(choice, throttled);
        var stateLock = new object();
        // Keep the old 14k boundaries for interrupted pre-upgrade work. For new work
        // freeze the exact chapter subset before sending the first remote request.
        var legacy = progress.Scope == null && (progress.Next > 0 || progress.Pending?.Count > 0 || progress.Disputes?.Count > 0);
        var policy = AnalysisCoverage.Digest("analysis-2", document.SourceLanguage, target, naming.ToString(),
            recipe.Kinds.ToString(), recipe.SeriesBook, choice.Service, choice.Effort,
            recipe.GlossaryModel.Length == 0 ? choice.Model : recipe.GlossaryModel);
        var coverage = sheet.Coverage;
        var scanScope = scope.ToArray();
        if (recipe.Kinds != GlossaryKinds.None)
        {
            var compared = await Task.Run(() => AnalysisCoverage.Compare(coverage, policy, scope, refresh, token), token);
            coverage = compared.Next;
            if (progress.Scope is { } ids)
            {
                var included = ids.ToHashSet();
                scanScope = scope.Where(c => included.Contains(c.Id)).ToArray();
            }
            else if (!legacy)
            {
                scanScope = compared.Missing;
                progress = progress with { Scope = scanScope.Select(c => c.Id).ToArray() };
                checkpoint?.Invoke(progress);
            }
        }
        if (recipe.AnalyzeStyle)
        {
            coverage ??= new("", new());
            var voiceKey = await Task.Run(() => AnalysisCoverage.Digest(["voice-1", document.SourceLanguage,
                target, recipe.SeriesBook, choice.Service, choice.Effort, recipe.StyleModel.Length == 0 ? choice.Model : recipe.StyleModel,
                ..scope.Select(c => recipe.Kinds == GlossaryKinds.None ? AnalysisCoverage.Stamp(c) : coverage.Chapters[c.Id])]), token);
            coverage = coverage with { Voice = voiceKey };
        }
        var needVoice = recipe.AnalyzeStyle && progress.Voice is null &&
            (refresh || sheet.VoiceProfile.Length == 0 || sheet.Coverage?.Voice != coverage?.Voice);
        var needScan = recipe.Kinds != GlossaryKinds.None && scanScope.Length > 0;
        ExceptionDispatchInfo? failure = null;
        if (width > 1 && needVoice && needScan)
        {
            try { await Task.WhenAll(Guard(ReadGlossary), Guard(ReadVoice)); }
            catch { Volatile.Read(ref failure)?.Throw(); throw; }
        }
        else
        {
            if (needScan) await ReadGlossary();
            if (needVoice) await ReadVoice();
        }
        var generated = progress.Entries ?? [];
        if (needScan && refresh && scanScope.Length == document.Chapters.Count)
        {
            var old = Entries(sheet).Where(e => !e.Reviewed && !e.LocallyFolded && !e.Parked && !e.Ignored).ToArray();
            var retained = await Task.Run(() => GlossarySelection.Choose(generated.Concat(old.Select(e =>
                new PreparedEntry(e.Category, e.Source, e.Target, e.Note, e.Frequency, e.Aliases, e.Essential))),
                document.Chapters, token), token);
            foreach (var entry in old)
                entries[entry.Source] = entry with { Archived = !retained.Contains(entry.Source) };
            generated = generated.Where(e => retained.Contains(e.Source) || entries.GetValueOrDefault(e.Source)?.Reviewed == true).ToArray();
        }
        foreach (var entry in generated)
        {
            if (entries.TryGetValue(entry.Source, out var existing))
            {
                if (existing.LocallyFolded || existing.Parked || existing.Ignored) continue;
                // Keep previously reviewed names, adding evidence when the note is still blank.
                var nextTarget = existing.Reviewed || entry.Target.Length == 0 ? existing.Target : entry.Target;
                var aliases = (existing.Aliases ?? []).Concat(entry.Observed ?? []);
                if (existing.Target.Length > 0 && nextTarget != existing.Target) aliases = aliases.Append(existing.Target);
                entries[entry.Source] = existing with { Target = nextTarget, Note = existing.Note.Length == 0 ? entry.Note : existing.Note,
                    Subtype = existing.Subtype ?? (existing.Category==entry.Category ? entry.Subtype : null),
                    Essential = existing.Essential || entry.Essential, Archived = false,
                    Aliases = aliases.Distinct().ToArray() };
            }
            else if (entry.Target.Length > 0)
                entries[entry.Source] = new(entry.Category, entry.Source, entry.Target, entry.Note, Frequency: entry.Frequency,
                    Aliases: entry.Observed, Essential: entry.Essential, Subtype: entry.Subtype);
        }
        var counts = await Task.Run(() => new TermIndex(entries.Keys).Count(document.Chapters), token);
        var rows = entries.Values.Select(e => e with { Count = counts.GetValueOrDefault(e.Source),
            GroupOriginal = sheet.OriginalGroups?.Contains(e.GroupKey)==true }).ToArray();
        return sheet with { Terms = rows, Glossary = PromptTerms(rows), Depth = recipe.Depth, Naming = naming, Coverage = coverage,
            Enabled = recipe.Kinds != GlossaryKinds.None || sheet.Enabled, Voice = progress.Voice?.Summary ?? sheet.Voice, Style = progress.Voice?.Fields ?? sheet.Style };

        async Task Guard(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) { Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null); throw; }
        }

        async Task ReadVoice()
        {
            token.ThrowIfCancellationRequested();
            failure?.Throw();
            Say(UiText.Format("分析文风 · {0}", document.Title));
            var invoke = BindModel(choice with { Model = recipe.StyleModel.Length == 0 ? choice.Model : recipe.StyleModel }, false);
            var prompt = TranslationPreparation.VoicePrompt(document, target, scope, sheet.VoiceProfile);
            var voice = TranslationPreparation.ReadVoice((await invoke(prompt, token)).Text);
            await Task.Run(() =>
            {
                lock (stateLock)
                {
                    progress = progress with { Voice = voice };
                    Volatile.Write(ref needVoice, false);
                    checkpoint?.Invoke(progress);
                }
            });
        }

        async Task ReadGlossary()
        {
            var invoke = BindModel(choice with { Model = recipe.GlossaryModel.Length == 0 ? choice.Model : recipe.GlossaryModel }, false);
            var state = new GlossaryScan(progress.Next, progress.Entries, progress.Pending, false, progress.Disputes, progress.Fragments);
            await Task.Run(async () =>
            {
                var saved = store.ReadEdition(document.Id, target);
                var sources = scanScope.SelectMany(ch => ch.Paragraphs).ToDictionary(p => p.Id);
                var plan = legacy ? LegacyPlan() : GlossaryPlan.Create(scanScope, recipe.Kinds, token, choice.Service is not ("siwc" or "openai"));
                var pages = plan.Select(p => p.Page).ToArray();
                var parts = plan.ToDictionary(p => p.Page);
                var known = entries.Values.Where(e => !e.Archived && (e.Reviewed || !refresh))
                    .ToDictionary(e => e.Source, e => e.RenderingText, StringComparer.OrdinalIgnoreCase);
                var index = new TermIndex(known.Keys);
                GlossaryPart[] LegacyPlan()
                {
                    var old = TranslationPreparation.Passages(scanScope).ToArray();
                    var hints = TranslationPreparation.RecurringTerms(old, token);
                    return old.Select((p,i) => new GlossaryPart(p, GlossaryPass.Combined, recipe.Kinds, hints[i])).ToArray();
                }
                void ShowProgress(int count)
                {
                    var terms = progress.Entries?.Length ?? 0;
                    _ = Dispatcher.BeginInvoke(new Action(() => Say(UiText.Format("审核名称和术语 · {0} · {1}/{2} 组 · {3} 条",
                        document.Title, count, pages.Length, terms))));
                }
                ShowProgress(progress.Next + (progress.Pending?.Count ?? 0));
                await GlossaryAudit.RunAsync(pages, recipe.Kinds, state,
                    () => Volatile.Read(ref needVoice) ? Math.Max(1, width - 1) : width, Prepare, (prompt, ct) =>
                    {
                        Volatile.Read(ref failure)?.Throw();
                        return invoke(prompt, ct);
                    }, scan =>
                    {
                        lock (stateLock)
                        {
                            progress = progress with { Next = scan.Next, Entries = scan.Entries, Pending = scan.Pending, Sequential = false,
                                Disputes = scan.Disputes, Fragments = scan.Fragments };
                            checkpoint?.Invoke(progress);
                        }
                        ShowProgress(scan.Next + (scan.Pending?.Count ?? 0));
                    }, token, async (variants, ct) =>
                    {
                        var selected = variants.Where(v => !entries.TryGetValue(v[0].Source, out var term) || !term.Reviewed).ToArray();
                        if (selected.Length == 0) return new int[variants.Length];
                        _ = Dispatcher.BeginInvoke(new Action(() => Say(UiText.Format("核对译名分歧 · {0} · {1} 条", document.Title, selected.Length))));
                        var prompt = TranslationPreparation.ConflictPrompt(document, target, naming, selected,
                            plan.Where(p => p.Pass != GlossaryPass.Overview).Select(p => p.Page).ToArray());
                        var decisions = TranslationPreparation.ReadChoices((await invoke(prompt, ct)).Text);
                        if (decisions.Length != selected.Length) throw new InvalidDataException("词条审核结果不完整。");
                        var cursor = 0;
                        return variants.Select(v => selected.Contains(v) ? decisions[cursor++] : 0).ToArray();
                    }, candidates => GlossarySelection.Choose(candidates, document.Chapters, token));

                var attempted = new HashSet<string>(progress.Supplemented ?? [], StringComparer.OrdinalIgnoreCase);
                var missing = (progress.Entries ?? []).Where(e => e.Target.Length == 0 && !attempted.Contains(e.Source) &&
                    (!entries.TryGetValue(e.Source, out var existing) || !existing.Reviewed && existing.Target.Length == 0)).ToArray();
                foreach (var batch in missing.Chunk(64))
                {
                    token.ThrowIfCancellationRequested();
                    Volatile.Read(ref failure)?.Throw();
                    _ = Dispatcher.BeginInvoke(new Action(() => Say(UiText.Format("补齐缺失译名 · {0} · {1} 条", document.Title, batch.Length))));
                    var reply = await invoke(GlossaryPlan.MissingForms(document, target, naming, batch), token);
                    var replies = TranslationPreparation.ReadEntries(reply.Text, recipe.Kinds);
                    var requested = batch.Select(e => e.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var forms = replies.Where(e => requested.Contains(e.Source) && e.Target.Length > 0)
                        .DistinctBy(e => e.Source, StringComparer.OrdinalIgnoreCase).ToDictionary(e => e.Source, StringComparer.OrdinalIgnoreCase);
                    attempted.UnionWith(requested);
                    lock (stateLock)
                    {
                        progress = progress with { Entries = progress.Entries!.Select(e =>
                            forms.TryGetValue(e.Source, out var f) && f.Category == e.Category ? e with { Target = f.Target } : e).ToArray(),
                            Supplemented = attempted.ToArray() };
                        checkpoint?.Invoke(progress);
                    }
                }

                GlossaryQuery Prepare(TranslationPreparation.Excerpt excerpt, IEnumerable<PreparedEntry> proposed)
                {
                    var available = excerpt.ParagraphIds.Where(id => saved.TryGetValue(id, out var row) && IsConsistencyReference(row)).ToArray();
                    var take = Math.Min(available.Length, refresh ? 24 : 12);
                    var examples = Enumerable.Range(0,take).Select(i => available[i * (available.Length - 1) / Math.Max(1,take - 1)])
                        .Select(id => new MaterialPair(LimitSample(sources[id].Text, 350), LimitSample(sources[id].DisplayDraft(saved[id]), 450))).ToArray();
                    if (legacy)
                    {
                        foreach (var e in proposed) known.TryAdd(e.Source, e.Target);
                        index = new TermIndex(known.Keys);
                    }
                    var reference = index.Find(excerpt.Text).Select(h => h.Term).Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(term => entries.GetValueOrDefault(term)?.Reviewed == true)
                        .Select(term => $"{term} → {known[term]}");
                    return GlossaryPlan.Query(parts[excerpt], document, target, naming,
                        LimitSample(string.Join("\n", reference), 5000), examples);
                }
            }, token);
        }
    }

    private BookMaterial? ReviewMaterial(BookDocument source, string target, BookMaterial draft)
    {
        var panel = new StackPanel();
        panel.Children.Add(Note($"{source.Title}  ·  {LanguageName(target)}"));
        var rows = Entries(draft).Where(e => !e.Archived).OrderBy(e => Array.IndexOf(TermTypes, e.Category)).ThenByDescending(e => e.Count)
            .Select(e => new ReviewRow(e)).ToArray();
        var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, Height = 235, RowHeaderWidth = 0, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal };
        grid.SetResourceReference(FrameworkElement.StyleProperty, "MaterialReviewGrid");
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = UiText.Get("采用"), Binding = new Binding("Include") });
        foreach (var (field, label, width, locked) in new[] { ("Kind", "类别", .7, true), ("Source", "原文", 1.8, true),
            ("Count", "出现次数", .7, true), ("OldForms", "已有译名", 1.2, false), ("Target", "译名", 1.8, false), ("Note", "备注／使用场景", 2.4, false) })
            grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get(label), Binding = new Binding(field)
                { Mode = locked ? BindingMode.OneWay : BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(width, DataGridLengthUnitType.Star), IsReadOnly = locked });
        panel.Children.Add(grid);
        var voice = Field(panel, "文风说明", draft.Voice);
        voice.AcceptsReturn = true;
        voice.TextWrapping = TextWrapping.Wrap;
        voice.Height = 65;
        voice.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var details = new StackPanel();
        var fields = new Dictionary<string, TextBox>();
        foreach (var (key, label) in TranslationPreparation.StyleKeys.Zip(StyleLabels))
            fields[key] = Field(details, label, draft.Style?.GetValueOrDefault(key));
        panel.Children.Add(new Expander { Header = UiText.Get("语调与文风"), Content = details });
        if (Ask("审阅译书资料", panel, "采用资料", () => grid.CommitEdit(DataGridEditingUnit.Cell, true) && grid.CommitEdit(DataGridEditingUnit.Row, true),
            width: 810) != true) return null;
        var kept = rows.Where(r => r.Include).Select(r => r.Entry with { Target = r.Target.Trim(), Note = r.Note.Trim(), Reviewed = true,
            Aliases = r.OldForms.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) }).ToArray();
        return draft with { Terms = [..kept, ..Entries(draft).Where(e => e.Archived)], Glossary = PromptTerms(kept), Voice = voice.Text.Trim(),
            Style = fields.ToDictionary(pair => pair.Key, pair => pair.Value.Text.Trim()) };
    }

    private sealed class ReviewRow(GlossaryEntry entry)
    {
        public GlossaryEntry Entry { get; } = entry;
        public bool Include { get; set; } = true;
        public string Kind => UiText.Get(Entry.Category);
        public int Count => Entry.Count;
        public string Source => Entry.Source;
        public string Target { get; set; } = entry.Target;
        public string Note { get; set; } = entry.Note;
        public string OldForms { get; set; } = string.Join(" | ", entry.Aliases ?? []);
    }

    private void CommitPreparedMaterial(BookDocument source, string target, BookMaterial state, bool harmonize = true)
    {
        var before = Entries(ReadMaterial(source, target)).ToDictionary(e => e.Source, StringComparer.OrdinalIgnoreCase);
        var terms = Entries(state);
        var revised = !harmonize ? null : BuildRevision(terms, terms.Where(entry => entry.Reviewed).SelectMany(entry => (entry.Aliases ?? [])
            .Append(before.GetValueOrDefault(entry.Source)?.RenderingText ?? entry.Source)
            .Select(value => new TermChange(entry.Source, value, entry.RenderingText))));
        var updated = store.SaveBookMaterial(source, target, state, revised);
        if (IsDisplayedEdition(source, target))
        {
            LoadMaterials(state);
            ApplyCommittedDrafts(source, target, updated);
        }
    }
}
