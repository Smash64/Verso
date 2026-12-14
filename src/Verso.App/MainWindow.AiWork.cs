using System.Net;
using System.Net.Http;
using System.Xml;
using System.Windows;
using System.Windows.Controls;
using Verso.Core;
using Verso.Core.Providers;

namespace Verso.App;

public partial class MainWindow
{
    private bool preparingJobs;

    private void SetPreparingJobs(bool value)
    {
        preparingJobs = value;
        UpdateJobSelectionActions();
        UpdateLibrarySelectionActions();
        UpdateChapterCommands();
        SubmissionStateChanged();
    }

    private CancellationTokenSource? BeginWork()
    {
        if (activeWork is not null) { Say("已有请求进行中，可到任务页暂停。"); return null; }
        activeWork = new CancellationTokenSource();
        TaskProgress.Visibility = Visibility.Visible;
        TaskProgress.IsIndeterminate = true;
        UpdateJobSelectionActions();
        UpdateLibrarySelectionActions();
        UpdateChapterCommands();
        return activeWork;
    }

    private void EndWork(CancellationTokenSource work)
    {
        if (activeWork == work) activeWork = null;
        work.Dispose();
        TaskProgress.Visibility = Visibility.Collapsed;
        UpdateJobSelectionActions();
        UpdateLibrarySelectionActions();
        UpdateChapterCommands();
        if (closingAfterPause) Close();
        else ScheduleQueue();
    }

    private void PauseClick(object sender, RoutedEventArgs e)
    {
        if (activeWork is null) { Say("当前没有运行中的任务。"); return; }
        var selected = Jobs.SelectedItems.OfType<VerseJob>().Where(IsRunning).ToArray();
        if (running.Count > 1 && selected.Length == 0) { Say("请选择要暂停的任务。"); return; }
        if (running.Count == 0) activeWork.Cancel();
        else if (selected.Length == 0) running.Values.Single().Token.Cancel();
        else foreach (var job in selected) running[job.Id].Token.Cancel();
        UpdateJobSelectionActions();
        Say("正在停止请求…");
    }

    private void ResumeClick(object sender, RoutedEventArgs e)
    {
        if (Jobs.SelectedItems.Count != 1 || Jobs.SelectedItem is not VerseJob job || !CanResume(job)) return;
        SetPreparingJobs(true);
        try
        {
            var resumed = job.BatchId is null ? [job] : jobs.Where(item => item.Id == job.Id ||
                item.BatchId == job.BatchId && item.State == "等待").OrderBy(item => item.BatchIndex).ToArray();
            var summary = string.Join("\n", resumed.Select(item => $"{item.Title} · {LanguageName(item.Language)} · {FindService(item.Choice.Service).Label} · {item.Choice.Model}"));
            if (Ask("继续所选任务或批次", Note(summary), "继续") == true)
                SubmitJobs(resumed.Where(item => jobs.Any(current => current.Id == item.Id && current.State is not ("完成" or "进行中"))).ToArray(), resume: true);
        }
        catch (Exception ex) { Report(ex); }
        finally { SetPreparingJobs(false); }
    }

    private bool CanResume(VerseJob job) => !preparingJobs && activeWork?.IsCancellationRequested != true &&
        job.State is not ("完成" or "进行中") && !IsRunning(job) && (!IsQueued(job) || queuePaused);

