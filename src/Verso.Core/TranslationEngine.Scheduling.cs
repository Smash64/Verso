using System.Runtime.ExceptionServices;

namespace Verso.Core;

public static partial class TranslationEngine
{
    private static IReadOnlyList<IReadOnlyList<Fragment[]>> IndependentPassages(IReadOnlyList<Fragment[]> plan, int width)
    {
        // Position is measured in model batches. Split only at explicit context resets.
        // Prefer a nearby existing batch edge so small chapters can still share a request.
        var starts = new List<(int Index, double Position, bool Aligned)>();
        var index = 0;
        for (var b = 0; b < plan.Count; b++)
        {
            var batch = plan[b];
            for (var i = 0; i < batch.Length; i++, index++)
                if (index > 0 && batch[i].StartContext != null)
                    starts.Add((index, b + (double)i / batch.Length, i == 0));
        }
        if (starts.Count == 0) return [plan];

        var cuts = new SortedSet<int>();
        var lanes = Math.Min(width, plan.Count);
        for (var lane = 1; lane < lanes; lane++)
        {
            var target = (double)lane * plan.Count / lanes;
            var start = starts.MinBy(s => Math.Abs(s.Position - target) + (s.Aligned ? 0 : .45));
            if (!start.Aligned && start.Position >= .75 && plan.Count - start.Position >= .75)
                cuts.Add(start.Index);
        }

        if (cuts.Count > 0)
        {
            var fragments = plan.SelectMany(batch => batch).Select(f => f.PreviousSource == null && f.NextSource == null ?
                f : f with { PreviousSource = null, NextSource = null }).ToArray();
            var repacked = new List<Fragment[]>();
            var begin = 0;
            foreach (var end in cuts.Append(fragments.Length))
            {
                repacked.AddRange(Pack(new ArraySegment<Fragment>(fragments, begin, end - begin), TranslationOperation.Translate));
                begin = end;
            }
            // Avoid buying extra requests for a short book just to distribute its work.
            if (repacked.Count <= plan.Count || plan.Count >= 2 * lanes && repacked.Count <= plan.Count + cuts.Count)
                plan = repacked;
        }

        var passages = new List<IReadOnlyList<Fragment[]>>();
        var passage = new List<Fragment[]>();
        foreach (var batch in plan)
        {
            if (batch[0].StartContext != null && passage.Count > 0)
            {
                passages.Add(passage);
                passage = [];
            }
            passage.Add(batch);
        }
        passages.Add(passage);
        return passages;
    }

    private static async Task<TranslationRun> RunIndependentAsync(IReadOnlyList<IReadOnlyList<Fragment[]>> passages, int width,
        TranslationOptions options, PreferredNameIndex? names, PromptGlossary glossary,
        Func<ModelPrompt, CancellationToken, Task<ModelReply>> invoke, Action<TranslationProgress>? progress,
        CancellationToken cancellationToken, Action<TranslationCandidate>? onCandidate, bool retainCandidates)
    {
        var total = passages.Sum(p => p.Sum(b => b.Count(f => f.Part == 1)));
        var completed = 0;
        var requests = 0;
        var usage = new TokenUsage(0, 0, 0);
        var output = retainCandidates ? new IReadOnlyList<TranslationCandidate>[passages.Count] : null;
        var checkpoint = new object();
        ExceptionDispatchInfo? checkpointFailure = null;
        var nextPassage = -1;
        ExceptionDispatchInfo? failure = null;

        progress?.Invoke(new(0, total, 0, usage));
        var workers = Enumerable.Range(0, Math.Min(width, passages.Count)).Select(_ => Task.Run(TranslatePassages)).ToArray();
        try { await Task.WhenAll(workers).ConfigureAwait(false); }
        catch { Volatile.Read(ref failure)?.Throw(); throw; }
        return new(output?.SelectMany(p => p).ToArray() ?? [], usage, requests);

        async Task TranslatePassages()
        {
            try
            {
                while (true)
                {
                    CheckCanSend();
                    var index = Interlocked.Increment(ref nextPassage);
                    if (index >= passages.Count) return;
                    var previous = new TranslationProgress(0, 0, 0, new(0, 0, 0));
                    var ready = new List<TranslationCandidate>();
                    var run = await RunPassageAsync(passages[index], options, names, glossary, TranslationOperation.Translate,
                        Send, Publish, cancellationToken, onCandidate is null ? null : ready.Add, retainCandidates).ConfigureAwait(false);
                    if (output != null) output[index] = run.Candidates;

                    void Publish(TranslationProgress update)
                    {
                        if (update.Requests == previous.Requests && update.Completed == previous.Completed) return;
                        lock (checkpoint)
                        {
                            // Candidate delivery and its durable progress callback form a single ordered checkpoint.
                            completed += update.Completed - previous.Completed;
                            requests += update.Requests - previous.Requests;
                            usage = Add(usage, new TokenUsage(update.Usage.InputTokens - previous.Usage.InputTokens,
                                update.Usage.OutputTokens - previous.Usage.OutputTokens,
                                update.Usage.CachedInputTokens - previous.Usage.CachedInputTokens));
                            previous = update;
                            checkpointFailure?.Throw();
                            try
                            {
                                foreach (var candidate in ready) onCandidate!(candidate);
                                ready.Clear();
                                progress?.Invoke(new(completed, total, requests, usage));
                            }
                            catch (Exception ex)
                            {
                                checkpointFailure = ExceptionDispatchInfo.Capture(ex);
                                Remember(ex);
                                throw;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Remember(ex); throw; }
        }

        async Task<ModelReply> Send(ModelPrompt prompt, CancellationToken token)
        {
            CheckCanSend();
            try { return await invoke(prompt, token).ConfigureAwait(false); }
            catch (Exception ex) { Remember(ex); throw; }
        }

        // A failed route stops new calls, including repairs. Already dispatched replies can still be checked and saved.
        void Remember(Exception ex) => Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
        void CheckCanSend()
        {
            Volatile.Read(ref failure)?.Throw();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
