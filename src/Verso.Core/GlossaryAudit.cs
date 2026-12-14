using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using Verso.Core.Providers;

namespace Verso.Core;

public sealed record GlossaryPage(string PromptHash, PreparedEntry[] Entries);
public sealed record GlossaryScan(int Next = 0, PreparedEntry[]? Entries = null,
    Dictionary<int, GlossaryPage>? Pending = null, bool Sequential = false,
    Dictionary<string, PreparedEntry[]>? Disputes = null, Dictionary<string, PreparedEntry[]>? Fragments = null);
public sealed record GlossaryQuery(ModelPrompt Prompt, IReadOnlyList<MaterialPair> Examples,
    GlossaryKinds? Requested = null, Func<string, GlossaryQuery>? Subset = null);

public static class GlossaryAudit
{
    // Keep requests in flight independently. Only the coordinator mutates the ordered
    // prefix, so an early gap cannot reorder decisions or lose successful later replies.
    public static async Task RunAsync(IEnumerable<TranslationPreparation.Excerpt> excerpts, GlossaryKinds kinds, GlossaryScan state,
        Func<int> capacity, Func<TranslationPreparation.Excerpt, IEnumerable<PreparedEntry>, GlossaryQuery> prepare,
        Func<ModelPrompt, CancellationToken, Task<ModelReply>> invoke, Action<GlossaryScan> checkpoint, CancellationToken token,
        Func<PreparedEntry[][], CancellationToken, Task<int[]>>? adjudicate = null,
        Func<PreparedEntry[], HashSet<string>>? select = null)
    {
        var accepted = (state.Entries ?? []).ToDictionary(e => e.Source, StringComparer.OrdinalIgnoreCase);
        var pending = new Dictionary<int, GlossaryPage>(state.Pending ?? []);
        var next = state.Next;
        var disputed = new Dictionary<string, PreparedEntry[]>(state.Disputes ?? [], StringComparer.OrdinalIgnoreCase);
        var fragments = new ConcurrentDictionary<string, PreparedEntry[]>(state.Fragments ?? new());
        using var iterator = excerpts.Skip(next).GetEnumerator();
        PreparedEntry[]? snapshot = state.Entries;
        ExceptionDispatchInfo? failure = null;

        var reads = new List<Task<(int Index, GlossaryPage Page)>>();
        var scheduled = new Dictionary<int, (TranslationPreparation.Excerpt Page, int Prefix)>();
        var cursor = next;
        var exhausted = false;
        while (!exhausted || reads.Count > 0 || scheduled.Count > 0)
        {
            var width = next == 0 && adjudicate == null ? 1 : Math.Clamp(capacity(), 1, 5);
            while (!exhausted && reads.Count < width && Volatile.Read(ref failure) == null)
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!iterator.MoveNext()) { exhausted = true; break; }
                    var excerpt = iterator.Current;
                    var query = prepare(excerpt, accepted.Values);
                    var hash = Fingerprint(query.Prompt);
                    var index = cursor++;
                    scheduled.Add(index, (excerpt, next));
                    if (pending.TryGetValue(index, out var cached) && cached.PromptHash == hash) continue;
                    pending.Remove(index);
                    reads.Add(Read(index, excerpt, query, hash));
                }
                catch (Exception ex) { Remember(ex); break; }
            }

            var dirty = false;
            if (reads.Count > 0 && (!pending.ContainsKey(next) || Volatile.Read(ref failure) != null))
            {
                var finished = await Task.WhenAny(reads);
                reads.Remove(finished);
                try
                {
                    var result = await finished;
                    pending[result.Index] = result.Page;
                    dirty = true;
                }
                catch (Exception ex) { Remember(ex); dirty = true; }
            }
            while (Volatile.Read(ref failure) == null && scheduled.TryGetValue(next, out var work) &&
                   pending.TryGetValue(next, out var page))
            {
                if (work.Prefix != next && adjudicate == null)
                {
                    var ordered = prepare(work.Page, accepted.Values);
                    var hash = Fingerprint(ordered.Prompt);
                    if (hash != page.PromptHash)
                    {
                        pending.Remove(next);
                        scheduled[next] = (work.Page, next);
                        reads.Add(Read(next, work.Page, ordered, hash));
                        break;
                    }
                }
                foreach (var entry in page.Entries)
                {
                    var prior = accepted.GetValueOrDefault(entry.Source);
                    if (prior == null) { accepted.Add(entry.Source, entry); continue; }
                    if (adjudicate != null && prior.Target.Length > 0 && entry.Target.Length > 0 && prior.Target != entry.Target)
                    {
                        var variants = disputed.GetValueOrDefault(entry.Source) ?? [prior];
                        if (!variants.Any(v => v.Target == entry.Target)) disputed[entry.Source] = [..variants, entry];
                    }
                    accepted[entry.Source] = prior with
                    {
                        Essential = prior.Essential || entry.Essential,
                        Target = prior.Target.Length == 0 ? entry.Target : prior.Target,
                        Note = prior.Note.Length == 0 ? entry.Note : prior.Note,
                        Observed = (prior.Observed ?? []).Concat(entry.Observed ?? []).Distinct().ToArray()
                    };
                }
                scheduled.Remove(next);
                pending.Remove(next++);
                dirty = true;
                snapshot = null;
            }
            if (dirty)
            {
                try { Save(); }
                catch (Exception ex) { Remember(ex); }
            }
            if (reads.Count == 0) Volatile.Read(ref failure)?.Throw();
        }

        if (select != null)
        {
            token.ThrowIfCancellationRequested();
            var keep = select(accepted.Values.ToArray());
            foreach (var name in accepted.Keys.Where(k => !keep.Contains(k)).ToArray())
            {
                accepted.Remove(name);
                disputed.Remove(name);
            }
            snapshot = null;
            Save();
        }
        while (adjudicate != null && disputed.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var batch = disputed.Values.Take(24).ToArray();
            var choices = await adjudicate(batch, token);
            if (choices.Length != batch.Length || choices.Where((v,i) => v < 0 || v >= batch[i].Length).Any())
                throw new InvalidDataException("词条审核结果不完整。");
            for (int i = 0; i < batch.Length; i++)
            {
                var chosen = batch[i][choices[i]];
                accepted[chosen.Source] = accepted[chosen.Source] with { Target = chosen.Target, Note = chosen.Note };
                disputed.Remove(chosen.Source);
            }
            snapshot = null;
            Save();
        }

        void Remember(Exception ex) => Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);

        void Save()
        {
            snapshot ??= accepted.Values.ToArray();
            checkpoint(new(next, snapshot, pending.Count == 0 ? null : new(pending), false, disputed.Count == 0 ? null : new(disputed),
                fragments.IsEmpty ? null : new(fragments)));
        }

        async Task<(int Index, GlossaryPage Page)> Read(int index, TranslationPreparation.Excerpt excerpt, GlossaryQuery query, string hash)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                Volatile.Read(ref failure)?.Throw();
                var entries = await Extract(query, excerpt.Text, hash, 0);
                foreach (var key in fragments.Keys.Where(k => k.StartsWith(hash, StringComparison.Ordinal)))
                    fragments.TryRemove(key, out _);
                return (index, new(hash, entries));
            }
            catch (Exception ex) { Remember(ex); throw; }
        }

        async Task<PreparedEntry[]> Extract(GlossaryQuery query, string text, string key, int depth)
        {
            token.ThrowIfCancellationRequested();
            Volatile.Read(ref failure)?.Throw();
            if (fragments.TryGetValue(key, out var cached)) return cached;
            try
            {
                if (fragments.ContainsKey(key + ":split")) return await Divide();
                var reply = await invoke(query.Prompt, token);
                var entries = TranslationPreparation.ReadEntries(reply.Text, query.Requested ?? kinds)
                    .Where(e => text.Contains(e.Source, StringComparison.OrdinalIgnoreCase))
                    .Select(e => e with { Observed = (e.Observed ?? []).Where(form => query.Examples.Any(pair =>
                        pair.Original.Contains(e.Source, StringComparison.OrdinalIgnoreCase) &&
                        pair.Translation.Contains(form, StringComparison.OrdinalIgnoreCase))).Distinct().ToArray() }).ToArray();
                if (depth > 0) fragments[key] = entries;
                return entries;
            }
            catch (Exception e) when (!token.IsCancellationRequested && query.Subset != null && text.Length > 6000 &&
                depth < 4 && !fragments.ContainsKey(key + ":split") && e is ProviderOutputLimitException or JsonException or
                    ProviderServiceException { ServiceCode: "context_length_exceeded" } or
                    HttpRequestException { StatusCode: System.Net.HttpStatusCode.RequestEntityTooLarge })
            {
                fragments[key + ":split"] = [];
                return await Divide();
            }

            async Task<PreparedEntry[]> Divide()
            {
                var middle = text.Length / 2;
                var stop = -1;
                foreach (char[] separators in new char[][] { ['\n'], ['。', '.', '！', '？'], [' '] })
                {
                    var before = text.LastIndexOfAny(separators, middle, middle / 3);
                    var after = text.IndexOfAny(separators, middle, middle / 3);
                    stop = before < 0 || after >= 0 && after - middle < middle - before ? after : before;
                    if (stop >= 0) break;
                }
                var cut = stop < 0 ? middle : stop + 1;
                if (char.IsLowSurrogate(text[cut])) cut--;
                var a = text[..cut];
                var b = text[cut..];
                var left = await Extract(query.Subset!(a), a, key + "L", depth + 1);
                var right = await Extract(query.Subset!(b), b, key + "R", depth + 1);
                return [..left, ..right];
            }
        }
    }

    private static string Fingerprint(ModelPrompt prompt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt.Instructions + "\0" + prompt.Input)));
}