    private async Task RunJobAsync(VerseJob job, BookDocument source, CancellationTokenSource work)
    {
        var editionRevision = store.LatestTranslationRevision();
        var saved = store.ReadEdition(source.Id, job.Language);
        var selectedIds = job.Paragraphs.ToHashSet(StringComparer.Ordinal);
        var paragraphs = source.Chapters.SelectMany(item => item.Paragraphs)
            .Where(item => selectedIds.Contains(item.Id)).ToDictionary(item => item.Id);
        var redo = job.Rework.ToHashSet();
        var finished = job.Processed.ToHashSet();
        var versions = job.Submitted ?? new();
        var notes = store.FocusNotes(source.Id, job.Language);
        if (job.Submitted == null)
            foreach (var id in selectedIds.Where(notes.ContainsKey)) versions[id] = LocalStore.FocusVersion(saved.GetValueOrDefault(id), notes[id]);
        foreach (var id in selectedIds)
            if (notes.GetValueOrDefault(id)?.Candidate != null || !redo.Contains(id) && saved.ContainsKey(id)) finished.Add(id);
        var missing = selectedIds.Count(id => !finished.Contains(id));
        var initial = job.Paragraphs.Length - missing;
        if (missing == 0)
        {
            SetJob(job with { State = "完成", Done = initial, Note = "译文已保存" });
            Say("所选任务的译文均已保存。");
            return;
        }
        var choice = job.Choice;
        var committed = initial;
        var shown = "进行中";
        var note = "";
        var completedCandidates = new List<TranslationCandidate>();
        try
        {

            if (job.Recipe is { } recipe && !job.Prepared)
            {
                var key = "job-materials:" + job.Id;
                var checkpoint = store.ReadSetting<PreparationProgress>(key) ?? new();
                var chapters = source.Chapters.Where(c => job.Chapters.Contains(c.Id)).ToArray();
                var before = recipe.AfterTranslation ? recipe with { Kinds = GlossaryKinds.None } : recipe;
                var draft = await PrepareMaterialAsync(source, job.Language, chapters, choice, before, checkpoint,
                    state => store.SaveSetting(key, state), work.Token, job.Throttled);
                work.Token.ThrowIfCancellationRequested();
                if (recipe.Review)
                {
                    var accepted = await ReviewJobMaterialAsync(source, job.Language, draft, work.Token);
                    if (accepted is null) { shown = "已暂停"; note = UiText.Get("译前资料已暂存，继续任务即可审阅。"); return; }
                    draft = accepted;
                }
                CommitPreparedMaterial(source, job.Language, draft, harmonize: recipe.Review);
                job = job with { Prepared = true };
                SetJob(job with { State = shown, Done = committed });
                store.DiscardPreparation(job.Id);
            }
            if (editionRevision != store.LatestTranslationRevision())
                saved = store.ReadEdition(source.Id, job.Language);
            var sheet = ReadMaterial(source, job.Language);
            var options = BookOptions(source, job.Language, sheet) with { MaxParallelPassages = BookConcurrency(choice, job.Throttled) };
            // Some EPUBs pack several actual chapters into one spine document. Use explicit TOC headings
            // when the edition has both terminology and a voice guide to carry across that boundary.
            var headings = options.MaxParallelPassages > 1 && options.Glossary.Length > 0 && sheet.VoiceProfile.Length > 0
                ? source.Bookmarks.Where(b => b.Depth <= 1 && b.ParagraphId != null).Select(b => b.ParagraphId!).ToHashSet(StringComparer.Ordinal)
                : null;
            var pending = selectedIds.Except(finished).ToHashSet();
            var reference = redo.Count == 0 ? saved : saved.Where(x => !redo.Contains(x.Key)).ToDictionary();
            var units = await Task.Run(() => PendingUnits(source.Chapters, reference, pending, headings, notes), work.Token);
            if (IsDisplayedEdition(source, job.Language))
            {
                BeginParagraphs(units.Select(x => x.Id));
                RefreshNavigation(false);
                foreach (var line in lines.Values) { line.Notify("Status"); line.Notify("Available"); }
            }
            committed = job.Paragraphs.Length - units.Length;
            if (units.Length == 0) { shown = "完成"; note = "译文已保存"; return; }
            var invoke = BindModel(choice);
            var operation = job.ThreeStyles ? TranslationOperation.Alternatives : TranslationOperation.Translate;
            if (job.ThreeStyles && units.Length == 1 && saved.TryGetValue(units[0].Id, out var prior))
                units[0] = units[0] with { Current = MarkedText(paragraphs[prior.ParagraphId].SafeRuns(prior)) };
            var result = await Task.Run(() => TranslationEngine.RunAsync(units, options, operation, invoke,
                progress: progress =>
                {
                    var batch = completedCandidates.ToArray();
                    completedCandidates.Clear();
                    Dispatcher.Invoke(() =>
                    {
                        var showing = IsDisplayedEdition(source, job.Language);
                        var results = batch.Select(candidate =>
                        {
                            var original = paragraphs[candidate.Id];
                            var protect = redo.Contains(original.Id) || showing && (dirty.Any(x => x.P.Id == original.Id) || composing && paragraph == original);
                            var usable = !string.IsNullOrWhiteSpace(candidate.Text) && IsStorableDraft([candidate.Text]);
                            return new FocusResult(original, usable ? candidate : null, usable ? null : candidate.Issue ?? "翻译结果解析失败，请重试。",
                                versions.GetValueOrDefault(original.Id), protect, choice.Model);
                        }).ToArray();
                        if (results.Length > 0)
                        {
                            var updated = store.FocusResults(source.Id, job.Language, results);
                            foreach (var s in updated)
                            {
                                if (s.Note.Error == null && s.Note.Candidate is not { FormatValid: false } and not { IsComplete: false }) finished.Add(s.Id);
                                if (!showing) continue;
                                if (inFlight.Remove(s.Id)) activeEdition.ByParagraph[s.Id].Running--;
                                UpdateSnapshot(paragraphs[s.Id], s);
                            }
                            previousEditionView = null;
                            committed = finished.Count;
                            if (redo.Count > 0) job = job with { Processed = redo.Where(finished.Contains).ToArray() };
                            if (showing)
                            {
                                if (session == null && displayedFilter != 0 && immersive == null) RefreshFocus();
                                else { RefreshNavigation(false); UpdateCounters(); }
                            }
                        }
                        if (progress.Requests > 0)
                            SetJob(job with
                            {
                                State = shown,
                                Done = committed,
                                Note = UiText.Format("{0} 次请求", progress.Requests)
                            }, persist: false);
                        TaskProgress.IsIndeterminate = false;
                        TaskProgress.Maximum = job.Paragraphs.Length;
                        TaskProgress.Value = committed;
                        Say(UiText.Format("翻译中 · {0} · {1} / {2} 段已处理", job.Title, committed, job.Paragraphs.Length));
                    });
                }, cancellationToken: work.Token, onCandidate: completedCandidates.Add, retainCandidates: false), work.Token);

            shown = committed == job.Paragraphs.Length ? "完成" : "待核对";
            note = result.Requests == 0 ? "译文已保存" : UsageText(result.Usage, result.Requests);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { shown = "已暂停"; note = "已保留写入的段落"; }
        catch (ProviderServiceException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        { job = job with { Throttled = true }; shown = "已暂停"; note = ex.Message; }
        catch (OperationCanceledException) { shown = "待重试"; note = "连接超时。已保存收到并通过检查的译文。"; }
        catch (Exception ex) when (ex is HttpIOException || ex is HttpRequestException { StatusCode: null })
        { shown = "待重试"; note = "网络连接中断。已保存收到并通过检查的译文。"; }
        catch (Exception ex) { shown = "待重试"; Report(ex); note = Status.Text; }
        finally
        {
            TryAction(() =>
            {
                var resolved = store.ReadSavedParagraphIds(job.BookId, job.Language);
                finished.UnionWith(selectedIds.Where(id => !redo.Contains(id) && resolved.Contains(id)));
                committed = finished.Count;
                if (committed == job.Paragraphs.Length) shown = "完成";
                var waiting = selectedIds.Except(finished).ToArray();
                if (waiting.Length > 0 && (shown is "待重试" or "待核对" || job.Throttled && shown == "已暂停"))
                {
                    var failures = waiting.Where(paragraphs.ContainsKey).Select(id => new FocusResult(paragraphs[id], null,
                        shown == "待核对" ? "翻译结果解析失败，请重试。" : note, versions.GetValueOrDefault(id))).ToArray();
                    store.FocusResults(source.Id, job.Language, failures);
                }
                if (IsDisplayedEdition(source, job.Language)) ClearRunning();
                ReconcileRelatedJobs(job, resolved);
            });
            TryAction(() =>
            {
                SetJob(job with { State = shown, Done = committed, Note = note });
                RefreshAfterJob(source, job.Language);
                Say(UiText.Format("{0} · {1}/{2} 段已处理 · {3}", UiText.Get(shown), committed, job.Paragraphs.Length, UiText.Get(note)));
            });

        }
    }

    private static bool IsStorableDraft(IEnumerable<string> runs)
    {
        try
        {
            foreach (var run in runs) XmlConvert.VerifyXmlChars(run);
            return true;
        }
        catch (XmlException) { return false; }
    }

    private void SetJob(VerseJob job, bool persist = true)
    {
        // Persist completion and its dependent task together. Each has separate retry and pause state.
        if (job.State == "完成" && NeedsGlossary(job))
        {
            var recipe = job.Recipe! with { Review = false, AnalyzeStyle = false, SeriesBook = null };
            var follow = new VerseJob(Guid.NewGuid().ToString("N"), job.BookId, job.Title, job.Language, job.Choice,
                [], job.Chapters, "等待", 0, DateTimeOffset.Now, "")
            {
                MaterialsOnly = true, Recipe = recipe, Throttled = job.Throttled,
                QueueOrder = jobs.Where(IsQueued).Select(j => j.QueueOrder!.Value).DefaultIfEmpty(1).Min() - 1
            };
            job = job with { GlossaryQueued = true };
            SaveQueue(jobs.Select(j => j.Id == job.Id ? job : j).Prepend(follow), job.Id);
            ScheduleQueue();
            return;
        }
        var index = jobs.FindIndex(item => item.Id == job.Id);
        if (index < 0) jobs.Insert(0, job);
        else jobs[index] = job;
        if (persist)
        {
            store.SaveSetting("jobs", jobs);
        }
        RefreshJobs(job.Id);
        if (persist && LibraryPage.IsVisible) RefreshBooks();
    }

    private static bool NeedsGlossary(VerseJob job) => !job.MaterialsOnly && !job.GlossaryQueued &&
        job.Recipe is { AfterTranslation: true, Kinds: not GlossaryKinds.None };

    private static int JobDone(VerseJob job, IReadOnlySet<string> saved)
    {
        if (job.Rework.Length == 0) return job.Paragraphs.Count(saved.Contains);
        var protectedIds = job.Rework.ToHashSet();
        var processed = job.Processed.ToHashSet();
        return job.Paragraphs.Count(id => protectedIds.Contains(id) ? processed.Contains(id) : saved.Contains(id));
    }

    private void RecoverJobProgress()
    {
        var savedEditions = new Dictionary<(string BookId, string Language), IReadOnlySet<string>>();
        var changed = false;
        for (var index = 0; index < jobs.Count; index++)
        {
            var job = jobs[index];
            var recovered = job;
            var note = LegacyUsageNote(job.Note ?? "");
            if (note != job.Note) recovered = job with { Note = note };
            if (job.State == "进行中")
            {
                recovered = recovered with { State = "已暂停", Note = "上次退出前未完成" };
            }
            if (!job.MaterialsOnly && job.State != "完成")
            {
                var key = (job.BookId, job.Language.ToLowerInvariant());
                if (!savedEditions.TryGetValue(key, out var saved))
                    saved = savedEditions[key] = store.ReadSavedParagraphIds(job.BookId, job.Language);
                var done = JobDone(job, saved);
                recovered = done == job.Paragraphs.Length && !NeedsGlossary(job)
                    ? recovered with { State = "完成", Done = done, Note = "译文已保存" }
                    : recovered with { Done = done };
            }
            if (recovered == job) continue;
            jobs[index] = recovered;
            changed = true;
        }
        if (changed) store.SaveSetting("jobs", jobs);
    }

    private static string LegacyUsageNote(string note)
    {
        if (note.StartsWith("下一次请求可能超过费用上限", StringComparison.Ordinal) ||
            note.StartsWith("服务未返回完整账单用量", StringComparison.Ordinal)) return "已保留写入的段落";
        return string.Join(" · ", note.Split(" · ").Where(part => part is not
            ("费用待核对" or "Cost unavailable" or "Coût indisponible" or "账户渠道" or "Account usage" or "Utilisation du compte") &&
            !part.EndsWith("按单价换算", StringComparison.Ordinal) &&
            !part.EndsWith("at the listed rate", StringComparison.Ordinal) &&
            !part.EndsWith("selon le tarif indiqué", StringComparison.Ordinal)));
    }

    private void ReconcileRelatedJobs(VerseJob currentJob, IReadOnlySet<string> saved)
    {
        for (var index = 0; index < jobs.Count; index++)
        {
            var job = jobs[index];
            if (job.MaterialsOnly || job.Id == currentJob.Id || job.BookId != currentJob.BookId || job.State == "完成" ||
                !job.Language.Equals(currentJob.Language, StringComparison.OrdinalIgnoreCase)) continue;
            var done = JobDone(job, saved);
            if (done == job.Paragraphs.Length && !NeedsGlossary(job))
                jobs[index] = job with { State = "完成", Done = done, Note = "译文已保存" };
            else if (done != job.Done)
                jobs[index] = job with { Done = done };
        }
    }

    private void RefreshJobs(string? selected = null)
    {
        var remembered = Jobs.SelectedItems.OfType<VerseJob>().Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (remembered.Count == 0 && selected is not null) remembered.Add(selected);
        Jobs.ItemsSource = jobs.OrderBy(job => IsRunning(job) ? 0 : IsQueued(job) ? 1 : 2)
            .ThenBy(job => IsQueued(job) ? job.QueueOrder : null).ToArray();
        foreach (var job in jobs.Where(item => remembered.Contains(item.Id))) Jobs.SelectedItems.Add(job);
        UpdateJobSelectionActions();
    }

    private void JobSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateJobSelectionActions();

    private void UpdateJobSelectionActions()
    {
        if (Jobs is null || JobDeleteButton is null) return;
        var selected = Jobs.SelectedItems.OfType<VerseJob>().ToArray();
        JobPauseButton.IsEnabled = activeWork is { IsCancellationRequested: false };
        JobPauseWaitingButton.Visibility = selected.Any(IsQueued) ? Visibility.Visible : Visibility.Collapsed;
        JobDeleteButton.IsEnabled = selected.Length > 0 && selected.All(job => !IsRunning(job));
        JobResumeButton.IsEnabled = selected.Length == 1 && CanResume(selected[0]);
        QueueStateNotice.Visibility = queuePaused && jobs.Any(IsQueued) ? Visibility.Visible : Visibility.Collapsed;
        QueueStateNotice.Text = UiText.Get("队列已暂停。选中任务后可继续。");
        JobSelectedCount.Text = selected.Length == 0 ? "" : UiText.Format("已选 {0} 项", selected.Length);
    }

    private void DeleteJobsClick(object sender, RoutedEventArgs e)
    {
        var selection = Jobs.SelectedItems.OfType<VerseJob>().ToArray();
        if (selection.Length == 0 || selection.Any(job => IsRunning(job))) return;
        var description = string.Join("\n", selection.Select(job => $"{job.Title} · {LanguageName(job.Language)}"));
        if (Ask("删除所选任务", Note(UiText.Format(
                "删除所选 {0} 项任务。已保存的译文和工作台候选将保留。\n\n{1}",
                selection.Length, description)), "删除任务") != true) return;
        var ids = selection.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Overlaps(running.Keys)) return;
        TryAction(() =>
        {
            store.DeleteTasks(ids);
            jobs.RemoveAll(job => ids.Contains(job.Id));
            RefreshJobs();
            RefreshBooks();
            Say(UiText.Format("已删除 {0} 项任务。", selection.Length));
        });
    }

    private bool NeedModel(Propagation choice)
    {
        if (!string.IsNullOrWhiteSpace(choice.Model)) return true;
        Say("请在设置选择 AI 服务和模型。");
        return false;
    }

    private readonly RequestWindow requests = new();

    private static int BookConcurrency(Propagation choice, bool throttled) => throttled || choice.Service == "agy" ? 1 : choice.Service is "siwc" or "openai" ? 5 : 3;

    private Func<ModelPrompt, CancellationToken, Task<ModelReply>> BindModel(Propagation choice, bool recoverParagraphs = true)
    {
        var provider = CreateProvider(choice);
        var supported = choice.Model == choice.EffortModel && choice.SupportedEfforts != null
            ? choice.SupportedEfforts.Split(',', StringSplitOptions.RemoveEmptyEntries) : Levels(choice.Service, choice.Model);
        var automatic = EffortPolicy.Automatic(choice.Effort) && choice.Service is "siwc" or "openai";
        var variants = automatic ? supported.Distinct().ToDictionary(level => level,
            level => CreateProvider(choice with { Effort = level, EffortModel = choice.Model })) : null;
        return async (prompt, ct) =>
        {
            var selected = automatic && EffortPolicy.Select(choice.Effort, supported, prompt.Demand) is { } level
                ? variants![level] : provider;
            ProviderReply reply;
            try
            {
                Task<ProviderReply> Send(CancellationToken token) =>
                    selected.CompleteAsync(choice.Model, prompt.Instructions, prompt.Input, token);
                try { reply = await requests.SendAsync(Send, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!recoverParagraphs && !ct.IsCancellationRequested && RequestWindow.Transient(ex))
                {
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    reply = await requests.SendAsync(Send, ct).ConfigureAwait(false);
                }
            }
            catch (ProviderOutputLimitException ex) when (recoverParagraphs)
            {
                // A clipped plain-text answer has no reliable paragraph or end boundary.
                var prefix = ex.Partial.Text.TrimStart();
                reply = prefix.StartsWith('{') || prefix.StartsWith('[') ? ex.Partial : ex.Partial with { Text = "" };
            }
            return new ModelReply(reply.Text, new TokenUsage(reply.InputTokens, reply.OutputTokens, reply.CachedInputTokens));
        };
    }

    private TranslationOptions Options(BookDocument source, string target) => BookOptions(source, target, ReadMaterial(source, target));

    private static TranslationOptions BookOptions(BookDocument source, string target, BookMaterial sheet)
    {
        var rules = new List<string> { sheet.VoiceProfile, TranslationPreparation.DepthInstruction(sheet.Depth) };
        if (sheet.Enabled)
        {
            if (sheet.Register == 1) rules.Add("Use the formal second-person register when the language distinguishes levels of formality.");
            if (sheet.Register == 3) rules.Add("Use a neutral register appropriate to the narrator and address.");
            if (sheet.Register == 2) rules.Add("Prefer the familiar second-person register when the context supports it.");
            if (sheet.Naming == 1) rules.Add("Keep invented proper names in their original spelling where the script permits.");
            if (sheet.Naming == 2) rules.Add("Transliterate invented names consistently into the target writing system.");
            if (sheet.Naming == 3) rules.Add("Translate the lexical meaning of invented proper names when their wordplay matters.");
        }
        var entries = sheet.Enabled ? Entries(sheet).Where(e => !e.Archived && (e.Category != "术语" || sheet.MinimumUses <= 1 || e.Count >= sheet.MinimumUses))
            .OrderByDescending(e => e.Count).ToArray() : [];
        var names = entries.Where(entry => entry.Category == "名称" && !string.IsNullOrWhiteSpace(entry.RenderingText))
            .DistinctBy(entry => entry.Source, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(entry => entry.Source, entry => entry.RenderingText, StringComparer.OrdinalIgnoreCase);
        return new TranslationOptions(source.SourceLanguage, target, PromptTerms(entries),
            string.Join("\n", rules.Where(value => !string.IsNullOrWhiteSpace(value))))
        { PreferredNames = names };
    }

    private static TranslationUnit[] PendingUnits(IEnumerable<BookChapter> chapters,
        IReadOnlyDictionary<string, SavedParagraph> saved, IReadOnlySet<string>? selected = null, IReadOnlySet<string>? headings = null, IReadOnlyDictionary<string, FocusNote>? history = null)
    {
        var units = new List<TranslationUnit>();
        BookParagraph? priorReference = null;
        foreach (var chapter in chapters)
        {
            var start = true;
            var paragraphs = chapter.Paragraphs;
            var firstReference = paragraphs.FirstOrDefault(p => IsConsistencyReference(saved.GetValueOrDefault(p.Id)));
            BookParagraph? chapterReference = null;
            for (var i = 0; i < paragraphs.Count; i++)
            {
                var p = paragraphs[i];
                if (saved.TryGetValue(p.Id, out var draft))
                {
                    if (IsConsistencyReference(draft)) chapterReference = priorReference = p;
                    start = true;
                    continue;
                }
                if (selected is not null && !selected.Contains(p.Id))
                {
                    start = true;
                    continue;
                }
                var unit = new TranslationUnit(p.Id, p.TranslationSource, PreserveWhitespace: p.HasMeaningfulLineBreaks)
                {
                    Retry = history?.GetValueOrDefault(p.Id)?.Error != null,
                    FrontMatter = chapter.Kind is BookSectionKind.Cover or BookSectionKind.Contents or BookSectionKind.Copyright or BookSectionKind.TitlePage
                };
                var chapterHeading = i > 0 && p.Kind is ("h1" or "h2") && headings?.Contains(p.Id) == true;
                if (start || chapterHeading)
                {
                    var previous = i > 0 ? paragraphs[i - 1] : null;
                    var next = i + 1 < paragraphs.Count ? paragraphs[i + 1] : null;
                    var isolated = next is not null && (saved.ContainsKey(next.Id) || selected is not null && !selected.Contains(next.Id));
                    var context = NeighborContext(previous, isolated || chapterHeading ? next : null, saved);
                    var reference = chapterReference ?? firstReference ?? priorReference;
                    if (previous?.Id != reference?.Id && context.PreviousTranslation.Length == 0)
                        context = context with { StyleReference = ConsistencySample(reference, saved) };
                    unit = unit with { StartContext = context };
                }
                units.Add(unit);
                start = false;
            }
        }
        return units.ToArray();
    }

    private static TranslationContext NeighborContext(BookParagraph? previous, BookParagraph? next,
        IReadOnlyDictionary<string, SavedParagraph> saved) =>
        new(previous?.Text ?? "", ConsistencySample(previous, saved), next?.Text ?? "");

    private static bool IsConsistencyReference(SavedParagraph? draft) =>
        draft is not null && draft.Origin is not "keep-source" &&
        (draft.Reviewed || draft.Origin != "candidate-incomplete") && !string.IsNullOrWhiteSpace(draft.Text);

    private static string ConsistencySample(BookParagraph? paragraph, IReadOnlyDictionary<string, SavedParagraph> saved)
    {
        if (paragraph is null || saved.GetValueOrDefault(paragraph.Id) is not { } draft || !IsConsistencyReference(draft)) return "";
        var text = paragraph.DisplayDraft(draft);
        const int maximum = 220;
        if (text.Length <= maximum) return text;
        var start = text.Length - maximum;
        return text[(char.IsLowSurrogate(text[start]) ? start + 1 : start)..];
    }

    private static string OriginLabel(string origin) => UiText.Get(origin.Split(':')[0] switch
    {
        "machine" => "机器翻译",
        "polish" => "润色版本",
        "candidate" => "采用的候选",
        "keep-source" => "保留原文",
        "imported-epub" => "导入的双语译文",
        _ => "编辑版本"
    });

    private sealed record VerseJob(string Id, string BookId, string Title, string Language, Propagation Choice,
        string[] Paragraphs, string[] Chapters, string State, int Done, DateTimeOffset Started,
        string Note, string? BatchId = null, int BatchIndex = 0, int BatchSize = 0)
    {
        public PreparationRecipe? Recipe { get; init; }
        public bool Prepared { get; init; }
        public bool Throttled { get; init; }
        public bool Focus { get; init; }
        public bool ThreeStyles { get; init; }
        public Dictionary<string, string?>? Submitted { get; init; }
        public string[] Rework { get; init; } = [];
        public string[] Processed { get; init; } = [];
        public bool MaterialsOnly { get; init; }
        public bool GlossaryQueued { get; init; }
        public long? QueueOrder { get; init; }
        public string Detail => (BatchId is null ? "" :
            UiText.Format("批次 {0} · 第 {1}/{2} 本", BatchId[..Math.Min(8, BatchId.Length)], BatchIndex, BatchSize) + "   ") +
            $"{Title}  ·  {LanguageName(Language)}  ·  {UiText.Get(State)}" +
            (MaterialsOnly ? $"  ·  {UiText.Get("编写词汇表")}\n" : $"  {Done}/{Paragraphs.Length}\n") +
            $"{FindService(Choice.Service).Label} · {Choice.Model} · {Started.ToLocalTime().ToString("g", UiText.Culture)}   {UiText.Get(Note)}";
    }
}
